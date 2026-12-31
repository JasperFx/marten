#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Rebuilds;
using Npgsql;

namespace Marten.Storage;

// marten#6518: the stored plans of a rebuild by identity (jasperfx#1321) on IEventDatabase
public partial class MartenDatabase
{
    /// <summary>
    /// How far a shard's rebuild by identity is, as it is stored in <c>mt_rebuild_plan</c>, or null when the shard
    /// has none. It is read from the database, so it answers from any process, also while no node runs the rebuild.
    /// </summary>
    /// <remarks>
    /// A rebuild is one plan per tenant: a single plan everywhere but under conjoined tenancy, where this is the
    /// tenants' plans taken together, by the rules of <see cref="RebuildByIdentityStatus.RollUp" />. One aggregate
    /// over the shard's rows of the primary key. <see cref="RebuildByIdentityStatus.EventsApplied" /> is always
    /// null: the table has no column for it.
    /// </remarks>
    public Task<RebuildByIdentityStatus?> ReadRebuildByIdentityStatusAsync(ShardName shard,
        CancellationToken token = default)
        => readRebuildPlansAsync<RebuildByIdentityStatus?>(shard,
            conn => RebuildByIdentityStorage.ReadRollUpAsync(Options.EventGraph, conn, shard, token), null,
            nameof(ReadRebuildByIdentityStatusAsync), token);

    /// <summary>
    /// Every plan of a shard's rebuild by identity, one for each tenant, or none. Under conjoined tenancy that is how
    /// far each tenant is; everywhere else it is the one plan <see cref="ReadRebuildByIdentityStatusAsync" /> answers.
    /// </summary>
    public Task<IReadOnlyList<RebuildByIdentityStatus>> ReadRebuildByIdentityPlansAsync(ShardName shard,
        CancellationToken token = default)
        => readRebuildPlansAsync<IReadOnlyList<RebuildByIdentityStatus>>(shard,
            async conn => await RebuildByIdentityStorage
                .ReadPlansAsync(Options.EventGraph, conn, null, shard, false, token).ConfigureAwait(false), [],
            nameof(ReadRebuildByIdentityPlansAsync), token);

    /// <summary>
    /// jasperfx#1569: every shard of this database whose rebuild by identity is not completed, abandoned ones included,
    /// each as one status. One aggregate over <c>mt_rebuild_plan</c>. It creates and migrates nothing, and answers empty
    /// when the table isn't there.
    /// </summary>
    public async Task<IReadOnlyList<RebuildByIdentityStatus>> ReadUnfinishedRebuildsByIdentityAsync(
        CancellationToken token = default)
    {
        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            return await RebuildByIdentityStorage.ReadUnfinishedAsync(Options.EventGraph, conn, token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No plan table, so nothing was ever rebuilt by identity
            logMissingEventStorage(e, nameof(ReadUnfinishedRebuildsByIdentityAsync));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task<T> readRebuildPlansAsync<T>(ShardName shard, Func<NpgsqlConnection, Task<T>> read, T nothing,
        string caller, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            return await read(conn).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No event storage, so nothing was ever rebuilt
            logMissingEventStorage(e, caller);
            return nothing;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
