#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Linq.Members;

internal class DuplicatedArrayField: DuplicatedField, ICollectionMember, IQueryableMemberCollection,
    IExistsElementSource, IValueCollectionMember
{
    public DuplicatedArrayField(EnumStorage enumStorage, QueryableMember innerMember, bool useTimestampWithoutTimeZoneForDateTime = true, bool notNull = false) : base(enumStorage, innerMember, useTimestampWithoutTimeZoneForDateTime, notNull)
    {
        if (innerMember is not ValueCollectionMember)
            throw new ArgumentOutOfRangeException(nameof(innerMember),
                $"Only collections of simple types can be duplicated. Actual element type: {innerMember.MemberType.FullNameInCode()}");

        ElementType = InnerMember.As<ICollectionMember>().ElementType;
        ExplodeLocator =
            $"UNNEST({ArrayLocator})";

        _innerPgType = PostgresqlProvider.Instance.GetDatabaseType(ElementType, EnumStorage.AsInteger);
        var pgType = PostgresqlProvider.Instance.HasTypeMapping(ElementType) ? _innerPgType + "[]" : "jsonb";
        Element = new SimpleElementMember(ElementType, pgType);

        // #6444: a List<T> (or any collection that is not an array) of a mapped element type defaulted to a jsonb
        // column, while the binder sends a PostgreSQL array and every query here reads the column as one, so no
        // document could be stored. Default it to the array type an array member gets. An explicit pgType still wins.
        if (PgType.Equals("jsonb", StringComparison.OrdinalIgnoreCase) && !ElementType.IsEnum &&
            PostgresqlProvider.Instance.HasTypeMapping(ElementType))
        {
            PgType = pgType;
        }

        _count = new ArrayLengthMember(this);

        IsEmpty = new ArrayIsEmptyFilter(this);
        NotEmpty = new ArrayIsNotEmptyFilter(this);
    }

    private readonly ArrayLengthMember _count;
    private readonly string _innerPgType;


    public ISqlFragment IsEmpty { get; }
    public ISqlFragment NotEmpty { get; }

    string? IExistsElementSource.ExplodedElementSource => $"select elem as data from unnest({TypedLocator}) as elem";

    public Type ElementType { get; }
    public string ExplodeLocator { get; }
    public string ArrayLocator => TypedLocator;
    public IQueryableMember Element { get; }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public Statement AttachSelectManyStatement(CollectionUsage collectionUsage, IStorageSession session,
        SelectorStatement parentStatement, QueryStatistics statistics)
    {
        var statement = ElementType == typeof(string)
            ? new ScalarSelectManyStringStatement(parentStatement)
            : typeof(ScalarSelectManyStatement<>).CloseAndBuildAs<SelectorStatement>(parentStatement,
                session.Serializer, ElementType);

        // #5934: the flattened rows read the exploded CTE, so it has to be declared ahead of them. This used to
        // return the statement unattached, which referenced a CTE the command never declared (42P01), and it
        // skipped every Where(), OrderBy(), paging and Select() after the SelectMany(). The elements are
        // flattened and filtered exactly like the JSONB value collection this field duplicates.
        parentStatement.AddToEnd(statement);

        var elements = ((ValueCollectionMember)InnerMember).SelectManyUsage;

        if (collectionUsage.OrderingExpressions.Any() || collectionUsage.WhereExpressions.Any())
        {
            statement.ConvertToCommonTableExpression(session);

            var selectorStatement = new SelectorStatement
            {
                SelectClause = statement.SelectClause.As<IScalarSelectClause>().CloneToOtherTable(statement.ExportName)
            };
            statement.AddToEnd(selectorStatement);

            return collectionUsage.ConfigureSelectManyStatement(session, elements, selectorStatement, statistics)
                .SelectorStatement();
        }

        return collectionUsage.ConfigureSelectManyStatement(session, elements, statement, statistics)
            .SelectorStatement();
    }

    public ISelectClause BuildSelectClauseForExplosion(string fromObject)
    {
        // #5934: explode the duplicated array column itself. The JSONB locator of a duplicated field is empty,
        // so jsonb_array_elements_text() was handed nothing.
        var selection = $"unnest({RawLocator})";

        return SelectClauseResolvers.Data(ElementType, fromObject, selection);
    }

    /// <summary>
    /// #5934: the number of elements in the duplicated array column, 0 for an empty or null array.
    /// </summary>
    internal string LengthLocator => $"coalesce(array_length({RawLocator}, 1), 0)";

    public ISqlFragment ParseWhereForAny(Expression body, IReadOnlyStoreOptions options)
    {
        var whereClause = new ChildCollectionWhereClause();
        var parser = new WhereClauseParser((StoreOptions)options, this, whereClause);
        parser.Visit(body);

        return whereClause.CompileFragment(this, options.Serializer());
    }

    public IComparableMember ParseComparableForCount(Expression body)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Marten does not (yet) support Linq filters within the Count() expression of a scalar value collection");
    }

    public ISqlFragment ParseWhereForAll(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        return ChildCollectionWhereClause.ParseAll(this, body, (StoreOptions)options);
    }

    public ISqlFragment ParseWhereForContains(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        return new WhereFragment($"? = ANY({TypedLocator})", body.ContainsValueArgument().Value());
    }

    public IQueryableMember FindMember(MemberInfo member)
    {
        // w.ToUpper() or w.Length inside Words.Any(w => ..)
        if (member.DeclaringType == typeof(string))
        {
            return ((ValueCollectionMember)InnerMember).SelectManyUsage.FindMember(member);
        }

        if (member.Name == "Count" || member.Name == "Length")
        {
            return _count;
        }

        // PostgreSQL arrays are 1 based!!!!!!!
        if (member is ArrayIndexMember indexMember)
        {
            if (ElementType == typeof(string))
            {
                return new StringMember(this, Casing.Default, indexMember)
                {
                    RawLocator = $"{RawLocator}[{indexMember.Index + 1}]",
                    TypedLocator = $"{RawLocator}[{indexMember.Index + 1}]"
                };
            }

            return new SimpleCastMember(this, Casing.Default, member, _innerPgType)
            {
                RawLocator = $"{RawLocator}[{indexMember.Index + 1}]",
                TypedLocator = $"CAST({RawLocator}[{indexMember.Index + 1}] as {_innerPgType})"
            };
        }

        throw MartenErrorReference.BadLinq(
            $"Marten does not (yet) support '{member.Name}' of an element of the collection '{MemberName}'");
    }

    public void ReplaceMember(MemberInfo member, IQueryableMember queryableMember)
    {
        throw new NotSupportedException();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IEnumerator<IQueryableMember> GetEnumerator()
    {
        throw new NotSupportedException();
    }
}

internal class ArrayIsEmptyFilter: IReversibleWhereFragment
{
    private readonly DuplicatedArrayField _member;
    private readonly string _text;

    public ArrayIsEmptyFilter(DuplicatedArrayField member)
    {
        _member = member;
        _text = $"({member.RawLocator} is null or coalesce(array_length({member.RawLocator}, 1), 0) = 0)";
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append(_text);
    }

    public ISqlFragment Reverse()
    {
        return _member.NotEmpty;
    }
}

internal class ArrayIsNotEmptyFilter: IReversibleWhereFragment
{
    private readonly string _text;
    private readonly DuplicatedArrayField _member;

    public ArrayIsNotEmptyFilter(DuplicatedArrayField member)
    {
        _text = $"coalesce(array_length({member.RawLocator}, 1), 0) > 0";
        _member = member;
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append(_text);
    }

    public ISqlFragment Reverse()
    {
        return _member.IsEmpty;
    }
}

internal class ArrayLengthMember: QueryableMember, IComparableMember
{
    public ArrayLengthMember(DuplicatedArrayField parent): base(parent, "Count", typeof(int))
    {
        RawLocator = TypedLocator = $"array_length({parent.RawLocator}, 1)";
        Parent = parent;
    }

    public ICollectionMember Parent { get; }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        var def = new CommandParameter(constant);
        return new ComparisonFilter(this, def, op);
    }
}
