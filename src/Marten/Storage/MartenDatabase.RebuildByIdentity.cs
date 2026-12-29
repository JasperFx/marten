#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Rebuilds;
using Marten.Events.Schema;

namespace Marten.Storage;

// marten#6518: the stored plan of a rebuild by identity (jasperfx#1321) on IEventDatabase
public partial class MartenDatabase
{
    /// <summary>
    /// The plan of a shard's rebuild by identity as it is stored in <c>mt_rebuild_plan</c>, or null when the shard
    /// has none. It is read from the database, so it answers from any process, also while no node runs the rebuild.
    /// </summary>
    /// <remarks>
    /// One read by primary key. <see cref="RebuildByIdentityStatus.EventsApplied" /> is always null: the table has
    /// no column for it.
    /// </remarks>
    public async Task<RebuildByIdentityStatus?> ReadRebuildByIdentityStatusAsync(ShardName shard,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            return await RebuildByIdentityStorage
                .ReadStatusAsync(Options.EventGraph, conn, null, shard, false, token).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No event storage, so nothing was ever rebuilt
            logMissingEventStorage(e, nameof(ReadRebuildByIdentityStatusAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
