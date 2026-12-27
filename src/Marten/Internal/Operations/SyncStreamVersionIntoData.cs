#nullable enable
using Marten.Internal.Storage;
using Marten.Schema;
using Weasel.Postgresql;

namespace Marten.Internal.Operations;

/// <summary>
///     #6452. Copies a single stream snapshot's <c>mt_version</c> into its version member in the stored JSON.
///     Under quick append the inline projection runs before the stream's version is known, so the snapshot is
///     projected with version 0 and only the <c>mt_version</c> column gets the stream's version, from
///     <c>mt_streams</c>. The upsert's SQL binds positional slots, so this runs as its own statement right after it
///     in the same batch, so that LINQ on the member and raw JSON readers see the same version a load does.
/// </summary>
internal class SyncStreamVersionIntoData: IOperationFragment, ISqlFragment
{
    private readonly string _sql;

    public SyncStreamVersionIntoData(IDocumentStorage storage, string jsonKey)
    {
        var key = jsonKey.Replace("'", "''");
        _sql =
            $"update {storage.TableName.QualifiedName} as d set data = jsonb_set(d.data, ARRAY['{key}'], to_jsonb(d.{SchemaConstants.VersionColumn}))";
    }

    public void Apply(ICommandBuilder builder)
    {
        builder.Append(_sql);
    }

    // Not Patch: a patch ejects every document of its type from an identity-map session after the save
    public OperationRole Role()
    {
        return OperationRole.Other;
    }
}
