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
