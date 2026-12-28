#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal.Storage;
using Marten.Linq.Parsing;
using Marten.Linq.Parsing.Operators;
using Marten.Linq.SqlGeneration.Filters;
using Marten.Schema;
using Marten.Schema.Arguments;
using Marten.Util;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;
using Weasel.Postgresql.Tables;

namespace Marten.Linq.Members;

public class DuplicatedField: IQueryableMember, IComparableMember, IHasChildrenMembers, IDuplicatedField
{
    private readonly Func<object, object> _parseObject = o => o;
    private readonly bool useTimestampWithoutTimeZoneForDateTime;
    private string _columnName;

    public DuplicatedField(EnumStorage enumStorage, QueryableMember innerMember,
        bool useTimestampWithoutTimeZoneForDateTime = true, bool notNull = false)
    {
        InnerMember = innerMember;
        MemberName = InnerMember.Ancestors.OfType<QueryableMember>().Select(x => x.MemberName).Append(InnerMember.MemberName).Join("");

        Members = InnerMember.Ancestors.OfType<QueryableMember>().Append(InnerMember).Select(x => x.Member).ToArray();

        NotNull = notNull;
        ColumnName = MemberName.ToTableAlias();
        this.useTimestampWithoutTimeZoneForDateTime = useTimestampWithoutTimeZoneForDateTime;

        PgType = PostgresqlProvider.Instance.GetDatabaseType(MemberType, enumStorage);

        if (MemberType.IsEnum || MemberType.IsNullable() && MemberType.GetGenericArguments()[0].IsEnum)
        {
            var enumType = EnumType = MemberType.IsEnum ? MemberType : MemberType.GetGenericArguments()[0];

            if (enumStorage == EnumStorage.AsString)
            {
                DbType = NpgsqlDbType.Varchar;
                PgType = "varchar";

                _parseObject = raw =>
                {
                    if (raw == null)
                    {
                        return null;
                    }

                    return Enum.GetName(enumType, raw);
                };
            }
            else
            {
                DbType = NpgsqlDbType.Integer;
                PgType = "integer";
                _parseObject = raw =>
                {
                    if (raw == null)
                    {
                        return null;
                    }

                    return Convert.ToInt32(raw);
                };
            }
        }
        else if (MemberType.IsDateTime())
        {
            PgType = this.useTimestampWithoutTimeZoneForDateTime
                ? "timestamp without time zone"
                : "timestamp with time zone";
            DbType = this.useTimestampWithoutTimeZoneForDateTime
                ? NpgsqlDbType.Timestamp
                : NpgsqlDbType.TimestampTz;
        }
        else if (MemberType == typeof(DateTimeOffset) || MemberType == typeof(DateTimeOffset?))
        {
            PgType = "timestamp with time zone";
            DbType = NpgsqlDbType.TimestampTz;

            // #6446: Npgsql accepts only offset 0 for timestamptz, and the column keeps the instant only
            _parseObject = raw => raw is DateTimeOffset offset ? offset.ToUniversalTime() : raw;
        }
        else
        {
            DbType = PostgresqlProvider.Instance.ToParameterType(MemberType);
        }
    }

    public MemberInfo[] Members { get;  }

    public string JsonPathSegment => throw new NotSupportedException();
    public string BuildOrderingExpression(Ordering ordering, CasingRule casingRule)
    {
        if (ordering.Direction == OrderingDirection.Desc) return $"{TypedLocator} desc";

        return TypedLocator;
    }

    public IQueryableMember[] Ancestors => InnerMember.Ancestors;
    public Dictionary<string, object> FindOrPlaceChildDictionaryForContainment(Dictionary<string, object> dict)
    {
        throw new NotSupportedException();
    }

    public void PlaceValueInDictionaryForContainment(Dictionary<string, object> dict, ConstantExpression constant)
    {
        throw new NotSupportedException();
    }

    public string NullTestLocator => RawLocator;

    public bool NotNull { get; internal set; }

    /// <summary>
    ///     When true, this duplicated column participates in the document table's primary key
    ///     (in addition to <c>id</c>). Used to satisfy storage engines that require a partitioning
    ///     column to be part of the primary key — e.g. turning the table into a TimescaleDB
    ///     hypertable. The duplicated value must be immutable for a given document id.
    /// </summary>
    public bool PartOfPrimaryKey { get; internal set; }

    public bool OnlyForSearching { get; set; } = false;

    /// <summary>
    ///     Used to override the assigned DbType used by Npgsql when a parameter
    ///     is used in a query against this column
    /// </summary>
    public NpgsqlDbType DbType { get; set; }

    internal virtual UpsertArgument UpsertArgument => new()
    {
        Arg = "arg_" + ColumnName.ToLowerInvariant(),
        Column = ColumnName.ToLowerInvariant(),
        PostgresType = PgType,
        Members = Members,
        DbType = DbType
    };

    public string ColumnName
    {
        get => _columnName;
        set
        {
            _columnName = value;
            TypedLocator = "d." + _columnName;
        }
    }

    internal QueryableMember InnerMember { get; }
    public string MemberName { get; }

    public string PgType { get; set; } // settable so it can be overidden by users

    public string RawLocator => TypedLocator;


    public object GetValueForCompiledQueryParameter(Expression valueExpression)
    {
        var value = valueExpression.Value();
        return _parseObject(value);
    }

    // The enum this column holds the values of, nullable or not
    internal Type? EnumType { get; }

    // The value as this column holds it
    internal object ParseObject(object value) => _parseObject(value);

    string IQueryableMember.SelectorForDuplication(string pgType)
    {
        throw new NotSupportedException();
    }

    public virtual ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        if (constant.Value == null)
        {
            return op switch
            {
                "=" => new IsNullFilter(this),
                "!=" => new IsNotNullFilter(this),
                _ => throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    $"Can only compare property {MemberName} by '=' or '!=' with null value")
            };
        }

        // A compiled query binds an enum the way the serializer stores it, and this column can hold another form
        ISqlFragment parameter = EnumType != null && SerializerSource != null
            ? new DuplicatedEnumParameter(this, SerializerSource(), constant.Value)
            : new CommandParameter(ParseObject(constant.Value), DbType);

        return new ComparisonFilter(this, parameter, op);
    }

    public string JSONBLocator { get; set; }
    public string LocatorForIncludedDocumentId => TypedLocator;

    public string TypedLocator { get; set; }

    void ISqlFragment.Apply(ICommandBuilder builder)
    {
        builder.Append(TypedLocator);
    }

    public Type MemberType => InnerMember.MemberType;

    public string UpdateSqlFragment()
    {
        return $"\"{ColumnName.ToLowerInvariant()}\" = {selectorForDuplication()}";
    }

    /// <summary>
    ///     #6444: the serializer, for the names it stores an enum's members under. Set by the mapping, read only when
    ///     the backfill of an enum duplicated as an integer has to map the stored names back to values.
    /// </summary>
    internal Func<ISerializer>? SerializerSource { get; set; }

    // #6444: the value the backfill and the patch refresh read out of the JSON has to be the one the binder writes
    // on Store. The serializer and DuplicatedFieldEnumStorage can store an enum differently, so map one onto the other
    private string selectorForDuplication()
    {
        var enumType = MemberType.IsEnum
            ? MemberType
            : MemberType.IsNullable() && MemberType.GetGenericArguments()[0].IsEnum
                ? MemberType.GetGenericArguments()[0]
                : null;

        if (enumType != null)
        {
            var raw = InnerMember.RawLocator.RemoveTableAlias("d");
            var values = Enum.GetValues(enumType).Cast<object>().ToArray();

            if (DbType == NpgsqlDbType.Varchar && InnerMember is EnumAsIntegerMember)
            {
                // stored as its number, duplicated as the declared name the binder writes
                var cases = values.Select(v =>
                    $"WHEN '{Convert.ToInt64(v)}' THEN '{quote(Enum.GetName(enumType, v)!)}'");
                return $"CASE {raw} {cases.Join(" ")} END";
            }

            if (DbType == NpgsqlDbType.Integer && InnerMember is EnumAsStringMember && SerializerSource != null)
            {
                // stored under the serializer's name for the member, duplicated as its number
                var serializer = SerializerSource();
                var cases = values.Select(v =>
                    $"WHEN '{quote(EnumMemberNames.Of(serializer, enumType, v))}' THEN {Convert.ToInt64(v)}");
                return $"CASE {raw} {cases.Join(" ")} END";
            }
        }

        return InnerMember.SelectorForDuplication(PgType);
    }

    private static string quote(string value) => value.Replace("'", "''");

    public static DuplicatedField For<T>(StoreOptions options, Expression<Func<T, object>> expression,
        bool useTimestampWithoutTimeZoneForDateTime = true)
    {
        var inner = new DocumentMapping<T>(options).QueryMembers.MemberFor(expression);

        return new DuplicatedField(options.EnumStorage, (QueryableMember)inner, useTimestampWithoutTimeZoneForDateTime);
    }

    // I say you don't need a ForeignKey
    public virtual TableColumn ToColumn()
    {
        return new TableColumn(ColumnName, PgType);
    }


    public IQueryableMember FindMember(MemberInfo member)
    {
        if (member.Name == "Value") return this;

        // Only really using this for string ToLower() and ToUpper()
        if (MemberType == typeof(string))
        {
            return member.Name switch
            {
                nameof(string.ToLower) => new StringMember(this, Casing.Default, member)
                {
                    RawLocator = $"lower({RawLocator})", TypedLocator = $"lower({RawLocator})"
                },
                nameof(string.ToUpper) => new StringMember(this, Casing.Default, member)
                {
                    RawLocator = $"upper({RawLocator})", TypedLocator = $"upper({RawLocator})"
                },
                nameof(string.ToLowerInvariant) => new StringMember(this, Casing.Default, member)
                {
                    RawLocator = $"lower({RawLocator})", TypedLocator = $"lower({RawLocator})"
                },
                nameof(string.ToUpperInvariant) => new StringMember(this, Casing.Default, member)
                {
                    RawLocator = $"upper({RawLocator})", TypedLocator = $"upper({RawLocator})"
                },
                // #5941
                nameof(string.Length) when member is PropertyInfo => new StringLengthMember(this),
                _ => throw Marten.Exceptions.MartenErrorReference.BadLinq($"Marten does not (yet) support the method {member.Name} in duplicated field querying")
            };
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            $"Marten does not (yet) support the method {member.Name} in duplicated field querying");
    }

    public void ReplaceMember(MemberInfo member, IQueryableMember queryableMember)
    {
        // Nothing
    }
}
