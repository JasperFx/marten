#nullable enable
using System;
using System.Data.Common;
using Marten.Metadata;

namespace Marten.Internal.ClosedShape;

/// <summary>
///     #6351: <see cref="IDocumentMetadataBinder{TDoc}" /> for the <c>mt_binary</c> column of a document that
///     implements <see cref="IBinaryDocument" />. Writes <see cref="IBinaryDocument.BinaryData" /> to the column
///     on every insert, update, upsert, overwrite and bulk load, and puts the column's bytes back on the document
///     after the selector has deserialized the JSON.
/// </summary>
/// <remarks>
///     Only the parameter type is provider-specific, and it goes through <see cref="IStorageDialect" />, so this
///     binder has no Npgsql dependency and could move to Weasel.Storage as is for Polecat (<c>varbinary(max)</c>)
///     and Fisher (<c>BLOB</c>).
/// </remarks>
internal sealed class DocumentBinaryDataBinder<TDoc>: IDocumentMetadataBinder<TDoc>
    where TDoc : notnull
{
    private readonly IStorageDialect _dialect;

    public DocumentBinaryDataBinder(string columnName, IStorageDialect dialect)
    {
        ColumnName = columnName;
        _dialect = dialect;
    }

    public string ColumnName { get; }

    public string ValueSql => "?";

    public void BindParameter(DbParameter parameter, TDoc document, IStorageSession session)
    {
        _dialect.SetParameterType(parameter, StorageColumnType.Binary);
        parameter.Value = (object?)((IBinaryDocument)document).BinaryData ?? DBNull.Value;
    }

    public void Apply(DbDataReader reader, int columnOrdinal, TDoc document, IStorageSession session)
    {
        // Assigned either way, so a document whose stored payload is NULL reads back with null rather than with
        // whatever a constructor or initializer put there.
        ((IBinaryDocument)document).BinaryData = reader.IsDBNull(columnOrdinal)
            ? null
            : reader.GetFieldValue<byte[]>(columnOrdinal);
    }

    public BulkColumnValue GetBulkValue(TDoc document)
    {
        var bytes = ((IBinaryDocument)document).BinaryData;
        return bytes is null
            ? BulkColumnValue.TypedNull(StorageColumnType.Binary)
            : new BulkColumnValue(bytes, StorageColumnType.Binary);
    }
}
