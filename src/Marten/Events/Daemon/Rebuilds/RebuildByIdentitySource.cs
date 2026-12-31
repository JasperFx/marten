#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Archiving;
using Marten.Events.Daemon.Internals;
using Marten.Events.Daemon.Switchover;
using Marten.Exceptions;
using Marten.Internal.Sessions;
using Marten.Linq.Selectors;
using Marten.Services;
using Marten.Storage;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Events.Daemon.Rebuilds;

/// <summary>
/// marten#6518 / jasperfx#1321: Marten's <see cref="IRebuildByIdentitySource" />, the stored plans and queues of a
/// rebuild by identity on <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, and the reads that fill the queues and
/// load a page of identities.
/// </summary>
/// <remarks>
/// <para>
/// An identity is a stream (<see cref="IdentityAccessClass.SingleStream" /> or <see cref="IdentityAccessClass.Stream" />)
/// or a DCB tag value (<see cref="IdentityAccessClass.Tag" />, jasperfx#1570) or one the projection's slice index lists
/// (<see cref="IdentityAccessClass.SliceIndex" />, jasperfx#1571). Only where the identities come from and which events
/// are read for a page know it: <see cref="appendStreamSeed" /> and <see cref="appendStreamPage" />,
/// <see cref="appendTagSeed" /> and <see cref="appendTagPage" />, or <see cref="appendSliceIndexSeed" /> and
/// <see cref="appendSliceIndexPage" />. The plans, the queues, the completion and the status are the same for all, and
/// <c>mt_rebuild_queue.stream_id</c> holds the identity's text in every case.
/// </para>
/// <para>
/// See <see cref="RebuildByIdentityStorage" /> for how the two tables are keyed: one plan per tenant, each with its
/// own queue.
/// </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Class-level: hydrates IEvent rows through the event storage, as EventLoader does. Event types are preserved by EventGraph registration per the AOT publishing guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Class-level: event deserialization, as in EventLoader. AOT consumers register concrete event types ahead of time.")]
internal sealed partial class RebuildByIdentitySource: IRebuildByIdentitySource
{
    private readonly DocumentStore _store;
    private readonly MartenDatabase _database;
    private readonly EventGraph _events;

    public RebuildByIdentitySource(DocumentStore store, MartenDatabase database)
    {
        _store = store;
        _database = database;
        _events = store.Options.EventGraph;
    }

    private string queueTable => RebuildByIdentityStorage.QueueTable(_events);

    private bool isConjoined => _events.TenancyStyle == TenancyStyle.Conjoined;

    public async Task<IReadOnlyList<RebuildByIdentityPlan>> PrepareAsync(RebuildByIdentityRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        assertCanFindIdentities(request);

        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            // Plans whose queues are all complete are carried on with, whatever ceiling this run asked for. Anything
            // else is replaced. Which tenants the new rebuild has plans for is only known once its queues are
            // filled, so until then it is one plan in state 'seeding', committed first: a monitor sees it, and the
            // shard can't be started over queues that are half there.
            var placeholder = request.Shard.TenantId ?? StorageConstants.DefaultTenantId;
            DateTimeOffset startedAt;
            await using (var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false))
            {
                var stored = await RebuildByIdentityStorage
                    .ReadPlansAsync(_events, conn, tx, request.Shard, true, token).ConfigureAwait(false);

                if (stored.Count > 0 && stored.All(x => x.State == RebuildByIdentityState.Rebuilding))
                {
                    await tx.CommitAsync(token).ConfigureAwait(false);
                    return stored.Select(x => new RebuildByIdentityPlan(request, x, true)).ToList();
                }

                await runAsync(conn, tx, request.Shard, "delete from {queue} where shard_name = :shard", token)
                    .ConfigureAwait(false);
                await runAsync(conn, tx, request.Shard, "delete from {plan} where shard_name = :shard", token)
                    .ConfigureAwait(false);

                // The database's clock. With the ceiling, the start time is what tells these plans from any others
                // of the shard, so it is always later than that of the plans they replace, and it is read back as it
                // is stored: Postgres keeps microseconds, and a value made here would not compare equal to it.
                await using var insert = RebuildByIdentityStorage.ShardCommand(_events, request.Shard,
                    "insert into {plan} (shard_name, tenant_id, ceiling, status, started_at) values (:shard, :tenant, :ceiling, :status, " +
                    "greatest(transaction_timestamp(), :previous + interval '1 microsecond')) returning started_at");
                insert.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, placeholder);
                insert.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, request.Ceiling);
                insert.Parameters.AddWithValue("status", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Seeding);
                insert.Parameters.AddWithValue("previous", NpgsqlDbType.TimestampTz,
                    stored.Count == 0 ? DBNull.Value : stored.Max(x => x.StartedAt).ToUniversalTime());
                insert.Connection = conn;
                insert.Transaction = tx;

                await using (var reader = await insert.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    await reader.ReadAsync(token).ConfigureAwait(false);
                    startedAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, token).ConfigureAwait(false);
                }

                await tx.CommitAsync(token).ConfigureAwait(false);
            }

            // Every tenant's queue is filled by one statement, and every plan becomes 'rebuilding' in its
            // transaction. Interrupted, the transaction is gone and the 'seeding' plan is replaced by the next run.
            await using (var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false))
            {
                await seedAsync(conn, tx, request, token).ConfigureAwait(false);
                await startPlansAsync(conn, tx, request, placeholder, startedAt, token).ConfigureAwait(false);

                var plans = await RebuildByIdentityStorage
                    .ReadPlansAsync(_events, conn, tx, request.Shard, false, token).ConfigureAwait(false);

                if (plans.Count == 0 || plans.Any(x =>
                        x.State != RebuildByIdentityState.Rebuilding || x.StartedAt != startedAt))
                {
                    throw new InvalidOperationException(
                        $"The rebuild by identity of '{request.Shard.Identity}' was replaced or abandoned by another runner while its queue was being filled.");
                }

                await tx.CommitAsync(token).ConfigureAwait(false);
                return plans.Select(x => new RebuildByIdentityPlan(request, x, false)).ToList();
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // The plans of the queues that were just filled: one for every tenant with a queue, all with the ceiling and the
    // start time of the 'seeding' plan, which becomes its own tenant's plan, the one empty plan of a rebuild with
    // nothing to do, or goes.
    private async Task startPlansAsync(NpgsqlConnection conn, NpgsqlTransaction tx, RebuildByIdentityRequest request,
        string placeholder, DateTimeOffset startedAt, CancellationToken token)
    {
        // The tenants of the queue and the length of each one's queue are read off the primary key: the next tenant
        // after the last, and its highest ordinal. Counting the rows would read every one of them a second time.
        await using var plans = RebuildByIdentityStorage.ShardCommand(_events, request.Shard,
            "with recursive tenants(tenant_id) as (" +
            "(select q.tenant_id from {queue} as q where q.shard_name = :shard order by q.tenant_id limit 1) " +
            "union all " +
            "select (select q.tenant_id from {queue} as q where q.shard_name = :shard and q.tenant_id > t.tenant_id order by q.tenant_id limit 1) " +
            "from tenants as t where t.tenant_id is not null) " +
            "insert into {plan} (shard_name, tenant_id, ceiling, total, status, started_at) " +
            "select :shard, t.tenant_id, :ceiling, " +
            "(select q.ordinal from {queue} as q where q.shard_name = :shard and q.tenant_id = t.tenant_id order by q.ordinal desc limit 1), " +
            ":rebuilding, :started from tenants as t where t.tenant_id is not null " +
            "on conflict (shard_name, tenant_id) do update set total = excluded.total, status = excluded.status " +
            "where {plan}.status = :seeding and {plan}.started_at = :started");
        plans.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, request.Ceiling);
        plans.Parameters.AddWithValue("rebuilding", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Rebuilding);
        plans.Parameters.AddWithValue("seeding", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Seeding);
        plans.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz, startedAt.ToUniversalTime());
        plans.Connection = conn;
        plans.Transaction = tx;

        var queued = await plans.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        // What is left of the 'seeding' plan: with no queue at all it is the rebuild's one, empty plan. Otherwise its
        // tenant has nothing to rebuild and gets no plan.
        await using var rest = RebuildByIdentityStorage.ShardCommand(_events, request.Shard,
            queued == 0
                ? "update {plan} set status = :rebuilding, total = 0 where shard_name = :shard and tenant_id = :tenant and status = :seeding and started_at = :started"
                : "delete from {plan} where shard_name = :shard and tenant_id = :tenant and status = :seeding and started_at = :started");
        rest.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, placeholder);
        rest.Parameters.AddWithValue("seeding", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Seeding);
        rest.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz, startedAt.ToUniversalTime());
        if (queued == 0)
        {
            rest.Parameters.AddWithValue("rebuilding", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Rebuilding);
        }

        rest.Connection = conn;
        rest.Transaction = tx;
        await rest.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
        RebuildIdentityTicket? after, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // The plan's own queue, in the order of the primary key and from a key on it, so a page is a range of one
        // index scan: nothing is sorted, and with a ticket to start after, nothing that is done is read again, nor
        // the index entries of the rows the pages before it deleted. Every row of the queue is pending, and saying
        // so here would cost that plan: on a queue that was just filled and has no statistics yet, a filter on
        // status made the planner read the whole queue and sort it, for every page.
        await using var command = new NpgsqlCommand(
            $"select tenant_id, stream_id, ordinal, attempts from {queueTable} where shard_name = :shard and tenant_id = :tenant" +
            (after == null ? "" : " and ordinal > :ordinal") +
            " order by ordinal limit :count");
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.ShardKeyFor(plan.Shard));
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, plan.TenantId);
        command.Parameters.AddWithValue("count", NpgsqlDbType.Integer, Math.Max(count, 1));
        if (after != null)
        {
            command.Parameters.AddWithValue("ordinal", NpgsqlDbType.Bigint, after.Ordinal);
        }

        var tickets = new List<RebuildIdentityTicket>();
        await executeAsync(async conn =>
        {
            command.Connection = conn;
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                tickets.Add(new RebuildIdentityTicket(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.GetInt32(3)));
            }
        }, token).ConfigureAwait(false);

        return tickets;
    }

    public Task<IReadOnlyList<RebuildIdentityEvents>> LoadEventsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(page);
        assertCanFindIdentities(plan.Request);

        return page.Count == 0
            ? Task.FromResult<IReadOnlyList<RebuildIdentityEvents>>([])
            : loadPageAsync(plan, page, token);
    }

    public void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(outcomes);

        martenBatchOf(batch).CompleteRebuildIdentities(plan, outcomes);
    }

    private static ProjectionBatch martenBatchOf(IProjectionBatch batch)
        => batch as ProjectionBatch ?? throw new ArgumentException(
            $"A rebuild by identity completes its queue in Marten's own projection batch, but was given {batch?.GetType().FullNameInCode() ?? "null"}.",
            nameof(batch));

    public Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(exception);

        // Only in this plan's queue, and only while the stored plan is this plan: the same ordinal is another
        // identity in another tenant's plan, and another plan's ticket once this one is replaced
        var command = RebuildByIdentityStorage.ShardCommand(_events, plan.Shard,
            $"update {{queue}} set attempts = attempts + 1, last_error = :error where shard_name = :shard and tenant_id = :tenant and ordinal = :ordinal and status = '{RebuildByIdentityStorage.Pending}' " +
            "and :ticket_tenant = :tenant " +
            "and exists (select 1 from {plan} as p where p.shard_name = :shard and p.tenant_id = :tenant and p.ceiling = :ceiling and p.started_at = :started)");
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text, exception.ToString());
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, plan.TenantId);
        command.Parameters.AddWithValue("ticket_tenant", NpgsqlDbType.Varchar, ticket.TenantId);
        command.Parameters.AddWithValue("ordinal", NpgsqlDbType.Bigint, ticket.Ordinal);
        command.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, plan.Ceiling);
        command.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz,
            plan.Status.StartedAt.ToUniversalTime());

        return executeNonQueryAsync(command, token);
    }

    public async Task CompleteAsync(IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.Count == 0)
        {
            throw new ArgumentException("A rebuild by identity is at least one plan", nameof(plans));
        }

        await inTransactionAsync(async (conn, tx) =>
        {
            await completePlansAsync(conn, tx, plans, token).ConfigureAwait(false);
            await writeProgressionAsync(conn, tx, plans[0].Shard, plans[0].Ceiling, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private async Task completePlansAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token)
    {
        // The plans of one rebuild share their shard, their ceiling and their start
        var first = plans[0];

        // Every plan of the shard at once, and only when the shard's stored plans are this rebuild's, are all
        // being rebuilt, and have nothing left in any queue
        await using var complete = RebuildByIdentityStorage.ShardCommand(_events, first.Shard,
            "update {plan} set status = :completed where shard_name = :shard " +
            "and not exists (select 1 from {queue} where shard_name = :shard) " +
            "and not exists (select 1 from {plan} as p where p.shard_name = :shard and (p.status <> :rebuilding or p.ceiling <> :ceiling or p.started_at <> :started))");
        complete.Parameters.AddWithValue("completed", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Completed);
        complete.Parameters.AddWithValue("rebuilding", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Rebuilding);
        complete.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, first.Ceiling);
        complete.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz,
            first.Status.StartedAt.ToUniversalTime());
        complete.Connection = conn;
        complete.Transaction = tx;

        if (await complete.ExecuteNonQueryAsync(token).ConfigureAwait(false) < 1)
        {
            throw new InvalidOperationException(
                $"The rebuild by identity of '{first.Shard.Identity}' is not at its end: it has identities still pending, or the stored plans are no longer this rebuild's and being rebuilt.");
        }
    }

    private async Task writeProgressionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, ShardName shard, long ceiling,
        CancellationToken token)
    {
        // marten#6519: the switchover's guard on the progression, as before every other write of it
        if (_events.Options.Projections.EnableSwitchover)
        {
            await using var guard = new NpgsqlCommand(ProgressionGuard.SelectAnyone(), conn, tx);
            await guard.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        // The teardown removed the shard's progression. A row at 0 can still be there: it is where a shard that
        // failed before its first commit keeps the failure (marten#6127), and it holds no progress.
        await using (var clear = new NpgsqlCommand(
                         $"delete from {_events.ProgressionTable} where name = :name and last_seq_id = 0", conn, tx))
        {
            clear.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, shard.Identity);
            await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        await using var progress = new NpgsqlCommand(
            $"insert into {_events.ProgressionTable} (name, last_seq_id, last_updated, mode, rebuild_threshold) values (:name, :ceiling, transaction_timestamp(), '{ShardMode.continuous}', 0) " +
            "on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = excluded.last_updated, mode = excluded.mode, rebuild_threshold = excluded.rebuild_threshold",
            conn, tx);
        progress.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, shard.Identity);
        progress.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, ceiling);

        await progress.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task inTransactionAsync(Func<NpgsqlConnection, NpgsqlTransaction, Task> action,
        CancellationToken token)
    {
        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            await action(conn, tx).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public async Task BeginAbandonAsync(ShardName shard, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

            await using var command = RebuildByIdentityStorage.ShardCommand(_events, shard,
                "update {plan} set status = :abandoned where shard_name = :shard and status <> :completed");
            command.Parameters.AddWithValue("abandoned", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Abandoned);
            command.Parameters.AddWithValue("completed", NpgsqlDbType.Varchar, RebuildByIdentityStorage.Completed);
            command.Connection = conn;
            command.Transaction = tx;

            // The abandoned plans stay, and keep the shard from starting until the projection is rebuilt. Their
            // queues go with the change of state: nothing reads them again.
            if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0)
            {
                await runAsync(conn, tx, shard, "delete from {queue} where shard_name = :shard", token)
                    .ConfigureAwait(false);
            }

            await tx.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public async Task AbandonAsync(ShardName shard, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            await runAsync(conn, tx, shard, "delete from {queue} where shard_name = :shard", token)
                .ConfigureAwait(false);
            await runAsync(conn, tx, shard, "delete from {plan} where shard_name = :shard", token)
                .ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task runAsync(NpgsqlConnection conn, NpgsqlTransaction tx, ShardName shard, string sql,
        CancellationToken token)
    {
        await using var command = RebuildByIdentityStorage.ShardCommand(_events, shard, sql);
        command.Connection = conn;
        command.Transaction = tx;

        // The queue of a large store is large, and so is deleting it
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static bool isByTag(RebuildByIdentityRequest request)
        => request.IdentityAccess.Class == IdentityAccessClass.Tag;

    private static void assertCanFindIdentities(RebuildByIdentityRequest request)
    {
        if (request.IdentityAccess.Class is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream) return;
        if (isByTag(request) && request.TagTypes.Count > 0) return;
        if (isBySliceIndex(request) || !request.ReadsStoredEvents) return;

        throw new NotSupportedException(
            $"Marten rebuilds by identity only where an identity is a stream, the value of a tag type or in a slice index, and '{request.Shard.Identity}' is {request.IdentityAccess}");
    }

    // The daemon loader's filters. The request's event types are the projection's IncludedEventTypes, which already
    // hold Archived and the aggregate's Compacted<T>, so no aggregate type is passed for the loader to add them.
    private ISqlFragment[] filtersFor(RebuildByIdentityRequest request)
        => _store.buildEventLoaderFilters(request.EventTypes, request.StreamType, request.IncludeArchivedEvents, [])
            .ToArray();

    private async Task seedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, RebuildByIdentityRequest request,
        CancellationToken token)
    {
        var builder = new CommandBuilder();
        builder.Append($"insert into {queueTable} (shard_name, tenant_id, ordinal, stream_id) select ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(request.Shard), NpgsqlDbType.Varchar);

        // Every tenant's queue in the one statement, each numbered from 1 and newest first, with a fixed order among
        // identities whose latest events tie
        builder.Append(
            ", x.tenant_id, row_number() over (partition by x.tenant_id order by x.latest desc, x.identity), x.identity from (");
        appendSeed(builder, request);
        builder.Append(") as x");

        await using var seed = builder.Compile();
        seed.Connection = conn;
        seed.Transaction = tx;

        // However long reading the events takes: the caller's token is what stops it
        seed.CommandTimeout = 0;
        await seed.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private void appendSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        // jasperfx#1573: a member of a composite also has the identities that documents of earlier stages go to
        if (request.QueuesInputs)
        {
            builder.Append("select a.tenant_id, a.identity, max(a.latest) as latest from (");
            if (request.ReadsStoredEvents)
            {
                appendEventSeed(builder, request);
                builder.Append(" union all ");
            }

            appendInputSeed(builder, request);
            builder.Append(") as a group by a.tenant_id, a.identity");
            return;
        }

        appendEventSeed(builder, request);
    }

    private void appendEventSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        if (isByTag(request))
        {
            appendTagSeed(builder, request);
        }
        else if (isBySliceIndex(request))
        {
            appendSliceIndexSeed(builder, request);
        }
        else
        {
            appendStreamSeed(builder, request);
        }
    }

    // Every stream with at least one event the projection reads at or below the ceiling, with the sequence of its
    // latest such event. From mt_events and never from mt_streams.type: a stream has one aggregate type at most, and
    // any number of projections read it.
    private void appendStreamSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        builder.Append(
            $"select d.tenant_id, d.stream_id::varchar as identity, max(d.seq_id) as latest from {_events.DatabaseSchemaName}.mt_events as d");
        appendSeededEvents(builder, request);
        builder.Append(" group by d.tenant_id, d.stream_id");
    }

    // The rest of a seed's "from mt_events as d", and its where clause: the events the projection reads, at or below the
    // ceiling, of the shard's tenant when it has one
    private void appendSeededEvents(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        // A member of a composite is loaded more event types than the ones that make a document of it
        var filters = filtersFor(request.QueuedEventTypes.Count > 0
            ? request with { EventTypes = request.QueuedEventTypes }
            : request);

        // Only a projection that filters on the stream's aggregate type needs the stream
        if (filters.OfType<AggregateTypeFilter>().Any())
        {
            builder.Append($" inner join {_events.DatabaseSchemaName}.mt_streams as s on d.stream_id = s.id");
            if (isConjoined) builder.Append(" and d.tenant_id = s.tenant_id");

            if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
            {
                builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
            }
        }

        builder.Append(" where d.seq_id <= ");
        builder.AppendParameter(request.Ceiling, NpgsqlDbType.Bigint);

        // A tenant's own shard under per-tenant partitioning: its events only, which also prunes the partitions
        if (request.Shard.TenantId != null)
        {
            builder.Append(" and d.tenant_id = ");
            builder.AppendParameter(request.Shard.TenantId, NpgsqlDbType.Varchar);
        }

        appendFilters(builder, filters);
    }

    private static void appendFilters(CommandBuilder builder, IEnumerable<ISqlFragment> filters)
    {
        foreach (var filter in filters)
        {
            builder.Append(" and ");
            filter.Apply(builder);
        }
    }

    // The same rows the daemon's loader would hand the projection for these streams, in one round trip: its filters,
    // its join to mt_streams for the stream's aggregate type
    private void appendStreamPage(CommandBuilder builder, string[] fields, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        var request = plan.Request;
        var schema = _events.DatabaseSchemaName;

        builder.Append($"select {fields.Select(x => "d." + x).Join(", ")}, s.type as stream_type");
        builder.Append($" from {schema}.mt_events as d inner join {schema}.mt_streams as s on d.stream_id = s.id");

        if (isConjoined) builder.Append(" and d.tenant_id = s.tenant_id");

        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            // #4745: prune the archived mt_streams partition, as the daemon loader does
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        builder.Append(" where d.stream_id = ANY(");
        if (_events.StreamIdentity == StreamIdentity.AsGuid)
        {
            builder.AppendParameter(page.Select(x => Guid.Parse(x.Identity)).Distinct().ToArray(),
                NpgsqlDbType.Uuid | NpgsqlDbType.Array);
        }
        else
        {
            builder.AppendParameter(page.Select(x => x.Identity).Distinct().ToArray(),
                NpgsqlDbType.Varchar | NpgsqlDbType.Array);
        }

        builder.Append(") and d.seq_id <= ");
        builder.AppendParameter(plan.Ceiling, NpgsqlDbType.Bigint);

        // One stream id can be a stream in several tenants, and a page is one tenant's. Whatever this still reads
        // beyond the page's own (tenant, stream) pairs is left out as the rows are read.
        if (isConjoined || plan.Shard.TenantId != null)
        {
            builder.Append(" and d.tenant_id = ANY(");
            builder.AppendParameter(page.Select(x => x.TenantId).Distinct().ToArray(),
                NpgsqlDbType.Varchar | NpgsqlDbType.Array);
            builder.Append(')');
        }

        appendFilters(builder, filtersFor(request));
        builder.Append(" order by d.seq_id");
    }

    // Read from the primary through the event storage, as the daemon's loader reads
    private async Task<IReadOnlyList<RebuildIdentityEvents>> loadPageAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        var request = plan.Request;
        var errors = request.ErrorHandling;
        var isGuid = _events.StreamIdentity == StreamIdentity.AsGuid;

        var storage = (IEventStorage)_store.Options.Providers.StorageFor<IEvent>().QueryOnly;
        var fields = storage.SelectFields();
        var aggregateIndex = fields.Length;

        // Which identity a row was read for. A stream's events say it themselves; an event read by its tag, or through
        // the slice index, has a row for each identity on the page that it belongs to.
        var identityIndex = isByTag(request) || isBySliceIndex(request) ? aggregateIndex + 1 : -1;

        // The tenant of the document, which is the event's own except for a projection across tenants
        string? documentTenantOf(string? eventTenant) => isBySliceIndex(request) ? plan.TenantId : eventTenant;

        var builder = new CommandBuilder();
        if (isByTag(request))
        {
            appendTagPage(builder, fields, plan, page);
        }
        else if (isBySliceIndex(request))
        {
            appendSliceIndexPage(builder, fields, plan, page);
        }
        else
        {
            appendStreamPage(builder, fields, plan, page);
        }

        var events = page.ToDictionary(x => (x.TenantId, x.Identity), _ => new List<IEvent>());
        var unreadable = page.ToDictionary(x => (x.TenantId, x.Identity), _ => new List<UnreadableEvent>());
        var loaded = new List<IEvent>();

        // What each event read by its tag became, for its other rows: one IEvent whatever number of identities it is in
        var read = new Dictionary<long, (IEvent? Event, UnreadableEvent? Unreadable)>();

        var sequenceIndex = Array.IndexOf(fields, "seq_id");
        var streamIndex = Array.IndexOf(fields, "stream_id");
        var tenantIndex = Array.IndexOf(fields, "tenant_id");

        var options = SessionOptions.ForDatabase(_database);
        options.ReadFromPrimary = true;
        await using var session = (QuerySession)_store.QuerySession(options);

        await using (var reader = await session.ExecuteReaderAsync(builder.Compile(), token).ConfigureAwait(false))
        {
            // Past the result of the setting an hstore page starts with
            if (isByTag(request) && isHStore) await reader.NextResultAsync(token).ConfigureAwait(false);

            // An event that can't be read and is skipped is left out and reported with its identity. The daemon
            // records its dead letter once the page is committed; nothing is written here.
            async Task reportAsync(string? identity, long sequence, Guid? streamId, string? streamKey,
                string? tenantId, string? eventTypeName, Exception exception)
            {
                // What the exception doesn't say is taken from the row. Best effort, as in the shard's loader: this is
                // a failure path, and a column that can't be read again must not replace the skip with a new failure.
                try
                {
                    if (sequenceIndex >= 0 && sequence < 0)
                    {
                        sequence = await reader.GetFieldValueAsync<long>(sequenceIndex, token).ConfigureAwait(false);
                    }

                    if (tenantId == null && tenantIndex >= 0)
                    {
                        tenantId = await reader.GetFieldValueAsync<string>(tenantIndex, token).ConfigureAwait(false);
                    }

                    if (streamId == null && streamKey == null && streamIndex >= 0)
                    {
                        if (isGuid)
                        {
                            streamId = await reader.GetFieldValueAsync<Guid>(streamIndex, token).ConfigureAwait(false);
                        }
                        else
                        {
                            streamKey = await reader.GetFieldValueAsync<string>(streamIndex, token)
                                .ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Reported with what is known, or not at all when its identity isn't
                }

                var report = new UnreadableEvent(sequence, streamId, streamKey, tenantId, eventTypeName, exception);
                if (identity != null) read[sequence] = (null, report);

                identity ??= isGuid ? streamId?.ToString("D") : streamKey;
                if (identity != null) addUnreadable(identity, report);
            }

            void addUnreadable(string identity, UnreadableEvent report)
            {
                if (documentTenantOf(report.TenantId) is not { } tenant ||
                    !unreadable.TryGetValue((tenant, identity), out var list)) return;

                // Two of the projection's tag types can carry the same value
                if (list.Count == 0 || !ReferenceEquals(list[^1], report)) list.Add(report);
            }

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string? tagged = null;
                if (identityIndex >= 0)
                {
                    tagged = await reader.GetFieldValueAsync<string>(identityIndex, token).ConfigureAwait(false);
                    var sequence = await reader.GetFieldValueAsync<long>(sequenceIndex, token).ConfigureAwait(false);
                    if (read.TryGetValue(sequence, out var before))
                    {
                        if (before.Unreadable != null)
                        {
                            addUnreadable(tagged, before.Unreadable);
                        }
                        else if (events.TryGetValue((documentTenantOf(before.Event!.TenantId)!, tagged), out var others) &&
                                 (others.Count == 0 || !ReferenceEquals(others[^1], before.Event)))
                        {
                            others.Add(before.Event);
                        }

                        continue;
                    }
                }

                IEvent @event;
                try
                {
                    @event = await ((ISelector<IEvent>)storage).ResolveAsync(reader, token).ConfigureAwait(false);
                }
                catch (UnknownEventTypeException e) when (errors.SkipUnknownEvents)
                {
                    await reportAsync(tagged, -1, null, null, null, e.EventTypeName, e).ConfigureAwait(false);
                    continue;
                }
                catch (EventDeserializationFailureException e) when (errors.SkipSerializationErrors)
                {
                    await reportAsync(tagged, e.Sequence, e.StreamId == Guid.Empty ? null : e.StreamId, e.StreamKey,
                        e.TenantId, e.EventTypeName, e).ConfigureAwait(false);
                    continue;
                }

                var identity = tagged ?? (isGuid ? @event.StreamId.ToString("D") : @event.StreamKey!);
                if (!events.TryGetValue((documentTenantOf(@event.TenantId)!, identity), out var own)) continue;

                if (!await reader.IsDBNullAsync(aggregateIndex, token).ConfigureAwait(false))
                {
                    @event.AggregateTypeName =
                        await reader.GetFieldValueAsync<string>(aggregateIndex, token).ConfigureAwait(false);
                }

                own.Add(@event);
                loaded.Add(@event);
                if (tagged != null) read[@event.Sequence] = (@event, null);
            }
        }

        if (request.IncludeEventTags)
        {
            await EventTagHydrator.HydrateAsync(_events, session, loaded, token).ConfigureAwait(false);
        }

        return page
            .Select(x => new RebuildIdentityEvents(x, events[(x.TenantId, x.Identity)])
            {
                Unreadable = unreadable[(x.TenantId, x.Identity)]
            })
            .ToList();
    }

    private async Task executeNonQueryAsync(NpgsqlCommand command, CancellationToken token)
    {
        await using (command)
        {
            await executeAsync(async conn =>
            {
                command.Connection = conn;
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
    }

    private async Task executeAsync(Func<NpgsqlConnection, Task> action, CancellationToken token)
    {
        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            await action(conn).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
