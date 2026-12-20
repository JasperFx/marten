using Marten.Internal.CodeGeneration;
using Marten.Schema;
using Weasel.Postgresql.Tables;

namespace Marten.Storage;

/// <summary>
///     #6351: the <c>mt_binary bytea</c> column that holds the payload of a document implementing
///     <see cref="Marten.Metadata.IBinaryDocument" />. Deliberately not a <see cref="Metadata.MetadataColumn" />:
///     it carries document content rather than metadata, so it stays out of <c>MetadataFor()</c> (which would
///     otherwise read the whole payload to answer a question about timestamps) and out of the LINQ metadata
///     members.
/// </summary>
internal class BinaryDataColumn: TableColumn, ISelectableColumn
{
    public BinaryDataColumn(): base(SchemaConstants.BinaryDataColumn, "bytea")
    {
        AllowNulls = true;
    }

    // Selected by every storage style, QueryOnly included: loading the document means loading its payload.
    // A query that only wants the metadata selects it with Select(), which never reads this column.
    public bool ShouldSelect(DocumentMapping mapping, StorageStyle storageStyle) => true;
}
