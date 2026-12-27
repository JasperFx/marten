#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Daemon;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Daemon.Internals;
using Marten.Events.Daemon.Progress;
using Marten.Events.Schema;
using Marten.Internal.Sessions;
using Marten.Linq.QueryHandlers;
using Marten.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Storage;

public partial class MartenDatabase : IEventDatabase
{
    private string _storageIdentifier;

    public Task MarkEventsAsSkipped(long[] sequences, CancellationToken token = default)
    {
        // #5234: under UseTenantPartitionedEvents every tenant draws seq_id from its own
        // mt_events_sequence_{suffix}, so a sequence names the same-numbered event in EVERY
        // tenant's partition, and this overload has no tenant to narrow it with. Refuse instead of
        // skipping every other tenant's event too.
        if (Options.Events.UseTenantPartitionedEvents)
        {
            throw new InvalidOperationException(
                $"Event sequences are numbered per tenant under {nameof(IEventStoreOptions.UseTenantPartitionedEvents)}, so a sequence alone does not identify one event. " +
                $"Call {nameof(MarkEventsAsSkipped)}(string tenantId, long[] sequences, CancellationToken) with the tenant the sequences belong to.");
        }

        return markEventsAsSkippedAsync(null, sequences, token);
    }

    public Task MarkEventsAsSkipped(string tenantId, long[] sequences, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);

        return markEventsAsSkippedAsync(Options.TenantIdStyle.MaybeCorrectTenantId(tenantId), sequences, token);
    }

    private async Task markEventsAsSkippedAsync(string? tenantId, long[] sequences, CancellationToken token)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        // #5234: the same gate as ConjoinedEventFilter. Only a conjoined event store can hold two
        // tenants' events with one seq_id; under any other tenancy style the database is the scope.
        var filterByTenant = tenantId != null && Options.Events.TenancyStyle == TenancyStyle.Conjoined;

        var sql =
            $"update {Options.EventGraph.DatabaseSchemaName}.mt_events set is_skipped = TRUE where seq_id = ANY(:sequences)";
        if (filterByTenant)
        {
            sql += " and tenant_id = :tenant_id";
        }

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            var command = conn.CreateCommand(sql).With("sequences", sequences);
            if (filterByTenant)
            {
                command.With("tenant_id", tenantId!, NpgsqlDbType.Varchar);
            }

            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Persist the extended progression telemetry (heartbeat / agent_status / pause_reason /
    ///     running_on_node, plus the #5048 classified failure columns) the async daemon publishes for a
    ///     shard. Driven by the JasperFx.Events <c>ExtendedProgressionWriter</c> observer on status
    ///     transitions and throttled heartbeats (CritterWatch #750). It never moves a committed
    ///     <c>last_seq_id</c>; the one row it creates is a failure's, for a shard that has not committed yet
    ///     (marten#6127).
    /// </summary>
    public Task WriteExtendedProgressionAsync(ShardState state, CancellationToken token = default)
    {
        return WriteExtendedProgressionAsync([state], token);
    }

    /// <summary>
    ///     Persist the extended progression telemetry for a whole batch of shards on ONE rented
    ///     connection, as ONE SINGLE-ROW STATEMENT PER SHARD. The JasperFx.Events
    ///     <c>ExtendedProgressionWriter</c> coalesces every shard's heartbeat on a database into one batch
    ///     per flush interval and drives this overload, because renting a connection per shard does not
    ///     scale under per-tenant agent fan-out (agents = projections × tenants — jasperfx#553).
    ///     Deliberately plain UPDATE statements instead of a database function, so no schema object is
    ///     added and deployments running <c>AutoCreate.None</c> pick it up without a migration. Semantics
    ///     match the <c>mt_mark_event_progression_extended</c> function this replaced (the function is
    ///     no longer created; a copy left by an older version is harmless): telemetry decoration of
    ///     existing progression rows that never touches <c>last_seq_id</c> / <c>last_updated</c>, and a
    ///     state for a shard without a progression row yet is skipped silently, with one exception below.
    ///     <para>
    ///     marten#6127: a state that carries a <see cref="ShardState.Failure" /> creates the row when there
    ///     isn't one. A shard that pauses on its first batch has never committed, so until this its failure
    ///     (a <c>ParkedLimitReached</c> pause included) was written nowhere, and nothing reading the database
    ///     could see it. The row goes in at the shard's sequence, which for a shard that never committed is
    ///     the floor it started from, so it does not change where the shard starts next time. A shard whose
    ///     floor is above 0 already has its row (the daemon seeds it before starting the shard), so the row
    ///     created here is in practice always at 0, and the shard's first commit replaces it
    ///     (<c>InsertProjectionProgress</c>). An existing row only gets the telemetry, never a new
    ///     <c>last_seq_id</c>.
    ///     </para>
    ///     <para>
    ///     #5167: this used to be ONE <c>UPDATE … FROM unnest(…)</c> covering the whole batch, and that
    ///     is a lock convoy. A multi-row statement takes a row lock on EVERY shard in the batch and holds
    ///     all of them until it commits, so one slow projection batch sitting on one row stalls the
    ///     telemetry write of every OTHER shard on the database — and, transitively, the progress writes
    ///     queued behind those. Measured against PostgreSQL: an unrelated shard's progress write,
    ///     contending with nothing, timed out after 4s queued behind a telemetry statement that had
    ///     locked its row on the way to a different, genuinely contended one; rewritten this way the same
    ///     collision clears in ~1ms and only the genuinely contended row waits. The load-bearing property
    ///     is ONE ROW PER TRANSACTION, so these must stay separate round trips in autocommit — several
    ///     statements batched into one Npgsql command would share an implicit transaction and reproduce
    ///     the convoy exactly. What is amortized is the CONNECTION, which is what jasperfx#553 was about.
    ///     Writes are applied in shard-name order so two writers racing over the same rows cannot take
    ///     their locks in opposite orders. Being separate transactions, a failure partway through leaves
    ///     the earlier rows written — correct for best-effort telemetry, where an all-or-nothing batch
    ///     buys nothing.
    ///     </para>
    ///     <para>
    ///     The <c>is distinct from</c> guard makes a replay of unchanged telemetry an <c>UPDATE 0</c>
    ///     rather than a new tuple version. <c>mt_event_progression</c> is small and hot, and every
    ///     avoided rewrite is also an avoided row lock.
    ///     </para>
    ///     <para>
    ///     #5048 / jasperfx#565: the four <c>failure_*</c> columns follow a different rule from the rest.
    ///     They are written when the state carries a <see cref="ShardState.Failure" />, CLEARED when a
    ///     <see cref="ShardAction.Started" /> arrives without one (a recovered shard must stop reporting
    ///     the reason it paused an hour ago), and otherwise LEFT ALONE. That last case is load-bearing:
    ///     the <c>Stopped</c> publication that follows a pause carries no failure, and an unconditional
    ///     write would erase the reason microseconds after recording it.
    ///     </para>
    /// </summary>
    public async Task WriteExtendedProgressionAsync(IReadOnlyList<ShardState> states, CancellationToken token = default)
    {
        if (states.Count == 0)
        {
            return;
        }

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            using var update = conn.CreateCommand(extendedProgressionSql());
            var updateParameters = new ExtendedProgressionParameters(update);

            // marten#6127: only built when a batch carries a failure, which is rare
            NpgsqlCommand? upsert = null;
            ExtendedProgressionParameters? upsertParameters = null;

            try
            {
                // The writer already hands these over sorted, but a direct caller need not, and the ordering
                // is what keeps two racing writers from deadlocking against each other.
                foreach (var state in states.OrderBy(x => x.ShardName, StringComparer.Ordinal))
                {
                    if (state.Failure == null)
                    {
                        updateParameters.Apply(state);

                        // One ExecuteNonQueryAsync per shard, deliberately: each is its own implicit transaction,
                        // so this loop never holds more than a single row lock at a time.
                        await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        continue;
                    }

                    // marten#6127: a failure must land even when the shard has never committed, so it creates the
                    // row at the position the shard started from if there isn't one. Still one row, one statement.
                    upsert ??= conn.CreateCommand(extendedProgressionUpsertSql());
                    upsertParameters ??= new ExtendedProgressionParameters(upsert, withStartPosition: true);
                    upsertParameters.Apply(state);
                    await upsert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
            finally
            {
                if (upsert != null)
                {
                    await upsert.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // The parameters both extended progression statements bind, by name
    private sealed class ExtendedProgressionParameters
    {
        private readonly NpgsqlParameter _name;
        private readonly NpgsqlParameter _heartbeat;
        private readonly NpgsqlParameter _status;
        private readonly NpgsqlParameter _reason;
        private readonly NpgsqlParameter _node;
        private readonly NpgsqlParameter? _touchFailure;
        private readonly NpgsqlParameter _failureCategory;
        private readonly NpgsqlParameter _failureSequence;
        private readonly NpgsqlParameter _failureEventType;
        private readonly NpgsqlParameter _failureTenantId;
        private readonly NpgsqlParameter _parkedCount;
        private readonly NpgsqlParameter? _startPosition;

        public ExtendedProgressionParameters(NpgsqlCommand command, bool withStartPosition = false)
        {
            _name = command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Varchar));
            _heartbeat = command.Parameters.Add(new NpgsqlParameter("heartbeat", NpgsqlDbType.TimestampTz));
            _status = command.Parameters.Add(new NpgsqlParameter("agent_status", NpgsqlDbType.Varchar));
            _reason = command.Parameters.Add(new NpgsqlParameter("pause_reason", NpgsqlDbType.Text));
            _node = command.Parameters.Add(new NpgsqlParameter("running_on_node", NpgsqlDbType.Integer));
            _failureCategory = command.Parameters.Add(new NpgsqlParameter("failure_category", NpgsqlDbType.Varchar));
            _failureSequence = command.Parameters.Add(new NpgsqlParameter("failure_sequence", NpgsqlDbType.Bigint));
            _failureEventType = command.Parameters.Add(new NpgsqlParameter("failure_event_type", NpgsqlDbType.Varchar));
            _failureTenantId = command.Parameters.Add(new NpgsqlParameter("failure_tenant_id", NpgsqlDbType.Varchar));
            _parkedCount = command.Parameters.Add(new NpgsqlParameter("parked_count", NpgsqlDbType.Integer));

            // The upsert always writes the failure it was handed, so it has no use for touch_failure
            if (withStartPosition)
            {
                _startPosition = command.Parameters.Add(new NpgsqlParameter("start_position", NpgsqlDbType.Bigint));
            }
            else
            {
                _touchFailure = command.Parameters.Add(new NpgsqlParameter("touch_failure", NpgsqlDbType.Boolean));
            }
        }

        public void Apply(ShardState state)
        {
            var failure = state.Failure;

            _name.Value = state.ShardName;
            _heartbeat.Value = (object?)state.LastHeartbeat ?? DBNull.Value;
            _status.Value = (object?)state.AgentStatus ?? DBNull.Value;
            _reason.Value = (object?)state.PauseReason ?? DBNull.Value;
            _node.Value = (object?)state.RunningOnNode ?? DBNull.Value;
            if (_touchFailure != null)
            {
                _touchFailure.Value = failure != null || state.Action == ShardAction.Started;
            }
            _failureCategory.Value = (object?)failure?.Category.ToString() ?? DBNull.Value;
            _failureSequence.Value = (object?)failure?.Event?.Sequence ?? DBNull.Value;
            _failureEventType.Value = (object?)failure?.Event?.EventTypeName ?? DBNull.Value;
            _failureTenantId.Value = (object?)failure?.Event?.TenantId ?? DBNull.Value;
            // marten#6003: null is "not known in this publication" (a start, a pause), not "not parking", so it
            // keeps the last count rather than erasing it
            _parkedCount.Value = (object?)state.ParkedCount ?? DBNull.Value;

            if (_startPosition != null)
            {
                // marten#6127: a shard that never committed publishes the floor it started from as its sequence
                // (SubscriptionAgent sets LastCommitted to the start floor), so this is where it starts again.
                // A shard started at a floor above 0 already has its row (the daemon seeds it before the start),
                // so in practice this only inserts 0 for a shard that really starts at 0.
                _startPosition.Value = Math.Max(state.Sequence, 0);
            }
        }
    }

    private string extendedProgressionSql()
    {
        return $"""
            update {Options.EventGraph.DatabaseSchemaName}.mt_event_progression as p
            set heartbeat = :heartbeat,
                agent_status = :agent_status,
                pause_reason = :pause_reason,
                running_on_node = :running_on_node,
                failure_category = case when :touch_failure then :failure_category else p.failure_category end,
                failure_event_sequence = case when :touch_failure then :failure_sequence else p.failure_event_sequence end,
                failure_event_type = case when :touch_failure then :failure_event_type else p.failure_event_type end,
                failure_event_tenant_id = case when :touch_failure then :failure_tenant_id else p.failure_event_tenant_id end,
                parked_count = coalesce(:parked_count, p.parked_count)
            where p.name = :name
              and (p.heartbeat is distinct from :heartbeat
                or p.agent_status is distinct from :agent_status
                or p.pause_reason is distinct from :pause_reason
                or p.running_on_node is distinct from :running_on_node
                or (:parked_count is not null and p.parked_count is distinct from :parked_count)
                or (:touch_failure
                    and (p.failure_category is distinct from :failure_category
                      or p.failure_event_sequence is distinct from :failure_sequence
                      or p.failure_event_type is distinct from :failure_event_type
                      or p.failure_event_tenant_id is distinct from :failure_tenant_id)))
            """;
    }

    // marten#6127: the write for a state that carries a failure. The update branch is the statement above with the
    // failure always written; the insert branch creates the row of a shard that has not committed yet, at its start
    // position. last_seq_id is only ever set by the insert, never by the update, so a committed position is never
    // moved. The first commit of a shard that starts at 0 replaces a row at 0 (InsertProjectionProgress).
    private string extendedProgressionUpsertSql()
    {
        return $"""
            insert into {Options.EventGraph.DatabaseSchemaName}.mt_event_progression as p
                (name, last_seq_id, heartbeat, agent_status, pause_reason, running_on_node, failure_category,
                 failure_event_sequence, failure_event_type, failure_event_tenant_id, parked_count)
            values (:name, :start_position, :heartbeat, :agent_status, :pause_reason, :running_on_node, :failure_category,
                    :failure_sequence, :failure_event_type, :failure_tenant_id, :parked_count)
            on conflict (name) do update
            set heartbeat = excluded.heartbeat,
                agent_status = excluded.agent_status,
                pause_reason = excluded.pause_reason,
                running_on_node = excluded.running_on_node,
                failure_category = excluded.failure_category,
                failure_event_sequence = excluded.failure_event_sequence,
                failure_event_type = excluded.failure_event_type,
                failure_event_tenant_id = excluded.failure_event_tenant_id,
                parked_count = coalesce(excluded.parked_count, p.parked_count)
            where p.heartbeat is distinct from excluded.heartbeat
               or p.agent_status is distinct from excluded.agent_status
               or p.pause_reason is distinct from excluded.pause_reason
               or p.running_on_node is distinct from excluded.running_on_node
               or (excluded.parked_count is not null and p.parked_count is distinct from excluded.parked_count)
               or p.failure_category is distinct from excluded.failure_category
               or p.failure_event_sequence is distinct from excluded.failure_event_sequence
               or p.failure_event_type is distinct from excluded.failure_event_type
               or p.failure_event_tenant_id is distinct from excluded.failure_event_tenant_id
            """;
    }

    public async Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, CancellationToken token)
    {
        var sql =
            $"select seq_id from {Options.Events.DatabaseSchemaName}.mt_events where timestamp >= :timestamp order by seq_id limit 1";
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();

        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            var raw = await conn.CreateCommand(sql).With("timestamp", timestamp.ToUniversalTime(), NpgsqlDbType.TimestampTz).ExecuteScalarAsync(token).ConfigureAwait(false);
            return raw is DBNull ? null : (long?)raw;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FindEventStoreFloorAtTimeAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #4596 Phase 1 Session 4 — override the jasperfx#407 default-throwing
    /// per-tenant overload. Non-null <paramref name="tenantId"/> adds an
    /// <c>AND tenant_id = :tenantId</c> filter to the events scan so the
    /// returned floor is the earliest sequence at or after the timestamp
    /// <em>belonging to that tenant</em> — Phase 1 partitioned mt_events by
    /// tenant_id so the planner only touches that tenant's partition. Null
    /// preserves the store-global behavior (today's tenantless overload).
    /// </summary>
    public async Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, string? tenantId, CancellationToken token)
    {
        if (tenantId == null)
        {
            return await FindEventStoreFloorAtTimeAsync(timestamp, token).ConfigureAwait(false);
        }

        var sql =
            $"select seq_id from {Options.Events.DatabaseSchemaName}.mt_events where timestamp >= :timestamp and tenant_id = :tenant_id order by seq_id limit 1";
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);
            var raw = await conn
                .CreateCommand(sql)
                .With("timestamp", timestamp.ToUniversalTime(), NpgsqlDbType.TimestampTz)
                .With("tenant_id", tenantId, NpgsqlDbType.Varchar)
                .ExecuteScalarAsync(token).ConfigureAwait(false);
            return raw is null or DBNull ? null : (long?)raw;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FindEventStoreFloorAtTimeAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     jasperfx#1150: for each position, the timestamp of the first non-archived event past it, which is
    ///     the age of the oldest event a shard at that position has not processed yet. Null when nothing lies
    ///     past the position. Answers come back one per position, in the order asked, duplicates included.
    ///     <para>
    ///     One round trip: every distinct position becomes its own <c>order by seq_id limit 1</c> seek in a
    ///     single <see cref="NpgsqlBatch" />, so each lookup reads at most one row off the seq_id index
    ///     instead of counting or scanning. Separate statements rather than one <c>LATERAL</c> join over the
    ///     positions so that a tenant-filtered seek gets a plan with the tenant fixed, which is what lets
    ///     Postgres prune <c>mt_events</c> to one partition under <c>UseTenantPartitionedEvents</c>.
    ///     </para>
    ///     <para>
    ///     A tenant narrows the seek only when events are conjoined (which includes per-tenant partitioning,
    ///     where each tenant draws its own sequence); otherwise the database is the scope and the tenant is
    ///     ignored, as in <see cref="markEventsAsSkippedAsync" />. Archived events are skipped, as the daemon's
    ///     <c>EventLoader</c> skips them.
    ///     </para>
    /// </summary>
    public async Task<IReadOnlyList<PendingEventAge>> FetchFirstEventTimestampsAfterAsync(
        IReadOnlyList<(string? TenantId, long Sequence)> positions, CancellationToken token = default)
    {
        if (positions.Count == 0)
        {
            return [];
        }

        var filterByTenant = Options.Events.TenancyStyle == TenancyStyle.Conjoined ||
                             Options.Events.UseTenantPartitionedEvents;

        // The tenant that actually narrows each seek, so two positions that differ only by an ignored
        // tenant share one statement
        (string? TenantId, long Sequence) lookupFor((string? TenantId, long Sequence) position) =>
            (filterByTenant ? position.TenantId : null, position.Sequence);

        var lookups = positions.Select(lookupFor).Distinct().ToArray();
        var timestamps = new Dictionary<(string? TenantId, long Sequence), DateTimeOffset?>(lookups.Length);

        var table = $"{Options.Events.DatabaseSchemaName}.mt_events";

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var batch = new NpgsqlBatch(conn);
            foreach (var (tenantId, sequence) in lookups)
            {
                var command = new NpgsqlBatchCommand(tenantId == null
                    ? $"select timestamp from {table} where seq_id > $1 and is_archived = false order by seq_id limit 1"
                    : $"select timestamp from {table} where seq_id > $1 and is_archived = false and tenant_id = $2 order by seq_id limit 1");

                command.Parameters.Add(new NpgsqlParameter { Value = sequence, NpgsqlDbType = NpgsqlDbType.Bigint });
                if (tenantId != null)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = tenantId, NpgsqlDbType = NpgsqlDbType.Varchar });
                }

                batch.BatchCommands.Add(command);
            }

            await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
            foreach (var lookup in lookups)
            {
                timestamps[lookup] = await reader.ReadAsync(token).ConfigureAwait(false)
                    ? await reader.GetFieldValueAsync<DateTimeOffset>(0, token).ConfigureAwait(false)
                    : null;

                await reader.NextResultAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No event storage means no events, so every position is caught up
            logMissingEventStorage(e, nameof(FetchFirstEventTimestampsAfterAsync));
            timestamps.Clear();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return positions
            .Select(p => new PendingEventAge(p.TenantId, p.Sequence,
                timestamps.TryGetValue(lookupFor(p), out var timestamp) ? timestamp : null))
            .ToList();
    }

    /// <summary>
    ///     jasperfx#1312 (marten#6206): for each range, how many non-archived events this database holds with
    ///     <c>After &lt; seq_id &lt;= UpTo</c>, so monitoring can report pending work and events processed in
    ///     events rather than in sequence distance. Answers come back one per range, in the order asked,
    ///     echoing each range, duplicates included.
    ///     <para>
    ///     One round trip: every distinct non-empty range becomes its own <c>count(*)</c> over a seq_id range
    ///     in a single <see cref="NpgsqlBatch" />, an index range scan on the seq_id primary key whose cost is
    ///     the number of rows in the range, never a scan of the table. Separate statements for the same reason
    ///     as <see cref="FetchFirstEventTimestampsAfterAsync" />: a tenant-filtered count gets a plan with the
    ///     tenant fixed, which lets Postgres prune <c>mt_events</c> to that tenant's partition under
    ///     <c>UseTenantPartitionedEvents</c>, and <c>is_archived = false</c> prunes the archived partition when
    ///     archived-stream partitioning is on.
    ///     </para>
    ///     <para>
    ///     The tenant rule is <see cref="FetchFirstEventTimestampsAfterAsync" />'s: a tenant narrows the count
    ///     only when events are conjoined (which includes per-tenant partitioning, where each tenant draws its
    ///     own sequence); otherwise the database is the scope and the tenant is ignored. Archived events never
    ///     count, as the daemon's <c>EventLoader</c> skips them. A zero-width or inverted range counts 0 without
    ///     a statement.
    ///     </para>
    /// </summary>
    public async Task<IReadOnlyList<EventRangeCount>> CountEventsInRangesAsync(
        IReadOnlyList<(string? TenantId, long After, long UpTo)> ranges, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(ranges);

        if (ranges.Count == 0)
        {
            return [];
        }

        var filterByTenant = Options.Events.TenancyStyle == TenancyStyle.Conjoined ||
                             Options.Events.UseTenantPartitionedEvents;

        // The tenant that actually narrows each count, so two ranges that differ only by an ignored tenant
        // share one statement
        (string? TenantId, long After, long UpTo) lookupFor((string? TenantId, long After, long UpTo) range) =>
            (filterByTenant ? range.TenantId : null, range.After, range.UpTo);

        // An empty or inverted range holds nothing, so it never reaches the database
        var lookups = ranges.Where(r => r.UpTo > r.After).Select(lookupFor).Distinct().ToArray();
        var counts = new Dictionary<(string? TenantId, long After, long UpTo), long>(lookups.Length);

        if (lookups.Length > 0)
        {
            var table = $"{Options.Events.DatabaseSchemaName}.mt_events";

            await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

            await using var conn = CreateConnection();
            try
            {
                await conn.OpenAsync(token).ConfigureAwait(false);

                await using var batch = new NpgsqlBatch(conn);
                foreach (var (tenantId, after, upTo) in lookups)
                {
                    var command = new NpgsqlBatchCommand(CountEventsInRangeSql(table, tenantId != null));

                    command.Parameters.Add(new NpgsqlParameter { Value = after, NpgsqlDbType = NpgsqlDbType.Bigint });
                    command.Parameters.Add(new NpgsqlParameter { Value = upTo, NpgsqlDbType = NpgsqlDbType.Bigint });
                    if (tenantId != null)
                    {
                        command.Parameters.Add(new NpgsqlParameter { Value = tenantId, NpgsqlDbType = NpgsqlDbType.Varchar });
                    }

                    batch.BatchCommands.Add(command);
                }

                await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
                foreach (var lookup in lookups)
                {
                    await reader.ReadAsync(token).ConfigureAwait(false);
                    counts[lookup] = reader.GetInt64(0);

                    await reader.NextResultAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (isMissingEventStorage(e))
            {
                // No event storage means no events, so every range counts 0
                logMissingEventStorage(e, nameof(CountEventsInRangesAsync));
                counts.Clear();
            }
            finally
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        }

        return ranges
            .Select(r => new EventRangeCount(r.TenantId, r.After, r.UpTo,
                counts.TryGetValue(lookupFor(r), out var count) ? count : 0))
            .ToList();
    }

    /// <summary>
    ///     One range count of <see cref="CountEventsInRangesAsync" />: <c>$1</c> is the exclusive lower bound,
    ///     <c>$2</c> the inclusive upper bound and, when <paramref name="byTenant" />, <c>$3</c> the tenant.
    ///     Internal so a test can EXPLAIN the exact statement.
    /// </summary>
    internal static string CountEventsInRangeSql(string table, bool byTenant) => byTenant
        ? $"select count(*) from {table} where seq_id > $1 and seq_id <= $2 and is_archived = false and tenant_id = $3"
        : $"select count(*) from {table} where seq_id > $1 and seq_id <= $2 and is_archived = false";

    /// <summary>
    ///     jasperfx#1282 (marten#6152): this database's streams counted by aggregate type, read from <c>mt_streams</c>
    ///     alone in one round trip: a grouped count with a conditional count per length threshold, and, unless
    ///     <see cref="AggregateStreamStatsRequest.LongestStreams" /> is zero, one ranking per type for the longest
    ///     streams. The events table is never read.
    /// </summary>
    public async Task<IReadOnlyList<AggregateStreamStats>> FetchAggregateStreamStatsAsync(
        AggregateStreamStatsRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The same rule as FetchFirstEventTimestampsAfterAsync: a tenant only narrows the read where streams
        // carry one
        var tenantId = Options.Events.TenancyStyle == TenancyStyle.Conjoined || Options.Events.UseTenantPartitionedEvents
            ? request.TenantId
            : null;

        var thresholds = request.LengthThresholds;
        var table = $"{Options.Events.DatabaseSchemaName}.{StreamsTable.TableName}";

        // Each statement's own positional parameters: the tenant, when it narrows the read, comes first
        var conditions = new List<string>();
        if (!request.IncludeArchived) conditions.Add("is_archived = false");
        if (tenantId != null) conditions.Add("tenant_id = $1");
        var where = conditions.Count == 0 ? "" : " where " + string.Join(" and ", conditions);
        var next = tenantId == null ? 1 : 2;

        var buckets = string.Concat(thresholds.Select((_, i) =>
            $", count(*) filter (where coalesce(version, 0) >= ${next + i})"));

        var grouped = new NpgsqlBatchCommand(
            "select type, count(*), coalesce(sum(coalesce(version, 0)), 0)::bigint, coalesce(max(version), 0)" +
            $"{buckets} from {table}{where} group by type");
        addTenant(grouped);
        foreach (var threshold in thresholds)
        {
            grouped.Parameters.Add(new NpgsqlParameter { Value = threshold, NpgsqlDbType = NpgsqlDbType.Bigint });
        }

        NpgsqlBatchCommand? ranked = null;
        if (request.LongestStreams > 0)
        {
            ranked = new NpgsqlBatchCommand(
                "select type, id, tenant_id, version from (select type, id, tenant_id, coalesce(version, 0) as version, " +
                "row_number() over (partition by type order by coalesce(version, 0) desc) as rank " +
                $"from {table}{where}) ranked where rank <= ${next} order by type, version desc");
            addTenant(ranked);
            ranked.Parameters.Add(new NpgsqlParameter
            {
                Value = (long)request.LongestStreams, NpgsqlDbType = NpgsqlDbType.Bigint
            });
        }

        // A dictionary key can't be null, so the untagged streams get a key no alias can be
        const string untagged = "\0";
        var stats = new Dictionary<string, (long Count, long Total, long Max, long[] Buckets)>();
        var longest = new Dictionary<string, List<AggregateStreamLength>>();

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var batch = new NpgsqlBatch(conn);
            batch.BatchCommands.Add(grouped);
            if (ranked != null) batch.BatchCommands.Add(ranked);

            await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var counts = new long[thresholds.Count];
                for (var i = 0; i < counts.Length; i++)
                {
                    counts[i] = reader.GetInt64(4 + i);
                }

                stats[await aliasAsync(reader).ConfigureAwait(false)] =
                    (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), counts);
            }

            if (ranked != null)
            {
                await reader.NextResultAsync(token).ConfigureAwait(false);

                var guidIdentity = Options.Events.StreamIdentity == StreamIdentity.AsGuid;
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var alias = await aliasAsync(reader).ConfigureAwait(false);
                    var stream = new AggregateStreamLength(
                        guidIdentity ? reader.GetGuid(1) : Guid.Empty,
                        guidIdentity ? null : reader.GetString(1),
                        await reader.IsDBNullAsync(2, token).ConfigureAwait(false) ? null : reader.GetString(2),
                        reader.GetInt64(3));

                    if (!longest.TryGetValue(alias, out var list))
                    {
                        longest[alias] = list = [];
                    }

                    list.Add(stream);
                }
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No event storage means no streams
            logMissingEventStorage(e, nameof(FetchAggregateStreamStatsAsync));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return stats
            .Select(pair =>
            {
                var alias = pair.Key == untagged ? null : pair.Key;
                var (count, total, max, counts) = pair.Value;

                return new AggregateStreamStats(
                    alias,
                    alias == null ? null : Options.EventGraph.TryResolveAggregateType(alias),
                    count,
                    total,
                    max,
                    thresholds.Select((threshold, i) => new StreamLengthBucket(threshold, counts[i])).ToList(),
                    longest.TryGetValue(pair.Key, out var streams) ? streams : []);
            })
            .ToList();

        void addTenant(NpgsqlBatchCommand command)
        {
            if (tenantId != null)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = tenantId, NpgsqlDbType = NpgsqlDbType.Varchar });
            }
        }

        async Task<string> aliasAsync(DbDataReader reader)
            => await reader.IsDBNullAsync(0, token).ConfigureAwait(false) ? untagged : reader.GetString(0);
    }

    string IEventDatabase.StorageIdentifier => _storageIdentifier;

    /// <summary>
    /// Fetch the highest assigned event sequence number in this database
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<long> FetchHighestEventSequenceNumber(CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);
        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        try
        {
            // #4705: under per-tenant event partitioning the store-global mt_events_sequence is
            // never advanced -- every tenant's events draw seq_id from its own
            // mt_events_sequence_{suffix}, so the global sequence's last_value is stale (reads as 1).
            // Callers use this as a high-water ceiling (e.g. the composite single-pass replay
            // executor); reading the stale 1 made composite shards replay only events 0..1 and
            // stall. Read the real maximum from the events table instead in that mode.
            // A sequence nothing has drawn from reports last_value = 1 with is_called = false, so read 0 then.
            var sql = Options.Events.UseTenantPartitionedEvents
                ? $"select coalesce(max(seq_id), 0) from {Options.Events.DatabaseSchemaName}.mt_events;"
                : $"select case when is_called then last_value else 0 end from {Options.Events.DatabaseSchemaName}.mt_events_sequence;";

            var highest = (long)(await conn
                .CreateCommand(sql)
                .ExecuteScalarAsync(token).ConfigureAwait(false))!;

            return highest;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchHighestEventSequenceNumber));
            return 0;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Fetch the highest <c>seq_id</c> persisted in this database's <c>mt_events</c> table —
    ///     the absolute physical maximum, distinct from the HighWaterMark (max-safe-to-read).
    ///     Returns null when the table is empty.
    /// </summary>
    public async Task<long?> FetchMaxEventSequenceAsync(CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);
        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        try
        {
            // #5652: ask the catalog whether the table is there before asking it for rows. The catch
            // below already keeps a missing table from reaching the caller, but the failed statement
            // still gets as far as Postgres, which logs an ERROR for it. A store with no event type
            // and no projection never has its event tables migrated, and under Wolverine-managed
            // subscription distribution the leader builds a usage descriptor for every store on a
            // ten second heartbeat -- so that steady state is tens of thousands of server-side ERROR
            // lines a day for a store that can never hold an event, burying real ones.
            //
            // This stays within #5511's rule that only Postgres can answer whether the storage is
            // there -- to_regclass is that same question asked without raising, and it answers for a
            // missing schema as well as a missing table. The catch is still needed for the race
            // where the table goes away between the two statements.
            var exists = await conn
                .CreateCommand("select to_regclass(:name) is not null;")
                .With("name", $"{Options.Events.DatabaseSchemaName}.mt_events", NpgsqlDbType.Text)
                .ExecuteScalarAsync(token).ConfigureAwait(false);

            if (exists is not true)
            {
                return null;
            }

            var raw = await conn
                .CreateCommand($"select max(seq_id) from {Options.Events.DatabaseSchemaName}.mt_events;")
                .ExecuteScalarAsync(token).ConfigureAwait(false);

            return raw is null or DBNull ? null : (long?)raw;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchMaxEventSequenceAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }


    /// <summary>
    ///     Fetch the current size of the event store tables, including the current value
    ///     of the event sequence number
    /// </summary>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database
    /// </param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<EventStoreStatistics> FetchEventStoreStatistics(
        CancellationToken token = default)
    {
        // #4705: under per-tenant partitioning the store-global mt_events_sequence is never advanced,
        // so EventSequenceNumber would be stale (reads as 1). Read max(seq_id) in that mode so it stays
        // consistent with FetchHighestEventSequenceNumber / FetchMaxEventSequenceAsync.
        var highWaterSql = Options.Events.UseTenantPartitionedEvents
            ? $"select coalesce(max(seq_id), 0) from {Options.Events.DatabaseSchemaName}.mt_events;"
            : $"select last_value from {Options.Events.DatabaseSchemaName}.mt_events_sequence;";

        var sql = $@"
select count(*) from {Options.Events.DatabaseSchemaName}.mt_events;
select count(*) from {Options.Events.DatabaseSchemaName}.mt_streams;
{highWaterSql}
";

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var statistics = new EventStoreStatistics();

        await using var conn = CreateConnection();

        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            await using var reader = await conn.CreateCommand(sql).ExecuteReaderAsync(token).ConfigureAwait(false);

            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                statistics.EventCount = await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
            }

            await reader.NextResultAsync(token).ConfigureAwait(false);

            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                statistics.StreamCount = await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
            }

            await reader.NextResultAsync(token).ConfigureAwait(false);

            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                statistics.EventSequenceNumber = await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
            }

            return statistics;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchEventStoreStatistics));
            // Zeroed counts, which is the true shape of an event store with no tables.
            return new EventStoreStatistics();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }


    /// <summary>
    ///     #5511: every diagnostic read of the event-store tables answers "nothing" rather than throwing when
    ///     the storage it reads is not there. A store with no event type and no projection has nothing that
    ///     provisions or migrates its event tables — db-apply skips an inactive event store (the same gate that
    ///     keeps <see cref="DeadLetterEvent" /> out of its schema, #4303) and under
    ///     <see cref="AutoCreate.None" /> <c>EnsureStorageExistsAsync</c> creates nothing — so a monitor that
    ///     polls every <see cref="IEventStore" /> in a container used to hit 42P01 on a table that was never
    ///     created, or 42703 on a leftover three-column <c>mt_event_progression</c> (#5509).
    ///     <para>
    ///     This is deliberately a check on the <em>exception</em> and not on configuration. #5510 inferred
    ///     emptiness from <c>AutoCreate.None &amp;&amp; !IsActive</c>, which got the answer right for #5509 and
    ///     wrong everywhere else: it reported no rows for a diagnostics store pointed at a fully provisioned
    ///     database, it read the store-wide <see cref="StoreOptions.AutoCreateSchemaObjects" /> rather than
    ///     this database's own settable <c>AutoCreate</c>, and because <see cref="EventGraph.IsActive" /> is
    ///     derived from a lazily-populated cache it flipped mid-process — the first event appended or read
    ///     registers its type, and the next poll threw the very error the guard existed to prevent.
    ///     Asking Postgres is the only input that is true at the moment of the read.
    ///     </para>
    ///     <para>
    ///     A missing schema reports 42P01 too (verified on PG 17: <c>select 1 from no_such_schema.t</c> is
    ///     "relation does not exist"), so those two codes are the whole set. The chain is walked because the
    ///     Marten LINQ path — which the dead-letter reads use — wraps every <see cref="NpgsqlException" /> in a
    ///     <see cref="Marten.Exceptions.MartenCommandException" /> (see <c>MartenExceptionTransformer</c>), so
    ///     the outer exception is not the Postgres one.
    ///     </para>
    /// </summary>
    private static bool isMissingEventStorage(Exception e)
    {
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn
                })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Debug rather than warning on purpose: the caller is typically a monitor polling on a timer, and the
    ///     condition is steady-state for a store that will never have event storage. It is logged at all so the
    ///     answer is traceable to "could not read" instead of being indistinguishable from "nothing to report".
    /// </summary>
    private void logMissingEventStorage(Exception e, string operation)
    {
        Logger.LogDebug(e,
            "Event storage backing {Operation} does not exist in database {Database}, so no results are reported. This is expected for a store with no event types and no projections; if this store does use the event store, its schema has not been migrated.",
            operation, Identifier);
    }

    /// <summary>
    ///     Check the current progress of all asynchronous projections
    ///     within this database
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<IReadOnlyList<ShardState>> AllProjectionProgress(
        CancellationToken token = default)
    {
        return await AllProjectionProgress(tenantId: null, token).ConfigureAwait(false);
    }

    /// <summary>
    /// #4596 Phase 1 Session 4 — override the jasperfx#407 default-throwing
    /// per-tenant overload. Non-null <paramref name="tenantId"/> filters the
    /// progression rows by the trailing tenant suffix on
    /// <see cref="ShardName.Identity"/> (the
    /// <c>{Name}:{ShardKey}:{tenantId}</c> 3-segment grammar). Null preserves
    /// the today's-behavior "every row" semantics.
    /// </summary>
    public async Task<IReadOnlyList<ShardState>> AllProjectionProgress(string? tenantId, CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var statement = new ProjectionProgressStatement(Options.EventGraph) { TenantId = tenantId };
        var handler = (IQueryHandler<IReadOnlyList<ShardState>>)new ListQueryHandler<ShardState>(
            statement,
            new ShardStateSelector(Options.EventGraph));

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            var builder = new CommandBuilder();
            handler.ConfigureCommand(builder, null);

            await using var reader = await conn.ExecuteReaderAsync(builder, token).ConfigureAwait(false);
            var states = await handler.HandleAsync(reader, null, token).ConfigureAwait(false);

            return tenantId == null ? states : states.Where(x => belongsToTenant(x, tenantId)).ToList();
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(AllProjectionProgress));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #6420: how far every shard of every version of one projection is in this database. Only its own rows are read: a
    /// partitioned database has one for every tenant of every projection.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionPosition>> FetchProjectionPositionsAsync(string projectionName,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        var positions = new List<ProjectionPosition>();
        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                    
                    // As json, because a database that was not migrated yet has no such columns, and no such rights
                    $"select name, coalesce(last_seq_id, 0), (to_jsonb(p) ->> 'side_effect_epoch')::bigint, (to_jsonb(p) ->> 'side_effects_after')::bigint from {Options.EventGraph.ProgressionTable} as p where starts_with(name, :prefix)")
                .With("prefix", projectionName + ":", NpgsqlDbType.Varchar);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (ShardName.TryParse(reader.GetString(0), out var name))
                {
                    positions.Add(readPosition(name!, reader));
                }
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchProjectionPositionsAsync));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return positions;
    }

    private static ProjectionPosition readPosition(ShardName name, DbDataReader reader)
        => new(name, reader.GetInt64(1))
        {
            SideEffects = reader.IsDBNull(2)
                ? null
                : new SideEffectRight(reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3))
        };

    /// <summary>
    /// #6420: hand the side effects of a shard over from one version of its projection to another. A page of either of them that is
    /// not committed yet either waits for this and is refused, or was first and is counted in.
    /// </summary>
    public async Task<bool> TryMoveSideEffectsAsync(SideEffectMove move, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(move);
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var table = Options.EventGraph.ProgressionTable;
        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

        // Two nodes may try the same move, so both take the rows in the same order
        string[] names = [move.From.Identity, move.To.Identity];
        await using (var insert = conn.CreateCommand(
                             $"insert into {table} (name, last_seq_id) select name, 0 from unnest(:names) as name order by name on conflict (name) do nothing")
                         .With("names", names, NpgsqlDbType.Array | NpgsqlDbType.Varchar))
        {
            insert.Transaction = tx;
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var positions = new Dictionary<string, ProjectionPosition>();
        await using (var select = conn.CreateCommand(
                             $"select name, coalesce(last_seq_id, 0), side_effect_epoch, side_effects_after from {table} where name = any(:names) order by name for update")
                         .With("names", names, NpgsqlDbType.Array | NpgsqlDbType.Varchar))
        {
            select.Transaction = tx;
            await using var reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var identity = reader.GetString(0);
                positions[identity] = readPosition(identity == move.From.Identity ? move.From : move.To, reader);
            }
        }

        if (positions.Count < 2 || move.Apply(positions[names[0]], positions[names[1]]) is not { } result)
        {
            await tx.RollbackAsync(token).ConfigureAwait(false);
            return false;
        }

        foreach (var position in new[] { result.From, result.To })
        {
            await using var update = conn.CreateCommand(
                    $"update {table} set last_seq_id = :position, side_effect_position = :position, side_effect_epoch = :epoch, side_effects_after = :after where name = :name")
                .With("position", position.Sequence, NpgsqlDbType.Bigint)
                .With("epoch", (object?)position.SideEffects?.Epoch ?? DBNull.Value, NpgsqlDbType.Bigint)
                .With("after", (object?)position.SideEffects?.After ?? DBNull.Value, NpgsqlDbType.Bigint)
                .With("name", position.Name.Identity, NpgsqlDbType.Varchar);
            update.Transaction = tx;
            await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        await tx.CommitAsync(token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// #5171: the SQL suffix filter narrows the read to rows ending in <c>:{tenantId}</c>, which is the
    /// most a string comparison can do — but <see cref="ShardName.Identity"/> without a tenant is
    /// <c>{Name}:{ShardKey}</c>, so a projection sliced by a shard key that happens to equal a tenant id
    /// ends in the same suffix and would be reported as that tenant's progress. Parsing settles it:
    /// <see cref="ShardName.TryParse"/> puts <c>Foo:acme</c>'s trailing segment in the shard-key slot and
    /// <c>Orders:All:acme</c>'s (and <c>HighWaterMark:acme</c>'s) in the tenant slot. A name that doesn't
    /// parse at all isn't attributable to a tenant, so it's excluded rather than guessed at.
    /// </summary>
    private static bool belongsToTenant(ShardState state, string tenantId)
    {
        return ShardName.TryParse(state.ShardName, out var shard) && shard?.TenantId == tenantId;
    }

    /// <summary>
    /// #4962 / jasperfx#435 — targeted per-cell progression read for a single (projection, tenant).
    /// The <c>mt_event_progression.name</c> column holds a full <see cref="ShardName.Identity"/>, so a
    /// projection name can map to several rows (blue/green versions, custom shard keys, per-tenant
    /// partitions). Resolution:
    /// <list type="bullet">
    /// <item>candidates are the rows whose parsed <see cref="ShardName.Name"/> equals
    /// <paramref name="projectionName"/> and whose parsed <see cref="ShardName.TenantId"/> equals
    /// <paramref name="tenantId"/> — a null <paramref name="tenantId"/> matches only the bare
    /// store-global rows (no tenant suffix);</item>
    /// <item>when several match (a blue/green deploy), the NEWEST version wins, tie-broken on the highest
    /// sequence;</item>
    /// <item>no match returns null.</item>
    /// </list>
    /// <para>
    /// #5172: <see cref="ProjectionProgressRow.AgentStatus"/> and
    /// <see cref="ProjectionProgressRow.LastHeartbeat"/> carry the real persisted values when
    /// <see cref="EventGraph.EnableExtendedProgressionTracking"/> is on — the daemon has written those
    /// columns since jasperfx#537, and this targeted read is exactly the call a monitor makes instead of
    /// pulling every row through <see cref="AllProjectionProgress(string?,CancellationToken)"/>. With
    /// extended tracking off the columns do not exist on the table and both stay null.
    /// </para>
    /// </summary>
    public async ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(
        string projectionName, string? tenantId, CancellationToken token)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var extended = Options.EventGraph.EnableExtendedProgressionTracking;

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            var builder = new CommandBuilder();
            // The trailing ':' guards against a projection whose name is a prefix of another
            // (e.g. "Orders" must not match "OrdersHistory:All").
            // #5541 / jasperfx#924: last_updated is in the fixed head rather than the `extended` tail,
            // because the column is unconditional on the table -- see the note in
            // ProjectionProgressStatement. Ordinals 2 and 3 therefore move by one.
            var columns = extended
                ? "name, last_seq_id, last_updated, agent_status, heartbeat"
                : "name, last_seq_id, last_updated";
            builder.Append(
                $"select {columns} from {Options.EventGraph.DatabaseSchemaName}.mt_event_progression where name like ");
            builder.AppendParameter(projectionName + ":%");

            ShardName? best = null;
            var bestSequence = 0L;
            string? bestStatus = null;
            DateTimeOffset? bestHeartbeat = null;
            DateTimeOffset? bestLastUpdated = null;

            await using var reader = await conn.ExecuteReaderAsync(builder, token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var name = await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false);
                var sequence = await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false);

                if (!ShardName.TryParse(name, out var shard) || shard is null)
                {
                    continue;
                }

                if (shard.Name != projectionName || shard.TenantId != tenantId)
                {
                    continue;
                }

                // Newest version wins; tie-break on the furthest-along sequence.
                if (best is null || shard.Version > best.Version ||
                    (shard.Version == best.Version && sequence > bestSequence))
                {
                    best = shard;
                    bestSequence = sequence;
                    bestLastUpdated = await readNullableStructAsync<DateTimeOffset>(reader, 2, token)
                        .ConfigureAwait(false);

                    if (extended)
                    {
                        bestStatus = await readNullableAsync<string>(reader, 3, token).ConfigureAwait(false);
                        bestHeartbeat = await readNullableStructAsync<DateTimeOffset>(reader, 4, token)
                            .ConfigureAwait(false);
                    }
                }
            }

            return best is null
                ? null
                : new ProjectionProgressRow(projectionName, tenantId, bestSequence, bestStatus, bestHeartbeat)
                {
                    LastUpdated = bestLastUpdated
                };
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(ReadProjectionProgressAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<T?> readNullableAsync<T>(DbDataReader reader, int index, CancellationToken token)
        where T : class
    {
        return await reader.IsDBNullAsync(index, token).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<T>(index, token).ConfigureAwait(false);
    }

    private static async Task<T?> readNullableStructAsync<T>(DbDataReader reader, int index, CancellationToken token)
        where T : struct
    {
        return await reader.IsDBNullAsync(index, token).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<T>(index, token).ConfigureAwait(false);
    }

    /// <summary>
    /// #4975 / jasperfx#529 — exact per-cell progression read. Unlike the
    /// <see cref="ReadProjectionProgressAsync(string,string?,CancellationToken)"/> overload this does no
    /// version/shard collapsing: it looks up the single <c>mt_event_progression</c> row whose <c>name</c>
    /// equals <paramref name="name"/>'s <see cref="ShardName.Identity"/> verbatim, so a blue/green deploy's
    /// versions, a sliced projection's shard keys, and per-tenant partitions each address their own row.
    /// A <see cref="ShardName.ShardKey"/> of <c>All</c> is the projection's global cell. Returns null when no
    /// row exists for that identity. <see cref="ProjectionProgressRow.AgentStatus"/> and
    /// <see cref="ProjectionProgressRow.LastHeartbeat"/> carry the persisted values when
    /// <see cref="EventGraph.EnableExtendedProgressionTracking"/> is on, and stay null when it is off and
    /// the columns do not exist (#5172). <see cref="ProjectionProgressRow.LastUpdated"/> is unconditional
    /// (#5541): the column exists on every progression table, and unlike the heartbeat it says when the ROW
    /// was last written rather than when an agent last reported in.
    /// </summary>
    public async ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(
        ShardName name, CancellationToken token)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var extended = Options.EventGraph.EnableExtendedProgressionTracking;

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            var builder = new CommandBuilder();
            // #5541 / jasperfx#924: as in the sibling overload, last_updated rides the fixed head.
            var columns = extended
                ? "last_seq_id, last_updated, agent_status, heartbeat"
                : "last_seq_id, last_updated";
            builder.Append(
                $"select {columns} from {Options.EventGraph.DatabaseSchemaName}.mt_event_progression where name = ");
            builder.AppendParameter(name.Identity);

            await using var reader = await conn.ExecuteReaderAsync(builder, token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }

            var sequence = await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
            var lastUpdated = await readNullableStructAsync<DateTimeOffset>(reader, 1, token).ConfigureAwait(false);

            if (!extended)
            {
                return new ProjectionProgressRow(name.Name, name.TenantId, sequence, null, null)
                {
                    LastUpdated = lastUpdated
                };
            }

            var status = await readNullableAsync<string>(reader, 2, token).ConfigureAwait(false);
            var heartbeat = await readNullableStructAsync<DateTimeOffset>(reader, 3, token).ConfigureAwait(false);

            return new ProjectionProgressRow(name.Name, name.TenantId, sequence, status, heartbeat)
            {
                LastUpdated = lastUpdated
            };
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(ReadProjectionProgressAsync));
            return null;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #4785 / jasperfx#473 — Marten override of the store-agnostic
    /// <see cref="IEventDatabase.DeleteProjectionProgressByShardNameAsync"/>
    /// (default impl throws). Drops the single <c>mt_event_progression</c> row
    /// whose <c>name</c> matches the raw <see cref="ShardName.Identity"/> verbatim
    /// — bypassing the registered-projection lookup that the
    /// <c>IEventStore&lt;,&gt;.DeleteProjectionProgressAsync</c> path goes through
    /// (and that throws <see cref="ArgumentOutOfRangeException"/> for an
    /// unregistered name). This is the eject path for an orphan shard whose
    /// projection has been renamed/versioned/removed since the row was written.
    /// A non-existent identity is a clean no-op (zero rows affected, no throw).
    /// Per-tenant scoping flows through the identity itself: a
    /// <c>{Name}:{ShardKey}:{tenantId}</c> identity deletes only that tenant's row.
    /// </summary>
    public async Task DeleteProjectionProgressByShardNameAsync(string shardIdentity, CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        try
        {
            var sessionOptions = SessionOptions.ForDatabase(this);
            sessionOptions.AllowAnyTenant = true;
            await using var session = Options.EventGraph.Store.LightweightSession(sessionOptions);

            session.QueueOperation(new DeleteProjectionProgress(Options.EventGraph, shardIdentity));

            await session.SaveChangesAsync(token).ConfigureAwait(false);

            // marten#6003: the ejected version's parked identities and slice index rows go with it
            await DeleteParkedAndSliceIndexRowsForShardAsync(shardIdentity, token).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // #5511: this method already documents a non-existent identity as a clean no-op. A whole
            // missing progression table is the same answer for the same reason -- there is no orphan row
            // to eject -- so it must not be the one call on this surface that throws.
            logMissingEventStorage(e, nameof(DeleteProjectionProgressByShardNameAsync));
        }
    }

    /// <summary>
    ///     marten#4546 / jasperfx#356: count the stored projection/subscription dead letter
    ///     events for a single shard. With SkipApplyErrors on (the JasperFx.Events 2.0 default)
    ///     a failed Apply is recorded as a <see cref="DeadLetterEvent" />, so the accumulation is
    ///     the primary "this projection is unhealthy" signal. DeadLetterEvent is a single-tenanted
    ///     document in the event store schema, so this count spans every tenant sharing this
    ///     database (consistent with <see cref="AllProjectionProgress" />).
    /// </summary>
    public async Task<long> CountDeadLetterEventsAsync(ShardName shard, CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(DeadLetterEvent), token).ConfigureAwait(false);

        try
        {
            // DeadLetterEvent is a Marten document, so query it with LINQ — the JSONB
            // member paths (and serializer Casing) are handled by Marten.
            await using var session = Options.EventGraph.Store.QuerySession(SessionOptions.ForDatabase(this));
            return await session.Query<DeadLetterEvent>()
                .Where(x => x.ProjectionName == shard.Name && x.ShardName == shard.ShardKey)
                .CountAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(CountDeadLetterEventsAsync));
            return 0;
        }
    }

    /// <summary>
    ///     marten#4546 / jasperfx#356: fetch the stored dead letter event counts for this database,
    ///     one row per shard (<see cref="DeadLetterShardCount.ProjectionName" /> +
    ///     <see cref="DeadLetterShardCount.ShardKey" />). Mirrors the "give me every row" shape of
    ///     <see cref="AllProjectionProgress" />.
    /// </summary>
    public async Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(DeadLetterEvent), token).ConfigureAwait(false);

        try
        {
            await using var session = Options.EventGraph.Store.QuerySession(SessionOptions.ForDatabase(this));
            var rows = await session.Query<DeadLetterEvent>()
                .GroupBy(x => new { x.ProjectionName, x.ShardName })
                .Select(g => new { g.Key.ProjectionName, g.Key.ShardName, Count = g.Count() })
                .ToListAsync(token).ConfigureAwait(false);

            return rows
                .Select(x => new DeadLetterShardCount(x.ProjectionName, x.ShardName, x.Count))
                .ToList();
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchDeadLetterCountsAsync));
            return [];
        }
    }

    /// <summary>
    ///     Per-tenant dead-letter counts (CritterWatch#381 / jasperfx#450). Under
    ///     <c>UseTenantPartitionedEvents</c> the dead-letter table stays store-global, but each row
    ///     records the failing event's <see cref="DeadLetterEvent.TenantId" />, so the counts that
    ///     would otherwise collide on <c>{ProjectionName}:{ShardName}</c> are separated per tenant.
    ///     A null <paramref name="tenantId" /> falls back to the store-global (tenant-collapsed) shape.
    /// </summary>
    public async Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(string? tenantId,
        CancellationToken token = default)
    {
        if (tenantId == null)
        {
            return await FetchDeadLetterCountsAsync(token).ConfigureAwait(false);
        }

        await EnsureStorageExistsAsync(typeof(DeadLetterEvent), token).ConfigureAwait(false);

        try
        {
            await using var session = Options.EventGraph.Store.QuerySession(SessionOptions.ForDatabase(this));
            var rows = await session.Query<DeadLetterEvent>()
                .Where(x => x.TenantId == tenantId)
                .GroupBy(x => new { x.ProjectionName, x.ShardName })
                .Select(g => new { g.Key.ProjectionName, g.Key.ShardName, Count = g.Count() })
                .ToListAsync(token).ConfigureAwait(false);

            return rows
                .Select(x => new DeadLetterShardCount(x.ProjectionName, x.ShardName, x.Count, tenantId))
                .ToList();
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchDeadLetterCountsAsync));
            return [];
        }
    }

    /// <summary>
    ///     CritterWatch#369: fetch the stored dead-letter event rows for a single shard — the drill-in
    ///     companion to <see cref="CountDeadLetterEventsAsync" />. Most recent failures first (by event
    ///     sequence), paged. A null <paramref name="tenantId" /> spans every tenant sharing this database;
    ///     under <c>UseTenantPartitionedEvents</c> pass a tenant to scope to one partition.
    /// </summary>
    public async Task<IReadOnlyList<DeadLetterEvent>> QueryDeadLetterEventsAsync(ShardName shard,
        string? tenantId, int offset, int limit, CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(DeadLetterEvent), token).ConfigureAwait(false);

        try
        {
            await using var session = Options.EventGraph.Store.QuerySession(SessionOptions.ForDatabase(this));
            var query = session.Query<DeadLetterEvent>()
                .Where(x => x.ProjectionName == shard.Name && x.ShardName == shard.ShardKey);

            if (tenantId != null)
            {
                query = query.Where(x => x.TenantId == tenantId);
            }

            return await query
                .OrderByDescending(x => x.EventSequence)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(QueryDeadLetterEventsAsync));
            return [];
        }
    }

    public async Task<IReadOnlyList<ShardState>> FetchProjectionProgressFor(ShardName[] names, CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var handler = (IQueryHandler<IReadOnlyList<ShardState>>)new ListQueryHandler<ShardState>(
            new ProjectionProgressStatement(Options.EventGraph){Names = names},
            new ShardStateSelector(Options.EventGraph));

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            var builder = new CommandBuilder();
            handler.ConfigureCommand(builder, null);

            await using var reader = await conn.ExecuteReaderAsync(builder, token).ConfigureAwait(false);
            return await handler.HandleAsync(reader, null, token).ConfigureAwait(false);
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchProjectionProgressFor));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    Task IEventDatabase.WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
    {
        return this.WaitForNonStaleProjectionDataAsync(timeout);
    }

    /// <summary>
    ///     Check the current progress of a single projection or projection shard
    ///     within this database
    /// </summary>
    /// <param name="name"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<long> ProjectionProgressFor(ShardName name,
        CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var statement = new ProjectionProgressStatement(Options.EventGraph) { Name = name };

        var handler = new OneResultHandler<ShardState>(statement,
            new ShardStateSelector(Options.EventGraph), true, false);

        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        try
        {
            var builder = new CommandBuilder();
            handler.ConfigureCommand(builder, null);

            await using var reader = await conn.ExecuteReaderAsync(builder, token).ConfigureAwait(false);
            var state = await handler.HandleAsync(reader, null, token).ConfigureAwait(false);

            return state?.Sequence ?? 0;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(ProjectionProgressFor));
            return 0;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    public Uri DatabaseUri => Describe().DatabaseUri();

    /// <summary>
    ///     marten#6420: the size of the connection pool of this database. A new version of a projection that is built next to
    ///     the version that is served uses at most half of it. Null without a pool.
    /// </summary>
    public int? MaxConnections
    {
        get
        {
            using var connection = CreateConnection();
            var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            return settings.Pooling ? settings.MaxPoolSize : null;
        }
    }

    /// <summary>
    ///     #6420: with the port, unlike the <see cref="DatabaseUri" />, so that two servers on one host each have their own
    ///     limit on building new projection versions
    /// </summary>
    public string ServerKey => Describe().ServerKey;

    /// <summary>
    ///     *If* a projection daemon has been started for this database, this
    ///     is the ShardStateTracker for the running daemon. This is useful in testing
    ///     scenarios
    /// </summary>
    public ShardStateTracker Tracker { get; private set; }

    async Task IEventDatabase.StoreDeadLetterEventAsync(object storage, DeadLetterEvent deadLetterEvent,
        CancellationToken token)
    {
        // #5229: IEventDatabase types this parameter as `object` because each store reads it
        // differently, so the compiler cannot check it and a wrong argument used to land in the
        // catch below -- the method returned successfully having written nothing. A wrong `storage`
        // is a programming error, not a transient storage failure: it is the one thing here that can
        // never succeed on retry, so it must fail loudly at the first call.
        if (storage is not DocumentStore store)
        {
            throw new ArgumentException(
                $"Marten requires the {nameof(DocumentStore)} that owns this database, but was given {storage?.GetType().FullNameInCode() ?? "null"}.",
                nameof(storage));
        }

        try
        {
            await using var session = store.LightweightSession(SessionOptions.ForDatabase(this));
            session.Store(deadLetterEvent);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Shutting down -- the daemon's dead letter block already gave up on this write.
        }
        catch (Exception e)
        {
            // #5229: the daemon must not fail because it could not record a dead letter, but losing
            // one silently leaves an operator with a skipped event, no log line, and nothing to grep
            // for. The projection has already advanced past the event by the time we get here.
            Logger.LogError(e,
                "Unable to persist a dead letter event for projection shard {ProjectionName}:{ShardName} at event sequence {EventSequence} of tenant {TenantId} in database {Database}. The record of this skipped event has been lost.",
                deadLetterEvent.ProjectionName, deadLetterEvent.ShardName, deadLetterEvent.EventSequence,
                deadLetterEvent.TenantId, Identifier);
        }
    }

    Task IEventDatabase.EnsureStorageExistsAsync(Type storageType, CancellationToken token)
    {
        return EnsureStorageExistsAsync(storageType, token).AsTask();
    }

    // #6354: serializes the brief swap of DaemonSettings.Wakeup in StartProjectionDaemon. The settings are shared by
    // every database of a store, and a coordinator can start several databases' daemons at once.
    private static readonly Lock _wakeupInstallLock = new();

    // #6354: every LISTEN wakeup this database built and that is not disposed yet. A daemon disposes its own and
    // drops it from here; disposing the database disposes any left over, from a daemon nobody disposed.
    private readonly Lock _listenWakeupsLock = new();
    private readonly List<PostgresqlListenWakeup> _listenWakeups = new();

    internal IProjectionDaemon StartProjectionDaemon(DocumentStore store, ILogger? logger = null)
    {
        logger ??= store.Options.LogFactory?.CreateLogger<ProjectionDaemon>() ??
                   store.Options.DotNetLogger ?? NullLogger.Instance;

        var detector = new HighWaterDetector(this, Options.EventGraph, logger);

        if (!Options.EventGraph.UseListenNotifyForEventAppends)
        {
            return new ProjectionDaemon(store, this, logger, detector);
        }

        // #6354: one wakeup, and so one LISTEN connection, per daemon, owned by that daemon. It used to be left in
        // the store-wide DaemonSettings.Wakeup with nothing ever disposing it, so every stopped host left a
        // `LISTEN mt_events_appended` session open on each database until the process ended. The daemon's high
        // water agent captures DaemonSettings.Wakeup as it is constructed, so it is installed only for that
        // construction and the previous value put back.
        var wakeup = new PostgresqlListenWakeup(DataSource, logger);
        lock (_listenWakeupsLock)
        {
            _listenWakeups.Add(wakeup);
        }

        ProjectionDaemon daemon;
        var settings = store.Options.Projections;
        lock (_wakeupInstallLock)
        {
            var previous = settings.Wakeup;
            settings.Wakeup = wakeup;
            try
            {
                daemon = new ProjectionDaemon(store, this, logger, detector);
            }
            catch
            {
                ReleaseListenWakeup(wakeup);
                throw;
            }
            finally
            {
                settings.Wakeup = previous;
            }
        }

        daemon.OwnListenWakeup(wakeup);
        return daemon;
    }

    /// <summary>
    ///     #6354: dispose a LISTEN wakeup this database built and stop tracking it. Idempotent.
    /// </summary>
    internal void ReleaseListenWakeup(PostgresqlListenWakeup wakeup)
    {
        lock (_listenWakeupsLock)
        {
            _listenWakeups.Remove(wakeup);
        }

        wakeup.Dispose();
    }

    private void disposeListenWakeups()
    {
        PostgresqlListenWakeup[] wakeups;
        lock (_listenWakeupsLock)
        {
            wakeups = _listenWakeups.ToArray();
            _listenWakeups.Clear();
        }

        foreach (var wakeup in wakeups)
        {
            // Never let one wakeup's teardown stop the database's own
            try
            {
                wakeup.Dispose();
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "Error disposing a LISTEN wakeup of database {Database}", Identifier);
            }
        }
    }
}
