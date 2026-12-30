---
description: "How the async daemon tracks the high water mark, handles gaps in the event sequence, and finds events that commit late."
---

# Sequence Gaps and Late Events

## Sequence Gaps and the High Water Mark <Badge type="tip" text="9.23" /> {#sequence-gaps-and-the-high-water-mark}

The high water mark is the point below which the daemon knows every event is committed and safely
ordered. It advances contiguously, so it stops under any hole in the event sequence.

Most holes fill in within milliseconds — they are simply appends that have drawn a sequence number and
not yet committed. Some never fill: a rolled-back `SaveChangesAsync`, or an optimistic-concurrency
loser, burns its sequence numbers permanently, because PostgreSQL sequences are non-transactional.
The daemon cannot tell those two apart by looking at the hole, so it asks a different question: is any
transaction still running that could have reserved it? While the answer is yes, the mark holds. Once
no such transaction remains, the gap is proven dead and the daemon skips the entire dead span in one
step, recording it in `mt_high_water_skips`.

This is why the daemon holds rather than guessing, and why it never skips past events that later
commit. It also means an open transaction that will never commit is the thing that can stall it. That
covers sessions parked `idle in transaction` — the daemon rules out any session that has provably
executed nothing since before the gap's sequence numbers were handed out, and its own leadership lock
connections regardless. The evidence supporting that reasoning is durable, so it survives daemon
restarts, deploys and shard rebalancing.

If something else holds an advisory lock on a connection that only holds the lock and never appends
events, like Wolverine's transaction-scoped durability pass lock, you can tell the daemon to rule those
sessions out too <Badge type="tip" text="10.0" />:

```cs
// The full 64-bit key, exactly as passed to pg_advisory_xact_lock(). A session holding
// it is still counted if it has written anything at all.
opts.Projections.IgnoreAdvisoryLockHoldersForGapDetection(lockKey);
```

If you want a bounded escape hatch anyway — against, say, a leaked application session that holds an
open transaction forever — set a cap:

```cs
// Skip a stale gap once it has been stuck this long even if a transaction that
// could still fill it appears to be alive. Null (the default) never knowingly
// skips past a live appender.
opts.Projections.SkipStaleGapsDespiteLiveTransactionsAfter = 5.Minutes();
```

Use it deliberately: past the cap the daemon skips on a *suspicion* of deadness, so async projections
and subscriptions that are already past an append that commits inside the skipped range will not see it
(see [Events that commit late](#events-that-commit-late) for what Marten does about that). PostgreSQL's own
`idle_in_transaction_session_timeout` is usually the better backstop, since it removes the cause
rather than working around it. Note that it will also kill Wolverine's transaction-scoped listener
locks if you use them.

To recover a mark that is stuck for any other reason, `AdvanceHighWaterMarkToLatestAsync()` moves it
to the highest committed sequence:

```cs
await store.Advanced.AdvanceHighWaterMarkToLatestAsync(CancellationToken.None);
```

::: warning
`AdvanceHighWaterMarkToLatestAsync()` is a manual override. Async projections and subscriptions will
not see anything still in flight below the new mark when it commits, so reach for it when you have
established that a gap is genuinely dead and not as routine maintenance.
:::

With `UseTenantPartitionedEvents`, each tenant has its own mark. The overload taking a tenant id advances that
tenant's mark, and the overload without one advances every tenant's mark.

The first mark of a tenant is its highest committed event, so old gaps in its sequence don't delay its projections,
however many there are. Only a transaction that has already appended for that tenant, and is still open at that moment,
holds the first mark below a gap until it ends. The gaps the first mark passes are recorded as one skip
<Badge type="tip" text="10.8" />, without the list of missing sequence numbers when there are more than 10,000 gaps.

Tools that work against any Critter Stack store, such as CritterWatch, use the store-agnostic form on
`IEventStore` instead (added in JasperFx 2.92.0). It also has a read-only preview, so you can see what an
advance would skip before you do it:

<!-- snippet: sample_async_daemon_preview_high_water_advance -->
<a id='snippet-sample_async_daemon_preview_high_water_advance'></a>
```cs
IEventStore eventStore = store;
var database = (await eventStore.AllDatabases()).Single();

// Read-only: the stored mark, the committed ceiling, and how many sequence numbers would be skipped
var previews = await eventStore.PreviewHighWaterAdvanceAsync(database, tenantId: null, ct);

// Refuses (RefusedStaleExpectation) if the mark moved after the preview
var results = await eventStore.AdvanceHighWaterMarkToLatestAsync(
    database, tenantId: null, expectedCurrentMark: previews[0].CurrentMark, ct);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L60-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_preview_high_water_advance' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

These methods are stricter about the tenant than the `Advanced` methods:

* Without per-tenant partitioning, every tenant shares a database's single mark. Naming a tenant throws an
  error, because it would otherwise advance every tenant's events.
* With partitioning, a null tenant selects every tenant's mark. `expectedCurrentMark` then needs a named tenant.

### Events that commit late <Badge type="tip" text="10.0" /> {#events-that-commit-late}

Every skip is recorded in `mt_high_water_skips`, with the reason for it and the sequence numbers inside the
skipped range that had no committed event yet. An event that commits in one of those sequence numbers later is a
*late event*: async projections and subscriptions that were already past it never see it.

**Late event detection** is an opt-in safety net that looks for these events
<Badge type="warning" text="10.2: off by default" />. Turn it on with:

```cs
opts.Projections.EnableLateEventDetection = true;

// The defaults, shown for reference
opts.Projections.LateEventDetectionWindow = 1.Hours();
opts.Projections.LateEventProbeInterval = 10.Seconds();
```

It also needs `opts.Events.EnableAdvancedAsyncTracking`, which is on by default. Skips are recorded whether
detection is on or off.

**What it catches.** For an hour after each skip (`LateEventDetectionWindow`), the daemon checks the skip's missing
sequence numbers every 10 seconds (`LateEventProbeInterval`). For each late event it finds, the daemon:

* records it in `mt_high_water_late_events` with its sequence, tenant, stream and event type,
* logs a warning and counts it in the `marten.daemon.late_events` metric, tagged by event type, tenant
  and skip reason,
* rebuilds the event's stream in every async single-stream projection that handles that event type,
  through the shard that runs the projection, the same way as `RebuildSingleStreamAsync()`. Side effects
  do not run in that rebuild.

Other projections and subscriptions are not repaired, because they cannot safely take an event out of
order. Use the ledger to decide whether to rebuild them.

A range skipped because no transaction that could fill it was alive should never fill. If one does, the
daemon logs it as an error, because that is a bug in Marten's high water detection. Please report it.

While detection is on, [stream compaction](/events/compacting) also waits for an open skip that could still hold a
late event of the stream.

**When to turn it on.** The high water mark only skips a sequence range when a gap stays open past
`StaleSequenceThreshold`. That usually means a transaction appending events stayed open that long, or an operator
advanced the mark by hand. Turn detection on if your appends can run long (large batches, slow handlers inside the
append's transaction, `idle in transaction` sessions), if you use `SkipStaleGapsDespiteLiveTransactionsAfter`, or if
missing an event in a single-stream projection is costly enough that you want it found and repaired automatically.
If the `mt_high_water_skips` table rarely gets new rows, there's little for detection to find.

**What it costs.** Only one node probes each database: the node that runs the database's *lead shard*, the first of
the store's async projections and subscriptions by shard name. With HotCold that's the node holding that shard's lock
(or the database's lock, with a database per tenant). With Wolverine-managed distribution, it's the node the shard is
assigned to. Other nodes only read the repairs they owe from `mt_high_water_late_events`. Each database probes at its
own offset within the interval, so a node that owns many databases doesn't probe them all at once.

A probe is three small statements. When no open skip has missing sequence numbers left to check, which is the usual
case, the probe doesn't read `mt_events` at all. Otherwise it reads `mt_events` once for each missing range, through
the primary key. If the lead shard is stopped or paused, nothing records late events or closes skips until it runs
again.

The probe runs in a short transaction of its own with PostgreSQL's JIT compilation turned off (`set local jit = off`)
<Badge type="tip" text="10.7" />. The planner can't know how many events a missing range holds, so it estimated the
probe far above `jit_above_cost` even when it read nothing, and PostgreSQL spent about 150 ms compiling every probe
for under a millisecond of work ([#6408](https://github.com/JasperFx/marten/issues/6408)).

**How long the rows are kept** <Badge type="tip" text="10.2" />. The same node, the one running the lead shard,
deletes old rows from `mt_high_water_skips` and `mt_high_water_late_events` about once an hour, whether detection is on
or off:

```cs
// The default. Set it to null to keep every row
opts.Projections.HighWaterSkipRetention = 7.Days();
```

* A skip goes once it was closed longer ago than the retention. While detection is on, an open skip is never
  deleted. While it's off, nothing closes a skip, so a skip recorded longer ago than the retention goes too.
* A late event goes once it was detected longer ago than the retention, every async single-stream projection of the
  store has taken it in, and no open skip still covers it.

A retention shorter than `LateEventDetectionWindow` is treated as the window.

## Skip Tracking <Badge type="tip" text="8.6" /> {#skip-tracking}

Marten writes every time the high water detection has to "skip" over stale data to a table called
`mt_high_water_skips`. This is on by default since Marten 9.0. The table is the ledger that the
[late event recovery](#events-that-commit-late) reads, and you can use it to know which streams and projections a
skip may have affected. Rows are kept for `HighWaterSkipRetention`, 7 days by default
(see [how long the rows are kept](#events-that-commit-late)).

To turn it off, set `EnableAdvancedAsyncTracking` to false, or call `opts.RestoreV8Defaults()`:

<!-- snippet: sample_enabling_advanced_tracking -->
<a id='snippet-sample_enabling_advanced_tracking'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));

    // On by default. This turns off the mt_high_water_skips ledger
    // and the late event recovery that reads it
    opts.Events.EnableAdvancedAsyncTracking = false;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Resiliency/when_skipping_events_in_daemon.cs#L195-L207' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_advanced_tracking' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
