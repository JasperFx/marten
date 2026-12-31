using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Testing.Harness;

/// <summary>
///     marten#6518 (jasperfx#1321): rebuilding a projection one identity at a time.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     The plan and queue of a rebuild are kept in <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, behind
    ///     Marten's <c>IRebuildByIdentitySource</c>. <c>MartenDatabase.ReadRebuildByIdentityStatusAsync</c> reads the plan
    ///     row, and a projection batch writes no progression for a range whose <c>WritesProgression</c> is false.
    /// </summary>
    public override bool SupportsRebuildByIdentity => true;

    /// <summary>
    ///     jasperfx#1570: the same source queues the values of a tag type and loads their events, from the
    ///     <c>mt_event_tag_*</c> tables or the <c>mt_events.tags</c> hstore column.
    /// </summary>
    public override bool SupportsRebuildByIdentityFromTags => true;

    /// <summary>
    ///     jasperfx#1571: the same source queues the identities of a projection's slice index table and loads the events it
    ///     has rows for.
    /// </summary>
    public override bool SupportsRebuildByIdentityFromSliceIndex => true;

    /// <summary>
    ///     jasperfx#1571: <c>MartenDatabase.CopySliceIndexAsync</c> copies the rows of an older version's slice index
    ///     table.
    /// </summary>
    public override bool SupportsCarryingOverSliceIndexes => true;

    /// <summary>
    ///     jasperfx#1573: the outputs and inputs of a composite's members are kept in <c>mt_rebuild_output</c> and
    ///     <c>mt_rebuild_input</c>, and the projection batch's sessions call <c>EventRange.ReadGuard</c>.
    /// </summary>
    public override bool SupportsRebuildByIdentityOfComposites => true;

    /// <summary>
    ///     jasperfx#1573: the documents are deleted and stored again in the composite's own batch.
    /// </summary>
    public override bool SupportsIdentityRebuildInComposites => true;

    /// <summary>
    ///     Every row of the shard's queues in <c>mt_rebuild_queue</c>, whichever tenant's plan it is in.
    /// </summary>
    public override async Task<long> CountRebuildQueueRowsAsync(ShardName shard, CancellationToken token)
    {
        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"select count(*) from {_store.Options.Events.DatabaseSchemaName}.mt_rebuild_queue where shard_name = :shard",
            conn);
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar, shard.Identity);
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
    }
}
