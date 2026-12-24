#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.HighWater;

/// <summary>
///     #6007: a skip of the high water mark is provisional for <see cref="Projections.ProjectionOptions.LateEventDetectionWindow" />.
///     Every skip records the sequence numbers inside its range that had no committed event at the time
///     (<c>mt_high_water_skips.gaps</c>). With <see cref="Projections.ProjectionOptions.EnableLateEventDetection" /> on
///     (#6309, off by default), this checks those numbers on the high water poll, at most once per
///     <see cref="Projections.ProjectionOptions.LateEventProbeInterval" />, and for each event that has since
///     committed in one of them:
///     <list type="bullet">
///         <item>records it in <c>mt_high_water_late_events</c> (exactly once, whichever node finds it first),</item>
///         <item>counts it in the <c>marten.daemon.late_events</c> metric and logs a warning, or an error when the range
///         was skipped by proof that nothing could fill it, because that is a bug in high water detection,</item>
///         <item>and rebuilds the event's stream in every async single-stream projection that handles it, through the
///         per-identity rebuild of the shard running in this process (jasperfx#1201).</item>
///     </list>
///     Other projections and subscriptions are not repaired: they cannot safely take an event out of order.
/// </summary>
/// <remarks>
///     #6309: what a probe costs is bounded three ways.
///     <list type="bullet">
///         <item>Only the owner records and closes. The owner is the node whose daemon runs the database's lead shard,
///         the first of the store's async shards by identity. Under HotCold that is the holder of the lead shard's
///         leadership lock (one lock per shard on a single database, one per database across tenant databases, where
///         the holder runs every shard), and under Wolverine-managed distribution the node the shard is assigned to.
///         Every other node only reads the repairs it owes, when it runs one of the async single-stream projections
///         that can owe one, because only the node running a shard can rebuild inside it.</item>
///         <item>Recording only reads <c>mt_events</c> when an open skip still has gaps to check (a one-time filter in
///         the statement), so an idle database costs the two small statements that close skips and read repairs.</item>
///         <item>Each database probes at its own offset within the interval, hashed from its identifier, so a node that
///         owns many databases does not probe them all at once.</item>
///     </list>
/// </remarks>
internal sealed class LateEventRecovery
{
    private const int PendingRepairBatchSize = 500;

    private readonly MartenDatabase _database;
    private readonly EventGraph _graph;
    private readonly ILogger _logger;
    private readonly object _repairLock = new();

    private long _nextProbeTicks;
    private Task _repairs = Task.CompletedTask;
    private ProjectionDaemon? _daemon;

    private int _ownerProbes;
    private int _repairOnlyProbes;

    private long _nextPurgeTicks;
    private int _purges;

    public LateEventRecovery(MartenDatabase database, EventGraph graph, ILogger logger)
    {
        _database = database;
        _graph = graph;
        _logger = logger;
    }

    /// <summary>
    ///     The daemon this recovery's high water detector polls for. Without one (a detector built for a one-off
    ///     operation) the poll never probes.
    /// </summary>
    internal void AttachDaemon(ProjectionDaemon daemon) => _daemon = daemon;

    /// <summary>
    ///     How many due probes ran as the owner, recording late events and closing skips.
    /// </summary>
    internal int OwnerProbes => Volatile.Read(ref _ownerProbes);

    /// <summary>
    ///     How many due probes only read the repairs this node owes, because another node owns the database.
    /// </summary>
    internal int RepairOnlyProbes => Volatile.Read(ref _repairOnlyProbes);

    /// <summary>
    ///     When the next probe is due, or null before the first poll.
    /// </summary>
    internal DateTimeOffset? NextProbeAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _nextProbeTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    ///     #6312: how many retention purges this node ran as the owner.
    /// </summary>
    internal int Purges => Volatile.Read(ref _purges);

    /// <summary>
    ///     #6312: how often the owner purges the skips and late events past
    ///     <see cref="Projections.ProjectionOptions.HighWaterSkipRetention" />. Settable for tests.
    /// </summary>
    internal TimeSpan PurgeInterval { get; set; } = 1.Hours();

    internal static bool IsEnabled(EventGraph graph)
        => graph.EnableAdvancedAsyncTracking && graph.Options.Projections.EnableLateEventDetection;

    /// <summary>
    ///     Called on every high water poll. Costs a flag check while late event detection is off, and a clock read
    ///     unless a probe is due.
    /// </summary>
    public async Task ProbeIfDueAsync(CancellationToken token)
    {
        if (!IsEnabled(_graph)) return;

        var interval = _graph.Options.Projections.LateEventProbeInterval;
        var now = DateTimeOffset.UtcNow;
        var due = Interlocked.Read(ref _nextProbeTicks);

        // The first poll only finds this database's place in the interval
        if (due == 0)
        {
            Interlocked.CompareExchange(ref _nextProbeTicks, NextProbeAfter(now, interval, probeKey).UtcTicks, 0);
            return;
        }

        if (now.UtcTicks < due) return;

        var next = NextProbeAfter(now, interval, probeKey).UtcTicks;
        if (Interlocked.CompareExchange(ref _nextProbeTicks, next, due) != due) return;

        try
        {
            await ProbeAsNodeAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // Never fail a high water poll over this
            _logger.LogError(e, "Unable to check the skipped high water ranges of database {Database} for late events",
                _database.Identifier);
        }
    }

    /// <summary>
    ///     #6312: called on every high water poll, whether late event detection is on or off. The owner of the
    ///     database purges the skips and late events past the retention, the first time it polls and then once per
    ///     <see cref="PurgeInterval" />. Costs a clock read between purges.
    /// </summary>
    public async Task PurgeIfDueAsync(CancellationToken token)
    {
        if (!_graph.EnableAdvancedAsyncTracking || _graph.Options.Projections.HighWaterSkipRetention == null) return;

        var now = DateTimeOffset.UtcNow.UtcTicks;
        var due = Interlocked.Read(ref _nextPurgeTicks);
        if (due != 0 && now < due) return;

        // #6409: claim the slot only as the owner. High water detection starts before any shard is
        // Running, so IsOwner() is false on the daemon's first poll. Advancing _nextPurgeTicks then
        // would skip the documented first-owner purge and wait a full PurgeInterval. A later poll
        // that finds this node owning the lead shard still sees the unclaimed slot and purges.
        // CompareExchange keeps concurrent polls from both running the purge.
        if (!IsOwner()) return;
        if (Interlocked.CompareExchange(ref _nextPurgeTicks, now + PurgeInterval.Ticks, due) != due) return;

        try
        {
            Interlocked.Increment(ref _purges);
            await PurgeAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // Never fail a high water poll over this. The rows are only kept a little longer.
            _logger.LogError(e,
                "Unable to purge the high water skips and late events past their retention on database {Database}",
                _database.Identifier);
        }
    }

    /// <summary>
    ///     #6312: the retention a purge applies, never shorter than the detection window, or null when rows are kept.
    /// </summary>
    internal static TimeSpan? EffectiveRetention(EventGraph graph)
    {
        var retention = graph.Options.Projections.HighWaterSkipRetention;
        if (retention == null) return null;

        var window = graph.Options.Projections.LateEventDetectionWindow;
        return retention.Value < window ? window : retention.Value;
    }

    /// <summary>
    ///     #6312: deletes the skips and late events past <see cref="Projections.ProjectionOptions.HighWaterSkipRetention" />,
    ///     with the rules of <see cref="PurgeSql" />. Returns how many of each it deleted.
    /// </summary>
    internal async Task<(int Skips, int LateEvents)> PurgeAsync(CancellationToken token)
    {
        var retention = EffectiveRetention(_graph);
        if (retention == null) return (0, 0);

        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand(PurgeSql(_graph));
        cmd.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = retention.Value });
        cmd.Parameters.Add(new NpgsqlParameter("repairs", NpgsqlDbType.Array | NpgsqlDbType.Varchar)
        {
            Value = repairableProjectionNames()
        });

        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);

        var lateEvents = 0;
        if (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            lateEvents = (int)await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
        }

        await reader.NextResultAsync(token).ConfigureAwait(false);

        var skips = 0;
        if (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            skips = (int)await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
        }

        if (skips > 0 || lateEvents > 0)
        {
            _logger.LogInformation(
                "Purged {Skips} high water skip(s) and {LateEvents} late event(s) older than {Retention} from database {Database}",
                skips, lateEvents, retention.Value, _database.Identifier);
        }

        return (skips, lateEvents);
    }

    /// <summary>
    ///     #6312: the two deletes of a retention purge, each returning its count. Parameters: <c>retention</c> and
    ///     <c>repairs</c>, this store's async single-stream projections.
    ///     <list type="bullet">
    ///         <item>A late event goes once it was detected longer ago than the retention, every projection of
    ///         <c>repairs</c> has taken it in, and no open skip still covers it. That last rule keeps an event the
    ///         probe could find again from being recorded, and reported, a second time.</item>
    ///         <item>A skip goes once it was closed longer ago than the retention. With late event detection off, nothing
    ///         closes a skip and nothing reads an open one, so a skip recorded longer ago than the retention goes too.
    ///         With it on, an open skip is never deleted: the probe and the compaction guard still need it.</item>
    ///     </list>
    ///     The late events go first, so the open skips they are checked against are the ones before this purge.
    /// </summary>
    internal static string PurgeSql(EventGraph graph)
    {
        var schema = graph.DatabaseSchemaName;
        var skips = $"{schema}.{EventProgressionSkippingTable.Name}";
        var ledger = $"{schema}.{LateEventsTable.Name}";

        var tenantMatch = graph.UseTenantPartitionedEvents
            ? "s.tenant_id = l.tenant_id"
            : $"(s.tenant_id = '{EventProgressionSkippingTable.GlobalTenant}' or s.tenant_id = l.tenant_id)";

        var expired = IsEnabled(graph)
            ? "closed_at is not null and closed_at < transaction_timestamp() - :retention"
            : "coalesce(closed_at, timestamp) < transaction_timestamp() - :retention";

        return $@"with purged as (
  delete from {ledger} l
  where l.detected_at < transaction_timestamp() - :retention
    and coalesce(l.repaired_projections, '{{}}') @> :repairs
    and not exists (
      select 1 from {skips} s
      where s.closed_at is null and l.seq_id > s.starting_sequence and l.seq_id <= s.ending_sequence and {tenantMatch})
  returning 1)
select count(*) from purged;

with purged as (
  delete from {skips}
  where {expired}
  returning 1)
select count(*) from purged;";
    }

    /// <summary>
    ///     What this node's part in a due probe is: the whole probe on the owner, the repairs it owes on a node that
    ///     runs one of the async single-stream projections, nothing otherwise.
    /// </summary>
    internal async Task<LateEventProbeRole> ProbeAsNodeAsync(CancellationToken token)
    {
        if (IsOwner())
        {
            Interlocked.Increment(ref _ownerProbes);
            await ProbeAsync(token).ConfigureAwait(false);
            return LateEventProbeRole.Owner;
        }

        if (runsRepairableShard())
        {
            Interlocked.Increment(ref _repairOnlyProbes);
            await probeAsync(false, token).ConfigureAwait(false);
            return LateEventProbeRole.RepairsOnly;
        }

        return LateEventProbeRole.None;
    }

    /// <summary>
    ///     True when the daemon this recovery belongs to runs the database's lead shard, for any tenant.
    /// </summary>
    internal bool IsOwner()
    {
        var daemon = _daemon;
        if (daemon == null) return false;

        var lead = LeadShard(_graph);
        if (lead == null) return false;

        return daemon.CurrentAgents().Any(agent => agent.Status == AgentStatus.Running
                                                   && agent.Name.Name == lead.Name
                                                   && agent.Name.ShardKey == lead.ShardKey
                                                   && agent.Name.Version == lead.Version);
    }

    /// <summary>
    ///     The shard whose runner owns late event detection for a database: the first of the store's async shards
    ///     by identity. Every node of one application computes the same one.
    /// </summary>
    /// <remarks>
    ///     #6420: a version that is held runs nowhere, so it can't own this. Versions that waited for a release come
    ///     last even after it, because nodes don't see a release at the same moment.
    /// </remarks>
    internal static ShardName? LeadShard(EventGraph graph)
    {
        return graph.Options.Projections.StartableShards()
            .OrderBy(x => x.Options.WaitsForRelease)
            .ThenBy(x => x.Name.Identity, StringComparer.Ordinal)
            .Select(x => x.Name)
            .FirstOrDefault();
    }

    private bool runsRepairableShard()
    {
        var daemon = _daemon;
        if (daemon == null) return false;

        var repairable = repairableProjectionNames();
        return repairable.Length > 0 && daemon.CurrentAgents()
            .Any(agent => agent.Status == AgentStatus.Running && repairable.Contains(agent.Name.Name));
    }

    private string probeKey => $"{_database.Identifier}:{_graph.DatabaseSchemaName}";

    /// <summary>
    ///     The first probe slot after <paramref name="now" />. A database's slots are <paramref name="interval" />
    ///     apart and offset from the clock by a hash of <paramref name="key" />, so the databases a node owns are
    ///     spread over the interval and keep their place when the owner changes.
    /// </summary>
    internal static DateTimeOffset NextProbeAfter(DateTimeOffset now, TimeSpan interval, string key)
    {
        var intervalTicks = Math.Max(interval.Ticks, 1);
        var offset = (long)(OffsetFraction(key) * intervalTicks);

        var sinceSlot = (now.UtcTicks - offset) % intervalTicks;
        if (sinceSlot < 0) sinceSlot += intervalTicks;

        return new DateTimeOffset(now.UtcTicks - sinceSlot + intervalTicks, TimeSpan.Zero);
    }

    /// <summary>
    ///     A stable fraction in [0, 1) from <paramref name="key" />: FNV-1a, then the MurmurHash3 finalizer, so names
    ///     that differ in one character land far apart.
    /// </summary>
    internal static double OffsetFraction(string key)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in key)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;

        return (hash >> 11) * (1.0 / (1UL << 53));
    }

    /// <summary>
    ///     The owner's probe: record late events, close finished skips, and start the repairs this node owes.
    /// </summary>
    internal Task ProbeAsync(CancellationToken token) => probeAsync(true, token);

    private async Task probeAsync(bool asOwner, CancellationToken token)
    {
        var schema = _graph.DatabaseSchemaName;
        var skips = $"{schema}.{EventProgressionSkippingTable.Name}";
        var ledger = $"{schema}.{LateEventsTable.Name}";

        // 1. Record every event that has committed inside a recorded gap of an open skip. The insert's conflict
        //    rule is what makes each late event reported once, by whichever node finds it first. It only reads
        //    mt_events when an open skip has gaps left to check (#6309).
        // 2. Close the skips that are past the window, after the last look in (1). A skip without gaps is either
        //    from before 10.0 or had nothing missing, so there is nothing to look at.
        // 3. The late events that one of this store's async single-stream projections has not taken in yet. Each
        //    store tracks its own projections, so two applications sharing the schema do not settle each other's.
        //    A node that does not own the database runs only this, for the shards it runs (#6309).
        var owned = asOwner
            ? $@"
{RecordLateEventsSql(_graph)};

{CloseSkipsSql(_graph)};
"
            : "";

        var sql = $@"{owned}
select seq_id, tenant_id, stream_id, event_type, repaired_projections
from {ledger}
where cardinality(:repairs) > 0 and not (coalesce(repaired_projections, '{{}}') @> :repairs)
order by seq_id
limit {PendingRepairBatchSize};";

        var late = new List<LateEvent>();
        var pending = new List<PendingRepair>();
        var repairable = repairableProjectionNames();

        await using (var conn = _database.CreateConnection())
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            // #6408: the probe runs with JIT off, in a transaction of its own so the setting ends with it
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand($"{ProbeSettingsSql};\n{sql}");
            cmd.Transaction = tx;
            cmd.Parameters.Add(new NpgsqlParameter("repairs", NpgsqlDbType.Array | NpgsqlDbType.Varchar)
            {
                Value = repairable
            });

            if (asOwner)
            {
                cmd.Parameters.Add(new NpgsqlParameter("window", NpgsqlDbType.Interval)
                {
                    Value = _graph.Options.Projections.LateEventDetectionWindow
                });
            }

            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);

            if (asOwner)
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    late.Add(new LateEvent(
                        await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false),
                        await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false),
                        await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false),
                        await reader.GetFieldValueAsync<string>(3, token).ConfigureAwait(false),
                        await reader.GetFieldValueAsync<long>(4, token).ConfigureAwait(false),
                        await reader.GetFieldValueAsync<long>(5, token).ConfigureAwait(false),
                        await reader.IsDBNullAsync(6, token).ConfigureAwait(false)
                            ? null
                            : await reader.GetFieldValueAsync<string>(6, token).ConfigureAwait(false)));
                }

                // The update has no result set
                await reader.NextResultAsync(token).ConfigureAwait(false);
            }

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                pending.Add(new PendingRepair(
                    await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<string>(3, token).ConfigureAwait(false),
                    await reader.IsDBNullAsync(4, token).ConfigureAwait(false)
                        ? []
                        : await reader.GetFieldValueAsync<string[]>(4, token).ConfigureAwait(false)));
            }

            await reader.CloseAsync().ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }

        // What this store still owes each event
        foreach (var repair in pending)
        {
            repair.Owed = repairable.Except(repair.Repaired).ToArray();
        }

        foreach (var @event in late)
        {
            report(@event);
        }

        if (pending.Count > 0)
        {
            startRepairs(pending, token);
        }
    }

    /// <summary>
    ///     #6408: what the probe sets for its own transaction before it runs. The planner cannot know the gaps'
    ///     bounds, so it estimates the recording statement far past <c>jit_above_cost</c> even when it reads
    ///     nothing, and PostgreSQL spent ~150 ms compiling it on every probe for well under a millisecond of work.
    /// </summary>
    internal const string ProbeSettingsSql = "set local jit = off";

    /// <summary>
    ///     Closes the open skips that are past the window or have no gaps to check. Parameter: <c>window</c>.
    /// </summary>
    internal static string CloseSkipsSql(EventGraph graph)
    {
        return $@"update {graph.DatabaseSchemaName}.{EventProgressionSkippingTable.Name} set closed_at = transaction_timestamp()
where closed_at is null
  and (gaps is null or cardinality(gaps) < 2 or timestamp < transaction_timestamp() - :window)";
    }

    /// <summary>
    ///     #6309: true when an open skip has gaps left to check. Recording reads <c>mt_events</c> only then.
    /// </summary>
    internal static string OpenGapsExistSql(EventGraph graph)
    {
        return $@"select 1 from {graph.DatabaseSchemaName}.{EventProgressionSkippingTable.Name}
where closed_at is null and cardinality(gaps) >= 2
limit 1";
    }

    /// <summary>
    ///     The statement that records every event committed inside a recorded gap of an open skip in
    ///     <c>mt_high_water_late_events</c>, and returns the ones this call recorded.
    /// </summary>
    internal static string RecordLateEventsSql(EventGraph graph)
    {
        var schema = graph.DatabaseSchemaName;
        var skips = $"{schema}.{EventProgressionSkippingTable.Name}";
        var ledger = $"{schema}.{LateEventsTable.Name}";

        // Under per-tenant partitioned events every tenant draws its own sequence and only per-tenant marks move
        // projections (#4913), so a store-global skip says nothing about any one tenant's events
        var tenantMatch = graph.UseTenantPartitionedEvents
            ? "e.tenant_id = s.tenant_id"
            : $"(s.tenant_id = '{EventProgressionSkippingTable.GlobalTenant}' or e.tenant_id = s.tenant_id)";

        // #6259: the gaps are expanded into (first, last) pairs before mt_events is touched, and each pair is looked
        // up by seq_id. Joining the skips to mt_events directly let the planner seq-scan all of mt_events against
        // every open skip, including the gap-less ones from before 10.0 that have nothing to look at: on a large
        // store with many tenants and no statistics yet on the columns 10.0 added, that probe never finished.
        // #6306: the `offset 0` keeps PostgreSQL from pulling the lateral subquery up into a plain join. Without it
        // the planner, estimating generate_series at 1000 rows, hash-joins the pairs against the whole seq_id index
        // of mt_events on every probe instead of one index range lookup per gap.
        // #6309: the uncorrelated `exists` is planned as a one-time filter, so when no open skip has gaps left the
        // insert reads neither the skips nor mt_events.
        return $@"with s as materialized (
  select s.tenant_id, s.starting_sequence, s.ending_sequence, s.reason,
         s.gaps[i.n] as first_missing, s.gaps[i.n + 1] as last_missing
  from {skips} s
  cross join lateral generate_series(1, cardinality(s.gaps) - 1, 2) as i(n)
  where s.closed_at is null and cardinality(s.gaps) >= 2
)
insert into {ledger} (seq_id, tenant_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence, skip_reason)
select e.seq_id, e.tenant_id, e.stream_id::varchar, e.type, s.starting_sequence, s.ending_sequence, s.reason
from s
join lateral (
  select e.seq_id, e.tenant_id, e.stream_id, e.type
  from {schema}.mt_events e
  where e.seq_id >= s.first_missing and e.seq_id <= s.last_missing
    and {tenantMatch}
  offset 0
) e on true
where exists ({OpenGapsExistSql(graph)})
on conflict do nothing
returning seq_id, tenant_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence, skip_reason";
    }

    private void report(LateEvent late)
    {
        var reason = late.Reason ?? "Unknown";
        _graph.Options.OpenTelemetry.RecordLateEvent(late.EventType, late.TenantId, reason);

        if (reason == nameof(HighWaterSkipReason.Proven))
        {
            _logger.LogError(
                "Event {Sequence} ({EventType}) of stream {StreamId} for tenant {TenantId} on database {Database} committed inside the sequence range ({Starting}, {Ending}] after the high water mark skipped it, but that range was skipped because no transaction that could fill it was alive. This is a bug in Marten's high water detection, please report it. Async projections and subscriptions that were already past the event did not see it",
                late.Sequence, late.EventType, late.StreamId, late.TenantId, _database.Identifier, late.Starting,
                late.Ending);
        }
        else
        {
            _logger.LogWarning(
                "Event {Sequence} ({EventType}) of stream {StreamId} for tenant {TenantId} on database {Database} committed inside the sequence range ({Starting}, {Ending}] after the high water mark skipped it ({Reason}). Async projections and subscriptions that were already past the event did not see it. Async single stream projections rebuild the stream; other projections and subscriptions are not repaired",
                late.Sequence, late.EventType, late.StreamId, late.TenantId, _database.Identifier, late.Starting,
                late.Ending, reason);
        }
    }

    // Every async single-stream projection of this store owes each late event a repair, until it rebuilds the
    // event's stream or finds that it does not handle the event's type
    private string[] repairableProjectionNames()
    {
        return _graph.Options.Projections.All
            .Where(x => x is IAggregateProjection
            {
                Scope: AggregationScope.SingleStream, Lifecycle: ProjectionLifecycle.Async
            })
            .Select(x => x.Name)
            .Distinct()
            .ToArray();
    }

    private void startRepairs(IReadOnlyList<PendingRepair> pending, CancellationToken token)
    {
        lock (_repairLock)
        {
            // One pass at a time. A pass waits on shard batches, so it can outlive a probe interval.
            if (!_repairs.IsCompleted) return;

            _repairs = Task.Run(() => repairAsync(pending, token), CancellationToken.None);
        }
    }

    private async Task repairAsync(IReadOnlyList<PendingRepair> pending, CancellationToken token)
    {
        var store = _graph.Store;
        if (store == null) return;

        var done = new List<(long Sequence, string TenantId, string Projection)>();

        var groups = pending
            .SelectMany(p => p.Owed.Select(name => (Projection: name, Event: p)))
            .GroupBy(x => (x.Projection, x.Event.TenantId, x.Event.StreamId));

        foreach (var group in groups)
        {
            if (token.IsCancellationRequested) break;

            var (name, tenantId, streamId) = group.Key;
            var events = group.Select(x => x.Event).ToList();

            if (!_graph.Options.Projections.TryFindProjection(name, out var source)
                || source is not IAggregateProjection
                {
                    Scope: AggregationScope.SingleStream, Lifecycle: ProjectionLifecycle.Async
                } aggregate)
            {
                continue;
            }

            var relevant = events.Where(x => handles(aggregate, x.EventType)).ToList();
            done.AddRange(events.Except(relevant).Select(x => (x.Sequence, x.TenantId, name)));
            if (relevant.Count == 0) continue;

            // Only the node running the shard can rebuild inside it. Leave it for that node's probe otherwise.
            var daemon = daemonRunning(store, source, tenantId);
            if (daemon == null)
            {
                _logger.LogDebug(
                    "No daemon in this process runs projection {Projection} on database {Database}, so the late event(s) {Sequences} of stream {StreamId} are left for the node that does",
                    name, _database.Identifier, relevant.Select(x => x.Sequence).ToArray(), streamId);
                continue;
            }

            _logger.LogDebug("Rebuilding stream {StreamId} for tenant {TenantId} in projection {Projection} for the late event(s) {Sequences}",
                streamId, tenantId, name, relevant.Select(x => x.Sequence).ToArray());

            try
            {
                var identity = DocumentStore.DocumentIdentityFor(aggregate.IdentityType, streamIdFor(streamId));
                var result = await daemon.RebuildIdentityAsync(name, tenantId, identity, token).ConfigureAwait(false);

                // The re-fold covers the stream up to the batch it was bound to. An event above that is not in
                // the document yet, and the shard may not reach it either, so it stays owed.
                var repaired = relevant.Where(x => x.Sequence <= result.BoundCeiling).ToList();
                done.AddRange(repaired.Select(x => (x.Sequence, x.TenantId, name)));

                if (repaired.Count > 0)
                {
                    _logger.LogInformation(
                        "Rebuilt stream {StreamId} for tenant {TenantId} in projection {Projection} to take in the late event(s) {Sequences}",
                        streamId, tenantId, name, repaired.Select(x => x.Sequence).ToArray());
                }
            }
            catch (IdentityRebuildRefusedException e) when (e.Reason is IdentityRebuildRefusal.NotASingleStreamProjection
                                                                or IdentityRebuildRefusal.NotSupportedByStore)
            {
                _logger.LogWarning(e,
                    "Projection {Projection} cannot rebuild stream {StreamId} for tenant {TenantId} to take in the late event(s) {Sequences}. Rebuild the projection to include them",
                    name, streamId, tenantId, relevant.Select(x => x.Sequence).ToArray());
                done.AddRange(relevant.Select(x => (x.Sequence, x.TenantId, name)));
            }
            catch (IdentityRebuildRefusedException e)
            {
                // Stopped, paused, being rebuilt or never committed: try again on a later probe
                _logger.LogDebug(e, "Rebuilding stream {StreamId} of projection {Projection} for a late event was refused",
                    streamId, name);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger.LogError(e,
                    "Unable to rebuild stream {StreamId} for tenant {TenantId} in projection {Projection} to take in the late event(s) {Sequences}. Will try again",
                    streamId, tenantId, name, relevant.Select(x => x.Sequence).ToArray());
            }
        }

        if (done.Count == 0) return;

        try
        {
            await markRepairedAsync(done, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // The rebuilds are idempotent, so losing this only repeats them on the next probe
            _logger.LogError(e, "Unable to record the late event repairs on database {Database}", _database.Identifier);
        }
    }

    private async Task markRepairedAsync(IReadOnlyList<(long Sequence, string TenantId, string Projection)> done,
        CancellationToken token)
    {
        await using var conn = _database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        await using var batch = conn.CreateBatch();
        foreach (var (sequence, tenantId, projection) in done)
        {
            var command = new NpgsqlBatchCommand(
                $"update {_graph.DatabaseSchemaName}.{LateEventsTable.Name} set repaired_projections = array_append(coalesce(repaired_projections, '{{}}'), $1) where seq_id = $2 and tenant_id = $3 and not ($1 = any(coalesce(repaired_projections, '{{}}')))");
            command.Parameters.Add(new NpgsqlParameter { Value = projection, NpgsqlDbType = NpgsqlDbType.Varchar });
            command.Parameters.Add(new NpgsqlParameter { Value = sequence, NpgsqlDbType = NpgsqlDbType.Bigint });
            command.Parameters.Add(new NpgsqlParameter { Value = tenantId, NpgsqlDbType = NpgsqlDbType.Varchar });
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private ProjectionDaemon? daemonRunning(DocumentStore store, IProjectionSource<IDocumentOperations, IQuerySession> source,
        string tenantId)
    {
        var shards = source.Shards().Select(x => x.Name).ToList();
        if (_graph.UseTenantPartitionedEvents)
        {
            shards.AddRange(shards.Select(x => x.ForTenant(tenantId)).ToArray());
        }

        return store.DaemonsInThisProcess().FirstOrDefault(daemon =>
            string.Equals(daemon.Database.Identifier, _database.Identifier, StringComparison.OrdinalIgnoreCase)
            && shards.Any(x => daemon.StatusFor(x.Identity) == AgentStatus.Running));
    }

    // An event type this store cannot resolve is treated as handled: rebuilding a stream is never wrong, only wasted
    private bool handles(IAggregateProjection aggregate, string eventTypeName)
    {
        var mapping = _graph.EventMappingFor(eventTypeName);
        if (mapping == null || aggregate.AllEventTypes.Length == 0) return true;

        return aggregate.AllEventTypes.Any(x => x.IsAssignableFrom(mapping.DocumentType));
    }

    private object streamIdFor(string streamId)
    {
        return _graph.StreamIdentity == StreamIdentity.AsGuid ? Guid.Parse(streamId) : streamId;
    }

    private sealed record LateEvent(long Sequence, string TenantId, string StreamId, string EventType, long Starting,
        long Ending, string? Reason);

    private sealed record PendingRepair(long Sequence, string TenantId, string StreamId, string EventType,
        string[] Repaired)
    {
        public string[] Owed { get; set; } = [];
    }
}

/// <summary>
///     #6309: what one node did in a due late event probe.
/// </summary>
internal enum LateEventProbeRole
{
    /// <summary>Not the owner, and runs none of the projections a late event could be repaired in.</summary>
    None,

    /// <summary>Read the repairs this node owes, because another node owns the database.</summary>
    RepairsOnly,

    /// <summary>Recorded late events, closed finished skips, and read the repairs this node owes.</summary>
    Owner
}
