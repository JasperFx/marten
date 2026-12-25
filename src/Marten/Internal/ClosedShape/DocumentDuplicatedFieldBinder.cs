#nullable enable
using System;
using System.Data.Common;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using Marten.Internal;
using Marten.Internal.Storage;
using Marten.Linq.Members;
using Npgsql;
using Weasel.Core;

using Weasel.Core.Identity;

namespace Marten.Internal.ClosedShape;

/// <summary>
/// W3 spike (M10): <see cref="IDocumentMetadataBinder{TDoc}"/> for a
/// <see cref="DuplicatedField"/> on the document mapping. Extracts the
/// configured member value from the document via null-safe walk over
/// <see cref="DuplicatedField"/>.<c>Members</c> and binds it to the
/// duplicated column. The canonical value still lives in the
/// <c>data</c> JSON column — duplicated columns are write-only mirrors
/// used for indexing / WHERE-clause pushdown.
/// </summary>
/// <remarks>
/// Read path is a no-op: <see cref="DuplicatedFieldColumn"/> is not
/// <c>ISelectableColumn</c>, so the document SELECT never reads it.
/// Selectors deserialize the value from <c>data</c>.
/// </remarks>
internal sealed class DocumentDuplicatedFieldBinder<TDoc>: IDocumentMetadataBinder<TDoc>
    where TDoc : notnull
{
    private readonly DuplicatedField _field;
    private readonly MemberInfo[] _members;
    private readonly bool _isEnum;
    private readonly Type? _enumType;
    private readonly EnumStorage _enumStorage;
    private readonly PropertyInfo? _valueTypeUnwrap;

    public DocumentDuplicatedFieldBinder(DuplicatedField field, EnumStorage enumStorage)
    {
        _field = field;
        _members = field.Members;
        _enumStorage = enumStorage;

        var leafType = field.MemberType;
        _enumType = Nullable.GetUnderlyingType(leafType) is { IsEnum: true } nullableUnderlying
            ? nullableUnderlying
            : leafType.IsEnum ? leafType : null;
        _isEnum = _enumType is not null;

        // For Duplicate(x => x.SomeStrongTypedWrapper), the member walk
        // yields the wrapper struct (e.g. a Vogen / StronglyTypedId value).
        // _field.DbType already reflects the inner primitive (Uuid / int /
        // long / varchar), so Npgsql will reject the wrapper as a parameter
        // value. Stash the wrapper's inner-value property here and unwrap
        // before binding. Mirrors what ValueTypeIdentification.ToRawSqlValue
        // does for strong-typed ids.
        _valueTypeUnwrap = (field as DuplicatedValueTypeField)?.ValueTypeInfo.ValueProperty;
    }

    public string ColumnName => _field.ColumnName.ToLowerInvariant();

    public string ValueSql => "?";

    public void BindParameter(DbParameter parameter, TDoc document, IStorageSession session)
    {
        ((NpgsqlParameter)parameter).NpgsqlDbType = _field.DbType;

        object? current = document;
        foreach (var member in _members)
        {
            if (current is null) break;
            current = GetMemberValue(member, current);
        }

        if (current is null)
        {
            parameter.Value = DBNull.Value;
            return;
        }

        if (_isEnum)
        {
            parameter.Value = _enumStorage == EnumStorage.AsString
                ? current.ToString()!
                : Convert.ToInt32(current);
            return;
        }

        if (_valueTypeUnwrap is not null)
        {
            current = _valueTypeUnwrap.GetValue(current);
            if (current is null)
            {
                parameter.Value = DBNull.Value;
                return;
            }
        }

        parameter.Value = ToColumnValue(current);
    }

    /// <summary>
    ///     A DateTimeOffset goes to a timestamptz column, which keeps the instant and not the offset, and
    ///     Npgsql accepts only offset 0 for it. Write it in UTC, as the backfill from the stored JSON
    ///     (mt_immutable_timestamptz) already gives the same instant (#6446).
    /// </summary>
    private static object ToColumnValue(object value)
    {
        return value is DateTimeOffset offset && offset.Offset != TimeSpan.Zero
            ? offset.ToUniversalTime()
            : value;
    }

    public void Apply(DbDataReader reader, int columnOrdinal, TDoc document, IStorageSession session)
    {
        // No-op — duplicated columns aren't in the document SELECT.
        // The canonical value is deserialized from the data column.
    }

    // #4828: duplicated fields carry an arbitrary, user-overridable provider parameter type
    // (_field.DbType), which can't be reduced to the neutral StorageColumnType vocabulary — so this
    // binder is not part of the movable set. GetBulkValue is never called for it (the Postgres bulk
    // loader special-cases it and calls WriteToBulkAsync directly); it throws to make that contract loud.
    public BulkColumnValue GetBulkValue(TDoc document)
        => throw new NotSupportedException(
            "Duplicated fields use the Postgres-native bulk path (WriteToBulkAsync); GetBulkValue is not applicable.");

    public Task WriteToBulkAsync(NpgsqlBinaryImporter writer, TDoc document,
        IStorageSerializer serializer, CancellationToken cancellation)
    {
        object? current = document;
        foreach (var member in _members)
        {
            if (current is null) break;
            current = GetMemberValue(member, current);
        }

        if (current is null)
        {
            return writer.WriteNullAsync(cancellation);
        }

        if (_isEnum)
        {
            current = _enumStorage == EnumStorage.AsString
                ? current.ToString()!
                : Convert.ToInt32(current);
        }
        else if (_valueTypeUnwrap is not null)
        {
            current = _valueTypeUnwrap.GetValue(current);
            if (current is null)
            {
                return writer.WriteNullAsync(cancellation);
            }
        }

        return writer.WriteAsync(ToColumnValue(current), BulkDbType(_field), cancellation);
    }

    /// <summary>
    ///     The type to write the column with in a binary COPY. A parameter is cast by the server, but COPY
    ///     wants the column's own type: a string or string[] member is bound as text, while its duplicated
    ///     column is varchar / varchar[], which COPY refused with 42804 (#6447).
    /// </summary>
    internal static NpgsqlTypes.NpgsqlDbType BulkDbType(DuplicatedField field)
    {
        var dbType = field.DbType;
        var arrayFlag = dbType & NpgsqlTypes.NpgsqlDbType.Array;
        if ((dbType & ~NpgsqlTypes.NpgsqlDbType.Array) != NpgsqlTypes.NpgsqlDbType.Text)
        {
            return dbType;
        }

        var pgType = field.PgType?.Trim().ToLowerInvariant() ?? string.Empty;
        return pgType.StartsWith("varchar") || pgType.StartsWith("character varying")
            ? NpgsqlTypes.NpgsqlDbType.Varchar | arrayFlag
            : dbType;
    }

    private static object? GetMemberValue(MemberInfo member, object instance)
    {
        // Hierarchical mappings can declare a duplicated field on a
        // subclass / sub-interface (e.g. Duplicate<IPapaSmurf>(x => x.IsVillageLeader))
        // but rows in the same table can also be the parent class
        // (Smurf) which doesn't carry that member. Treat a type mismatch
        // as "no value for this row" rather than throwing.
        if (member.DeclaringType is { } declaring && !declaring.IsInstanceOfType(instance))
        {
            return null;
        }

        return member switch
        {
            PropertyInfo p => p.GetValue(instance),
            FieldInfo f => f.GetValue(instance),
            _ => null
        };
    }
}
