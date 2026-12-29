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
/// marten#6518 / jasperfx#1321: Marten's <see cref="IRebuildByIdentitySource" />, the stored plan and queue of a
/// rebuild by identity on <c>mt_rebuild_plan</c> and <c>mt_rebuild_queue</c>, and the reads that fill the queue and
/// load a page of identities.
/// </summary>
/// <remarks>
/// <para>
/// Today an identity is a stream (<see cref="IdentityAccessClass.SingleStream" /> or
/// <see cref="IdentityAccessClass.Stream" />). Where the identities come from and how their events are read is the
/// only part that knows it: <see cref="appendStreamSeed" /> and <see cref="loadStreamsAsync" />. The plan, the
/// queue, the completion and the status are the same for any other kind of identity (jasperfx#1570).
/// </para>
/// <para>
/// See <see cref="RebuildByIdentityStorage" /> for how the two tables are keyed and in which order the queue is
/// worked through.
/// </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Class-level: hydrates IEvent rows through the event storage, as EventLoader does. Event types are preserved by EventGraph registration per the AOT publishing guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Class-level: event deserialization, as in EventLoader. AOT consumers register concrete event types ahead of time.")]
internal sealed class RebuildByIdentitySource: IRebuildByIdentitySource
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

    public async Task<RebuildByIdentityPlan> PrepareAsync(RebuildByIdentityRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        assertIdentitiesAreStreams(request);

        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            // A plan whose queue is complete is carried on with, whatever ceiling this run asked for. Anything else
            // is replaced, and the new plan is committed as 'seeding' before its queue is filled: a monitor sees it,
            // and the shard can't be started over a queue that is half there.
            DateTimeOffset startedAt;
            await using (var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false))
            {
                var stored = await RebuildByIdentityStorage
                    .ReadStatusAsync(_events, conn, tx, request.Shard, true, token).ConfigureAwait(false);

                if (stored is { State: RebuildByIdentityState.Rebuilding })
                {
                    await tx.CommitAsync(token).ConfigureAwait(false);
                    return new RebuildByIdentityPlan(request, stored, true);
                }

                await runAsync(conn, tx, request.Shard, "delete from {queue} where shard_name = :shard", token)
                    .ConfigureAwait(false);
                await runAsync(conn, tx, request.Shard,
                    "delete from {plan} where shard_name = :shard and tenant_id = :tenant", token).ConfigureAwait(false);

                await using var insert = RebuildByIdentityStorage.PlanCommand(_events, request.Shard,
                    "insert into {plan} (shard_name, tenant_id, ceiling, status) values (:shard, :tenant, :ceiling, :status) returning started_at");
                insert.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, request.Ceiling);
                insert.Parameters.AddWithValue("status", NpgsqlDbType.Varchar,
                    RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Seeding));
                insert.Connection = conn;
                insert.Transaction = tx;

                // The database's clock, which with the ceiling tells this plan from any other of the shard
                startedAt = (DateTimeOffset)(DateTime)(await insert.ExecuteScalarAsync(token).ConfigureAwait(false))!;
                await tx.CommitAsync(token).ConfigureAwait(false);
            }

            // The queue is filled by one statement, and the plan becomes 'rebuilding' in its transaction. Interrupted,
            // the transaction is gone and the 'seeding' plan is replaced by the next run.
            await using (var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false))
            {
                var total = await seedAsync(conn, tx, request, token).ConfigureAwait(false);

                await using var start = RebuildByIdentityStorage.PlanCommand(_events, request.Shard,
                    "update {plan} set status = :status, total = :total where shard_name = :shard and tenant_id = :tenant and status = :seeding and started_at = :started" +
                    RebuildByIdentityStorage.ReturningPlan);
                start.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz, startedAt.ToUniversalTime());
                start.Parameters.AddWithValue("status", NpgsqlDbType.Varchar,
                    RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Rebuilding));
                start.Parameters.AddWithValue("seeding", NpgsqlDbType.Varchar,
                    RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Seeding));
                start.Parameters.AddWithValue("total", NpgsqlDbType.Bigint, total);
                start.Connection = conn;
                start.Transaction = tx;

                RebuildByIdentityStatus status;
                await using (var reader = await start.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException(
                            $"The rebuild by identity of '{request.Shard.Identity}' was replaced or abandoned by another runner while its queue was being filled.");
                    }

                    status = await RebuildByIdentityStorage.ReadStatusRowAsync(reader, request.Shard, token)
                        .ConfigureAwait(false);
                }

                await tx.CommitAsync(token).ConfigureAwait(false);
                return new RebuildByIdentityPlan(request, status, false);
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan, int count,
        CancellationToken token)
        => NextIdentitiesAsync(plan, null, count, token);

    /// <summary>
    /// The next identities after <paramref name="after" /> in queue order, or from the start of the queue when it is
    /// null. The contract of JasperFx 3.44.0-local.1 has no such argument yet, so the daemon always asks from the
    /// start; the read is a seek on the primary key either way.
    /// </summary>
    internal async Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
        RebuildIdentityTicket? after, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // In the order of the primary key and from a key on it, so a page is a range of one index scan: nothing is
        // sorted, and with a ticket to start after, nothing that is done is read again. Every row of the queue is
        // pending, and saying so here would cost that plan: on a queue that was just filled and has no statistics
        // yet, a filter on status made the planner read the shard's whole queue and sort it, for every page.
        await using var command = new NpgsqlCommand(
            $"select tenant_id, stream_id, ordinal, attempts from {queueTable} where shard_name = :shard" +
            (after == null ? "" : " and (tenant_id, ordinal) > (:tenant, :ordinal)") +
            " order by tenant_id, ordinal limit :count");
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.ShardKeyFor(plan.Shard));
        command.Parameters.AddWithValue("count", NpgsqlDbType.Integer, Math.Max(count, 1));
        if (after != null)
        {
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, after.TenantId);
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
        assertIdentitiesAreStreams(plan.Request);

        return page.Count == 0
            ? Task.FromResult<IReadOnlyList<RebuildIdentityEvents>>([])
            : loadStreamsAsync(plan, page, token);
    }

    public void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(outcomes);

        if (batch is not ProjectionBatch martenBatch)
        {
            throw new ArgumentException(
                $"A rebuild by identity completes its queue in Marten's own projection batch, but was given {batch?.GetType().FullNameInCode() ?? "null"}.",
                nameof(batch));
        }

        martenBatch.CompleteRebuildIdentities(plan, outcomes);
    }

    public Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(exception);

        var command = new NpgsqlCommand(
            $"update {queueTable} set attempts = attempts + 1, last_error = :error where shard_name = :shard and tenant_id = :tenant and ordinal = :ordinal and status = '{RebuildByIdentityStorage.Pending}'");
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text, exception.ToString());
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.ShardKeyFor(plan.Shard));
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, ticket.TenantId);
        command.Parameters.AddWithValue("ordinal", NpgsqlDbType.Bigint, ticket.Ordinal);

        return executeNonQueryAsync(command, token);
    }

    public async Task CompleteAsync(RebuildByIdentityPlan plan, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);

        await _database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

            await using var complete = RebuildByIdentityStorage.PlanCommand(_events, plan.Shard,
                "update {plan} set status = :completed where shard_name = :shard and tenant_id = :tenant and status = :rebuilding and ceiling = :ceiling and started_at = :started " +
                "and not exists (select 1 from {queue} where shard_name = :shard)");
            complete.Parameters.AddWithValue("completed", NpgsqlDbType.Varchar,
                RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Completed));
            complete.Parameters.AddWithValue("rebuilding", NpgsqlDbType.Varchar,
                RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Rebuilding));
            complete.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, plan.Ceiling);
            complete.Parameters.AddWithValue("started", NpgsqlDbType.TimestampTz,
                plan.Status.StartedAt.ToUniversalTime());
            complete.Connection = conn;
            complete.Transaction = tx;

            if (await complete.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException(
                    $"The rebuild by identity of '{plan.Shard.Identity}' is not at its end: it has identities still pending, or the stored plan is no longer this one and being rebuilt.");
            }

            // The teardown removed the shard's progression. A row at 0 can still be there: it is where a shard that
            // failed before its first commit keeps the failure (marten#6127), and it holds no progress.
            await using (var clear = new NpgsqlCommand(
                             $"delete from {_events.ProgressionTable} where name = :name and last_seq_id = 0", conn, tx))
            {
                clear.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, plan.Shard.Identity);
                await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await using var progress = new NpgsqlCommand(
                $"insert into {_events.ProgressionTable} (name, last_seq_id, last_updated, mode, rebuild_threshold) values (:name, :ceiling, transaction_timestamp(), '{ShardMode.continuous}', 0) " +
                "on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = excluded.last_updated, mode = excluded.mode, rebuild_threshold = excluded.rebuild_threshold",
                conn, tx);
            progress.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, plan.Shard.Identity);
            progress.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, plan.Ceiling);

            await progress.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public Task BeginAbandonAsync(ShardName shard, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(shard);

        var command = RebuildByIdentityStorage.PlanCommand(_events, shard,
            "update {plan} set status = :abandoned where shard_name = :shard and tenant_id = :tenant and status <> :completed");
        command.Parameters.AddWithValue("abandoned", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Abandoned));
        command.Parameters.AddWithValue("completed", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Completed));

        return executeNonQueryAsync(command, token);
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
            await runAsync(conn, tx, shard, "delete from {plan} where shard_name = :shard and tenant_id = :tenant",
                token).ConfigureAwait(false);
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
        await using var command = RebuildByIdentityStorage.PlanCommand(_events, shard, sql);
        command.Connection = conn;
        command.Transaction = tx;

        // The queue of a large store is large, and so is deleting it
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static void assertIdentitiesAreStreams(RebuildByIdentityRequest request)
    {
        if (request.IdentityAccess.Class is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream) return;

        throw new NotSupportedException(
            $"Marten rebuilds by identity only where an identity is a stream so far, and '{request.Shard.Identity}' is {request.IdentityAccess}");
    }

    // The projection the plan's shard belongs to, when it is registered. The request carries its event types, but
    // not whether it reads the events' tags, which the daemon's loader takes from the projection.
    private EventFilterable? projectionFor(ShardName shard)
        => _store.Options.Projections.All
            .FirstOrDefault(x => x.Name.EqualsIgnoreCase(shard.Name) && x.Version == shard.Version) as EventFilterable;

    // The daemon loader's filters. The request's event types are the projection's IncludedEventTypes, which already
    // hold Archived and the aggregate's Compacted<T>, so no aggregate type is passed for the loader to add them.
    private ISqlFragment[] filtersFor(RebuildByIdentityRequest request)
        => _store.buildEventLoaderFilters(request.EventTypes, request.StreamType, request.IncludeArchivedEvents, [])
            .ToArray();

    private async Task<long> seedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, RebuildByIdentityRequest request,
        CancellationToken token)
    {
        var builder = new CommandBuilder();
        builder.Append($"insert into {queueTable} (shard_name, tenant_id, ordinal, stream_id) select ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(request.Shard), NpgsqlDbType.Varchar);

        // Newest first, and a fixed order among identities whose latest events tie, which only two tenants'
        // own sequences can do
        builder.Append(
            ", x.tenant_id, row_number() over (order by x.latest desc, x.tenant_id, x.identity), x.identity from (");
        appendStreamSeed(builder, request);
        builder.Append(") as x");

        await using var seed = builder.Compile();
        seed.Connection = conn;
        seed.Transaction = tx;

        // However long reading the events takes: the caller's token is what stops it
        seed.CommandTimeout = 0;

        // The reader's count is a ulong, where ExecuteNonQuery's is an int
        await using var reader = await seed.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.NextResultAsync(token).ConfigureAwait(false))
        {
        }

        return (long)reader.Rows;
    }

    // Every stream with at least one event the projection reads at or below the ceiling, with the sequence of its
    // latest such event. From mt_events and never from mt_streams.type: a stream has one aggregate type at most, and
    // any number of projections read it.
    private void appendStreamSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        var schema = _events.DatabaseSchemaName;
        var filters = filtersFor(request);

        builder.Append(
            $"select d.tenant_id, d.stream_id::varchar as identity, max(d.seq_id) as latest from {schema}.mt_events as d");

        // Only a projection that filters on the stream's aggregate type needs the stream
        if (filters.OfType<AggregateTypeFilter>().Any())
        {
            builder.Append($" inner join {schema}.mt_streams as s on d.stream_id = s.id");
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

        foreach (var filter in filters)
        {
            builder.Append(" and ");
            filter.Apply(builder);
        }

        builder.Append(" group by d.tenant_id, d.stream_id");
    }

    // The same rows the daemon's loader would hand the projection for these streams, in one round trip: its filters,
    // its join to mt_streams for the stream's aggregate type, read from the primary through the event storage
    private async Task<IReadOnlyList<RebuildIdentityEvents>> loadStreamsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        var request = plan.Request;
        var errors = request.ErrorHandling;
        var schema = _events.DatabaseSchemaName;
        var isGuid = _events.StreamIdentity == StreamIdentity.AsGuid;

        var storage = (IEventStorage)_store.Options.Providers.StorageFor<IEvent>().QueryOnly;
        var aggregateIndex = storage.SelectFields().Length;

        var builder = new CommandBuilder();
        builder.Append($"select {storage.SelectFields().Select(x => "d." + x).Join(", ")}, s.type as stream_type");
        builder.Append($" from {schema}.mt_events as d inner join {schema}.mt_streams as s on d.stream_id = s.id");

        if (isConjoined) builder.Append(" and d.tenant_id = s.tenant_id");

        if (_events.UseArchivedStreamPartitioning && !request.IncludeArchivedEvents)
        {
            // #4745: prune the archived mt_streams partition, as the daemon loader does
            builder.Append($" and s.{IsArchivedColumn.ColumnName} = FALSE");
        }

        builder.Append(" where d.stream_id = ANY(");
        if (isGuid)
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

        // One stream id can be a stream in several tenants. What this reads beyond the page's own (tenant, stream)
        // pairs is left out below.
        if (isConjoined || plan.Shard.TenantId != null)
        {
            builder.Append(" and d.tenant_id = ANY(");
            builder.AppendParameter(page.Select(x => x.TenantId).Distinct().ToArray(),
                NpgsqlDbType.Varchar | NpgsqlDbType.Array);
            builder.Append(')');
        }

        foreach (var filter in filtersFor(request))
        {
            builder.Append(" and ");
            filter.Apply(builder);
        }

        builder.Append(" order by d.seq_id");

        var events = page.ToDictionary(x => (x.TenantId, x.Identity), _ => new List<IEvent>());
        var loaded = new List<IEvent>();

        var options = SessionOptions.ForDatabase(_database);
        options.ReadFromPrimary = true;
        await using var session = (QuerySession)_store.QuerySession(options);

        await using (var reader = await session.ExecuteReaderAsync(builder.Compile(), token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                IEvent @event;
                try
                {
                    @event = await ((ISelector<IEvent>)storage).ResolveAsync(reader, token).ConfigureAwait(false);
                }
                catch (UnknownEventTypeException) when (errors.SkipUnknownEvents)
                {
                    continue;
                }
                catch (EventDeserializationFailureException e) when (errors.SkipSerializationErrors)
                {
                    // As the shard's loader does: left out, and recorded
                    await ((IEventDatabase)_database)
                        .StoreDeadLetterEventAsync(_store, e.ToDeadLetterEvent(plan.Shard), token)
                        .ConfigureAwait(false);
                    continue;
                }

                var identity = isGuid ? @event.StreamId.ToString("D") : @event.StreamKey!;
                if (!events.TryGetValue((@event.TenantId, identity), out var own)) continue;

                if (!await reader.IsDBNullAsync(aggregateIndex, token).ConfigureAwait(false))
                {
                    @event.AggregateTypeName =
                        await reader.GetFieldValueAsync<string>(aggregateIndex, token).ConfigureAwait(false);
                }

                own.Add(@event);
                loaded.Add(@event);
            }
        }

        if (projectionFor(plan.Shard) is { IncludeEventTags: true })
        {
            await EventTagHydrator.HydrateAsync(_events, session, loaded, token).ConfigureAwait(false);
        }

        return page.Select(x => new RebuildIdentityEvents(x, events[(x.TenantId, x.Identity)])).ToList();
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
