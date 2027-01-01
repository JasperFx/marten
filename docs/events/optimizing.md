# Optimizing for Performance and Scalability <Badge type="tip" text="7.25" />

::: tip
For how the async daemon handles gaps in the event sequence, see
[Sequence Gaps and the High Water Mark](/events/async-daemon/high-water-mark#sequence-gaps-and-the-high-water-mark).
:::

Marten has several options to potentially increase the performance and scalability of a system that uses
the event sourcing functionality:

::: tip
For hot streams where JSON serialization overhead dominates, see
[Binary Event Serialization](/events/binary-serialization) — opt individual
event types into MemoryPack (or any `IEventBinarySerializer`) on a
per-type basis, with no migration of existing JSON-serialized events.
:::

<!-- snippet: sample_turn_on_optimizations_for_event_sourcing -->
<a id='snippet-sample_turn_on_optimizations_for_event_sourcing'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // Turn on the PostgreSQL table partitioning for
    // hot/cold storage on archived events
    opts.Events.UseArchivedStreamPartitioning = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/Optimizations.cs#L32-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_turn_on_optimizations_for_event_sourcing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The archived stream option is off by default. It is further described, along with what it costs, in the section on
[Hot/Cold Storage Partitioning](/events/archive-partitioning#hot-cold-storage-partitioning). Turn it on when your system
archives whole streams.

::: tip
For large multi-tenanted event stores, you can also physically isolate each tenant's events and give the async daemon a
per-tenant view of progress with [Per-Tenant Event Partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning).
This partitions `mt_events` / `mt_streams` by `tenant_id`, gives each tenant its own event sequence, and enables
per-tenant projection rebuilds — removing the single shared event store as a scalability bottleneck across tenants.
:::

Two more optimizations are on by default since Marten 9.0, so you don't need to set them: the `QuickWithServerTimestamps`
append mode and `UseIdentityMapForAggregates`.

See the ["Rich" vs "Quick" Appends](/events/appending.html#rich-vs-quick-appends) section for more information about the
applicability and drawbacks of the "Quick" event appending.

See [Optimizing FetchForWriting with Inline Aggregates](/scenarios/command_handler_workflow.html#optimizing-fetchforwriting-with-inline-aggregates) for more information
about the `UseIdentityMapForAggregates` option.

`UseOptimizedProjectionRebuilds` is obsolete and does nothing. To rebuild a projection one stream at a time, see
[Rebuilding by Identity](/events/projections/rebuilding-by-identity), and
[Optimized Projection Rebuilds](/events/projections/rebuilding.html#optimized-projection-rebuilds) for the other options.

For a tour of these options and when to reach for each one, see [Every Lever Marten Gives You for Scaling a Big Event Sourcing System](https://jasperfx.net/news/scaling-event-sourcing-with-marten). [Tenants Taking Turns](https://jasperfx.net/news/tenants-taking-turns) is a worked example from a system with thousands of tenants.

## Fewer Network Trips per Save <Badge type="tip" text="10.8" /> {#fewer-network-trips-per-save}

A command handler that loads an aggregate, decides, and appends one to three events spends most of its time waiting
on the network and on PostgreSQL's commit, so each round trip counts. Marten sends the `COMMIT` in the same batch as the
writes when PostgreSQL alone decides whether the save succeeds. PostgreSQL skips the rest of a batch after an error, so
the `COMMIT` only runs when every write before it succeeded. This is on by default.

This covers the usual command handler:

* events appended in the default `Quick` append modes, with or without `FetchForWriting()`
* [DCB](/events/dcb) boundary saves
* aggregates written by `Inline` projections, plus `Store()` and `Delete()` of documents without optimistic concurrency

Marten keeps the separate `COMMIT`, and its extra round trip, when its own code still has to accept the save after
reading PostgreSQL's answers, or when something has to run between the writes and the commit:

* `EventAppendMode.Rich` appends to an existing stream
* `Insert()` and `Update()` of documents, and documents saved with an expected version or revision
* a transaction participant, such as an Entity Framework Core projection
* a session on a transaction you own
* a save with more operations than `UpdateBatchSize`
* the async daemon's batches

The `commit` is an ordinary statement of the batch, so an `IMartenSessionLogger` sees it after the writes of such a save.
To send every `COMMIT` in a round trip of its own, as Marten did before 10.8:

```cs
opts.Advanced.CommitInWriteBatch = false;
```

### Letting PostgreSQL make the concurrency checks <Badge type="tip" text="10.8" />

With one more setting, the checks Marten makes in .NET after reading a save's answers are made by PostgreSQL instead,
so the first four kinds of save in the list above commit in their batch too:

```cs
opts.Advanced.DecideConcurrencyChecksOnServer = true;
```

A statement that would have been refused in .NET, because it changed no row, now raises an error inside PostgreSQL.
That error stops the batch before its `COMMIT`, the whole save rolls back, and Marten throws the same exception it
always threw: `DocumentAlreadyExistsException` for an `Insert()` of an id that is taken, `NonExistentDocumentException`
for an `Update()` of a missing document, `ConcurrencyException` for a lost optimistic or revision check, and
`EventStreamUnexpectedMaxEventIdException` for a Rich append whose stream moved. There is one difference: PostgreSQL
stops at the first refusal, so a save that loses several checks at once throws the first one alone, where Marten used to
throw an `AggregateException` with all of them. A save of more than one page sends its
`COMMIT` with the last page. Nothing in the database schema changes.

It is off by default because the refusals now come back as PostgreSQL errors that Marten translates. If you look at
the raw `PostgresException` in a logger or an `IExceptionTransform` of your own, you will see an
`invalid input syntax for type integer` error that names the refused statement. Transaction participants, sessions on a
transaction you own and the async daemon's batches keep the separate `COMMIT` either way. Rich appends still read the
stream's version and reserve sequence numbers before the save, which is one round trip of their own.

The next largest saving for this kind of handler is usually
[`Max Auto Prepare`](/configuration/storeoptions#command-handlers-that-append-events) in the connection string.

## Caching for Asynchronous Projections

You may be able to wring out more throughput for aggregated projections (`SingleStreamProjection`, `MultiStreamProjection`)
by opting into 2nd level caching of the aggregated projected documents during asynchronous projection building. You can
do that by setting a greater than zero value for `CacheLimitPerTenant` directly inside of the aforementioned projection types
like so:

<!-- snippet: sample_showing_fanout_rules -->
<a id='snippet-sample_showing_fanout_rules'></a>
```cs
public partial class DayProjection: MultiStreamProjection<Day, int>
{
    public DayProjection()
    {
        // Tell the projection how to group the events
        // by Day document
        Identity<IDayEvent>(x => x.Day);

        // This just lets the projection work independently
        // on each Movement child of the Travel event
        // as if it were its own event
        FanOut<Travel, Movement>(x => x.Movements);

        // You can also access Event data
        FanOut<Travel, Stop>(x => x.Data.Stops);

        Name = "Day";

        // Opt into 2nd level caching of up to 1000
        // most recently encountered aggregates as a
        // performance optimization
        Options.CacheLimitPerTenant = 1000;

        // With large event stores of relatively small
        // event objects, moving this number up from the
        // default can greatly improve throughput and especially
        // improve projection rebuild times
        Options.BatchSize = 5000;
    }

    public void Apply(Day day, TripStarted e)
    {
        day.Started++;
    }

    public void Apply(Day day, TripEnded e)
    {
        day.Ended++;
    }

    public void Apply(Day day, Movement e)
    {
        switch (e.Direction)
        {
            case Direction.East:
                day.East += e.Distance;
                break;
            case Direction.North:
                day.North += e.Distance;
                break;
            case Direction.South:
                day.South += e.Distance;
                break;
            case Direction.West:
                day.West += e.Distance;
                break;

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    public void Apply(Day day, Stop e)
    {
        day.Stops++;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Aggregations/multi_stream_projections.cs#L254-L324' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_showing_fanout_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Marten is using a most recently used cache for the projected documents that are being built by an aggregation projection
so that updates from new events can be directly applied to the in memory documents instead of having to constantly
load those documents over and over again from the database as new events trickle in. This is of course much more effective
when your projection is constantly updating a relatively small number of different aggregates.

## Caching Aggregate Snapshots for FetchForWriting <Badge type="tip" text="9.26" /> {#caching-aggregate-snapshots-for-fetchforwriting}

The cache above is the *daemon's*. This one is the command side's: an opt-in, node-local cache of aggregate
snapshots that lets `FetchForWriting` skip loading the stored snapshot and read only the events after it.
Think of it as an identity map for aggregates with a lifetime longer than a session.

It is off for every aggregate type, and is enabled per type:

<!-- snippet: sample_optimizing_cache_aggregates_for_writing -->
<a id='snippet-sample_optimizing_cache_aggregates_for_writing'></a>
```cs
opts.Projections.Snapshot<Order>(SnapshotLifecycle.Async);

// Keep up to 1000 recently fetched Order snapshots
opts.Events.CacheAggregatesForWriting<Order>(sizeLimit: 1000);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/optimizing_documentation_samples.cs#L54-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_optimizing_cache_aggregates_for_writing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Per type rather than store-wide because the win is proportional to how often *one* stream is fetched for
writing. It is real on a hot aggregate under high message volume, and only overhead on an aggregate
written once.

### What it does and does not skip

The cached snapshot is only ever a **baseline**. On every call Marten still reads the stream version and
every event after the cached version from the database, folds those onto the baseline, and leaves the
optimistic concurrency assertion on append completely untouched. So a stale entry costs a larger delta
query — never a wrong aggregate, and never a suppressed `EventStreamUnexpectedMaxEventIdException`.

That is what makes a node-local, deliberately incoherent cache the right shape here, and why there is no
coherence protocol between nodes and no `IDistributedCache` option: a distributed cache would reintroduce
exactly the round trip this exists to remove.

::: warning
A "trusted" variant that also skipped the version read was built, measured and **retired**: it was worth
0.19 ms of a 13.2 ms round, about 1.4%, in exchange for the concurrency guarantee. Do not reintroduce it.
:::

### The two lifecycles differ

| | Async | Inline |
| --- | --- | --- |
| Cached entry is | a baseline; newer events are folded onto it | usable only on an **exact** version match |
| Written to the cache | as soon as the fetch completes | only **after a successful commit** |

The asymmetry is not an implementation accident. An Inline snapshot is written in the same transaction as
the events, so it is always exactly at the stream head and there is no delta query to reconcile a stale
entry with. And under Inline the projection applies the caller's appended events to the very instance
`FetchForWriting` handed out, during `SaveChangesAsync` — so an entry written at fetch time would describe
state that is durable only if that commit happens to succeed. Deferring the write to after the commit
removes the hazard rather than mitigating it: a rolled-back commit simply leaves no entry, and the next
fetch reloads from the database.

Under Inline the entry written after the commit is the instance the projection stored, at the version the
commit landed on. When the appended events change nothing the projection keeps, because the aggregate has no
`Apply` for any of them, the projection stores nothing, and the instance `FetchForWriting` handed out is kept
at the committed version instead. Only a projection that deletes the aggregate drops the entry. Before
[#6515](https://github.com/JasperFx/marten/issues/6515) the entry was dropped in that case too, so the next
fetch missed the cache. Polecat and Fisher already kept it.

### Live aggregates <Badge type="tip" text="10.0" />

An aggregate with no stored snapshot, built Live on every fetch, can be enrolled the same way:

<!-- snippet: sample_optimizing_cache_live_aggregates_for_writing -->
<a id='snippet-sample_optimizing_cache_live_aggregates_for_writing'></a>
```cs
// No Snapshot<Order>() registration: Order is built Live
opts.Events.CacheAggregatesForWriting<Order>();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/optimizing_documentation_samples.cs#L66-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_optimizing_cache_live_aggregates_for_writing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A hit reads the stream version and only the events after the cached version, and folds them onto the cached
aggregate, instead of reading and folding the whole stream. That is the case of a chain of commands over one
stream, each in its own session: every hop after the first reads only what the hop before it appended. The
aggregate goes into the cache after a successful commit, at the version it was fetched at, so the next fetch
reads that session's own events as part of its delta. An archived stream is never served from the cache.

Before Marten 10, enrolling a Live aggregate was accepted and did nothing.

### Which fetches use it <Badge type="tip" text="10.0" />

Every fetch for writing of an enrolled type uses the cache: `FetchForWriting(id)`, `FetchForExclusiveWriting(id)`,
`FetchForWriting(id, expectedVersion)`, the same calls through a batch query, and `FetchManyForWriting`. So do
the same fetches by natural key.
Wolverine's aggregate handler workflow calls the expected-version overload when the command carries a version.
The expected version is checked against the stream's version in the database, not the cached aggregate's.

Before Marten 10 only `FetchForWriting(id)` and `FetchForExclusiveWriting(id)` used it.

### What the cache actually removes under Inline

Unlike Async there is no delta query to shrink here, so the entire value of the cache under Inline is the
removed snapshot load. Counted as reads of the aggregate's own document table across one complete
fetch → append → `SaveChangesAsync` round:

| `UseIdentityMapForAggregates` | Without the cache | With a cache hit |
| --- | --- | --- |
| `true` (the default) | 1 | **0** |
| `false` | 2 | 1 |

Two loads are in play: one on the fetch side, and one during the commit when the inline projection needs
the snapshot to apply the appended events to. A cache hit always removes the fetch-side load. Whether the
commit-side load is also avoided depends on the flag: with `UseIdentityMapForAggregates` on, the fetched
instance goes into the session's item map and the projection reuses that very instance; with it off, the
commit takes a session-state-free load path — deliberately, so the async daemon's parallel workers never
touch session state — which has no item map to consult and always reads.

That commit-side read runs on a connection of its own, except when the session is inside a transaction that
outlives each `SaveChangesAsync()`: `SessionOptions.ForTransaction()` or an ambient `TransactionScope`. There it
reads on the session's own connection, still without touching session state, so a second `SaveChangesAsync()`
in the same transaction sees the snapshot the first one wrote ([#6411](https://github.com/JasperFx/marten/issues/6411)).

So the cache is worth having either way, and it is worth roughly twice as much with the flag left at its
`true` default. `RestoreV8Defaults()` sets it to `false`.

::: tip
The `marten.fetch_for_writing.events_replayed` histogram is **not** a proxy for any of this. It is always
zero on the Inline plan by construction — an Inline snapshot is at the stream head, so nothing is ever
replayed — and it does not measure the load.
:::

### Supplying your own cache

The default is a bounded, least-recently-used, in-process cache. Substitute any implementation of the
three-member `JasperFx.Events.Fetching.IAggregateWriteCache`:

<!-- snippet: sample_optimizing_custom_aggregate_write_cache -->
<a id='snippet-sample_optimizing_custom_aggregate_write_cache'></a>
```cs
opts.Events.AggregateWriteCaching.Cache = new MyAggregateWriteCache();
opts.Events.CacheAggregatesForWriting<Order>();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/optimizing_documentation_samples.cs#L76-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_optimizing_custom_aggregate_write_cache' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

One requirement an implementation owes callers, because it is a correctness property rather than a
performance detail: `TryTake` must **remove** the entry in the same atomic step it hands it out.
Aggregates are commonly mutable and Marten folds delta events onto the instance it is given, so exactly
one caller may ever win an entry. Concurrent callers miss and take the normal uncached path, which is
always correct. Beyond that an implementation may evict whenever it likes — dropping an entry is always
sound.

`IAggregateWriteCache` and its supporting types live in `JasperFx.Events`, shared across the Critter
Stack, so one cache implementation serves Marten, Polecat and Fisher alike.

## Event Type Index for Projection Rebuilds <Badge type="tip" text="8.29" />

If you have projections that filter on a small subset of event types and your event store has
large volumes of other event types, projection rebuilds can become very slow. The daemon's query
scans through ranges of events sequentially, and when matching events are sparse, most of the
scan is wasted.

Enable the event type index to add a composite index on `(type, seq_id)`:

```cs
opts.Events.EnableEventTypeIndex = true;
```

This creates:
```sql
CREATE INDEX idx_mt_events_event_type_seq_id ON mt_events (type, seq_id);
```

The index allows PostgreSQL to jump directly to matching event types within a sequence range,
turning projection rebuilds from O(N) full scans into O(log N) index lookups.

::: warning
This index adds storage overhead and slightly increases write latency on every event append.
Only enable it if you experience slow projection rebuilds with type-filtered projections.
:::

Even without the index, the async daemon automatically adapts when event loading times out.
It will fall back to progressively simpler query strategies:

1. **Normal**: Standard range query with type filter
2. **Skip-ahead**: Find the first `seq_id` matching the type filter, then fetch from there
3. **Window-step**: Advance through the sequence in fixed 10,000-event windows

This adaptive behavior is automatic and requires no configuration.

### When to Enable the Event Type Index

Consider enabling `EnableEventTypeIndex` if you observe any of these symptoms:

* **Projection rebuilds time out** — especially for projections that use `IncludeType<T>()` or
  only handle a small subset of your total event types
* **New async projections take a long time to catch up** — when deployed against an existing
  event store with millions of events and the projection only cares about a few event types
* **Blue/green deployments are slow** — the new projection version needs to rebuild from scratch
  and the event type distribution is uneven

You generally do **not** need this index if:

* Your event store is small (under a few million events)
* Your projections consume most or all event types
* You only use inline projections (no async daemon)

### Diagnosing Slow Projection Rebuilds

When the adaptive event loader falls back to a slower strategy, it logs a warning:

```text
Event loading timed out with Normal strategy for range [X, Y].
Falling back to SkipAhead. Consider enabling opts.Events.EnableEventTypeIndex
for better performance.
```

If you see these messages in your logs, enable the event type index and the warnings
will stop suggesting it. Timeouts become much rarer.

### Tuning Batch Size

The default batch size for the async daemon is 500 events per fetch. If you are
experiencing timeouts during projection rebuilds **and** cannot add the event type index,
you can reduce the batch size as a workaround:

<!-- snippet: sample_optimizing_smaller_batch_size -->
<a id='snippet-sample_optimizing_smaller_batch_size'></a>
```cs
opts.Projections.Snapshot<MyAggregate>(SnapshotLifecycle.Async, asyncOptions =>
{
    asyncOptions.BatchSize = 100;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/optimizing_documentation_samples.cs#L86-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_optimizing_smaller_batch_size' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A smaller batch size means smaller sequence ranges per query, reducing the chance of
scanning through large stretches of non-matching events. The trade-off is more round
trips to the database.

## Keeping the Database Smaller

One great way to maintain performance over time as a system database grows is to simply keep a lid on how big the **active**
data set is in your Marten database. To that end, you have a pair of complementary tools:

* [Event Archiving](/events/archiving)
* [Stream Compacting](/events/compacting)

[Shrinking mt_events](/events/shrinking) compares the two and says when to use which.

## Bounding Memory in the Async Daemon <Badge type="tip" text="9.58" />

With [per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning), the async daemon runs one
agent per (projection × tenant), and the events and batches those agents hold in memory add up on a node. The
opt-in `TenantLoadBudget` setting puts one shared limit on the events a node's tenant agents may have loaded but
not yet committed, and makes the tenants take turns when that limit is reached:

```cs
opts.Projections.TenantLoadBudget = 2000;
```

See [Bounding Daemon Memory with Per-Tenant Agents](/events/async-daemon/tuning#bounding-daemon-memory-with-per-tenant-agents)
for how it behaves and how to choose a value.

## Distributed Async Projections with Wolverine

By default, async projection and subscription processing is coordinated across your application cluster using
Marten's built-in "Hot/Cold" leader election. That is failover only: the first node to start usually runs all of the
projection work, and another node takes over only when it dies. If you run more than one node, we recommend
Wolverine's agent distribution, which spreads projection work across all nodes in your application cluster:

```cs
builder.Services.AddMarten(opts =>
{
    // your configuration...
})
.IntegrateWithWolverine(opts =>
{
    opts.UseWolverineManagedEventSubscriptionDistribution = true;
});
```

This eliminates single-node bottlenecks in multi-instance deployments by distributing projection shards
across available nodes rather than centralizing all processing on the elected leader. See the
[Wolverine distribution documentation](https://wolverinefx.net/guide/durability/marten/distribution.html)
for more details. [CritterWatch](https://critterwatch.jasperfx.net) adds monitoring and management of the
projections and subscriptions across the fleet, but the distribution works without it.

For more on this topic, see [Wolverine-managed distribution](https://jeremydmiller.com/2025/06/02/making-event-sourcing-with-marten-go-faster/).
