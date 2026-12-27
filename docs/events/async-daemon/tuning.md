---
description: "Tune the Marten async daemon: connection limits, memory with many tenants, LISTEN/NOTIFY and every daemon setting."
---

# Tuning the Daemon

## Daemon Connection Governors <Badge type="tip" text="9.13" /> {#daemon-connection-governors}

Every running projection or subscription agent opens its own database session both to load pages of events and to
commit each batch of projected documents plus its progression update. On a wide store — many projections, or
[per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning) where the daemon runs one agent
per (projection × tenant) — an unbounded daemon can drive the connection pool's high-water mark toward the total
agent count even though only a handful of loads or writes are ever active at the same instant.

Marten therefore governs the daemon's concurrent database work out of the box with two caps, both applied per
daemon instance (one daemon per store × database):

```cs
// These are the defaults — you don't need to set either one
opts.Projections.MaxConcurrentEventLoadsPerDatabase = 4;
opts.Projections.MaxConcurrentBatchWritesPerDatabase = 4;
```

* **`MaxConcurrentEventLoadsPerDatabase`** (default 4) caps how many agents may load pages of events from the
  database concurrently. All of a daemon's agents share one throttle, collapsing the steady-state connection
  footprint to *O(databases)* with no measured throughput cost.
* **`MaxConcurrentBatchWritesPerDatabase`** (default 4) caps how many projection batches may execute their SQL
  (the commit round trip) concurrently against one database.

Setting either knob to zero or a negative number disables that governor and restores the historical unbounded
behavior. The governors apply to continuous (running daemon) work only — projection rebuilds are capped separately
by `MaxConcurrentRebuildsPerDatabase`, which derives its default from the Npgsql connection pool size. See
[Capping Rebuild Concurrency](/events/projections/rebuilding#capping-rebuild-concurrency).

## Bounding Daemon Memory with Per-Tenant Agents <Badge type="tip" text="9.58" /> {#bounding-daemon-memory-with-per-tenant-agents}

With [per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning) the daemon runs one agent
per (projection × tenant). Each of those agents loads its own pages of events and builds its own batch of projected
documents, so the memory the daemon holds grows with the number of tenant agents running on a node. With a few
hundred tenant agents starting at once, typically when a projection is being rebuilt for every tenant, that can
exhaust the memory of the process.

The [connection governors](#daemon-connection-governors) above do not bound this memory:

* `MaxConcurrentBatchWritesPerDatabase` is taken only *after* a batch has been built. Every agent can load its
  events, run its projection and serialize every document, then wait for a write slot holding the finished batch.
* Both governors apply per database. On a store with many databases, the number of agents allowed to work at once
  on one node is still large.
* Lowering `BatchSize` does not help when one event fans out to many documents, because a page is bounded by its
  event count and not by the work inside it.

Marten has two opt-in settings for this. Both are off by default, and both apply only to agents that run for one
tenant. A store without per-tenant partitioning already builds one batch at a time per projection and is unaffected.

### The tenant load budget

`TenantLoadBudget` is the recommended setting. It gives all of a store's tenant agents on a node one shared budget
of events that may be loaded but not yet committed, across every projection and every database of the store:

<!-- snippet: sample_async_daemon_tenant_load_budget -->
<a id='snippet-sample_async_daemon_tenant_load_budget'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));

    opts.Events.TenancyStyle = TenancyStyle.Conjoined;
    opts.Events.UseTenantPartitionedEvents = true;

    // The most events this store's tenant agents may hold on this node,
    // loaded but not yet committed. Zero or negative (the default) is unbounded
    opts.Projections.TenantLoadBudget = 2000;

    // Hand out no new pages once the process reaches this fraction of
    // the GC's high memory load threshold. 0.9 is the default
    opts.Projections.TenantLoadMemoryThreshold = 0.9;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L77-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_tenant_load_budget' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With a budget set:

* **An agent reserves a page before it loads.** It reserves `BatchSize` events, trims the reservation to the number
  of events the page really held, and gives it back when the page commits.
* **Loads go straight through while there is room.** If the budget has room and no agent is waiting, nothing is
  delayed. A store that is caught up does not notice the budget.
* **Tenants take turns when there is not.** Agents wait in a first in, first out line. Each is let in for one page,
  then goes to the back of the line, so every tenant keeps moving and none falls behind indefinitely. The agent at
  the head of the line is never passed by one that needs less room.
* **A waiting agent is still running.** It stays assigned and keeps reporting its health, so neither Marten's own
  daemon nor [Wolverine-managed distribution](https://wolverinefx.net/guide/durability/marten/distribution.html)
  stops or reassigns it. It just does not load.
* **The store always makes progress.** A reservation is always granted when nothing at all is in flight. A budget
  smaller than one page slows the store down to one page at a time, and does not stop it.

`TenantLoadMemoryThreshold` is a second limit on top of the event count. It is a fraction of the garbage collector's
high memory load threshold (`GCMemoryInfo.HighMemoryLoadThresholdBytes`). Once the process reaches it, no new
pages are handed out until the events already in flight have been committed, whatever the budget still allows. The
default is `0.9`. Set it to `null` to use the event budget alone. It has no effect unless `TenantLoadBudget` is set.

::: warning
Set `TenantLoadBudget` in your `AddMarten()` configuration. The budget is read once per store per process, when
the first tenant agent starts, and a later change is ignored.
:::

The budget covers continuously running projections and rebuilds, including composite projection rebuilds, where
it also bounds the built batches because each page keeps its reservation until it has been processed.

### Choosing a budget

Think of the budget as a number of pages, where a page is your projection's `BatchSize` (500 by default). A budget
of a few pages is usually the right place to start.

These measurements are from the `TenantRebuildStress` project in the Marten repository. It rebuilds a two-stage
composite projection for 24 tenants at once with a `BatchSize` of 500, where each page builds about 3,000 upserts
of 8 KB documents:

| Configuration | Peak memory (workstation GC) | Rebuild time |
| --- | --- | --- |
| No budget | 8,215 MB | 8.6 s |
| `TenantLoadBudget = 4000` (8 pages) | 6,198 MB | 6.7 s |
| `TenantLoadBudget = 2000` (4 pages) | 1,185 to 1,410 MB | 7.6 to 7.9 s |
| `TenantLoadBudget = 500` (1 page) | 351 MB | 17.8 s |
| `SerializeTenantProjectionBatches` | 355 MB | 16.4 s |

Four pages kept the rebuild at about the speed of no budget with roughly a sixth of the memory. One page used the
least memory and took about twice as long. Eight pages was already close to no budget at all.

Under server GC the same runs peaked at 5,766 MB with no budget, 3,819 MB with a budget of 2000, and 2,138 MB with
a budget of 500. Server GC keeps more memory by design, so the absolute numbers are higher, but the budget still
reduces the footprint.

These numbers come from a laptop with about ±20% variance between runs. Use them to compare settings, and measure
your own system in a container with its real memory limit before you settle on a value.

### One batch at a time per projection

`SerializeTenantProjectionBatches` is the simpler and blunter of the two settings:

```cs
opts.Projections.SerializeTenantProjectionBatches = true;
```

When it is on, the tenant agents of one projection build and commit their batches one at a time on a node, in
turn, across every database of the store. The node holds one built batch per projection instead of one for every
running tenant agent.

* Each agent's pages stay in order, and an agent has at most one batch waiting for its turn.
* Turns are first in, first out, so the queue rotates through the tenants.
* A composite projection takes one turn per page for all of its members.
* A page that is still waiting for its turn when the agent is stopped is abandoned, and is picked up by whichever
  node runs the agent next. A page that has started runs to the end.

The trade-off is throughput. One projection's tenants no longer build in parallel on a node, in continuous mode as
well as in rebuilds. It also bounds only the built batches: every waiting agent can still hold up to
`MaximumHopperSize` (two pages, 2 x `BatchSize`, by default) loaded events.

Prefer `TenantLoadBudget`. A budget of one page uses about the same memory as the queue, a larger budget gives back
the speed, and the budget still helps under server GC, where the queue saved little. Turning both on gains nothing
over the queue alone.

### What is not governed

* A one-off `CatchUpAsync()` call loads one page at a time and does not go through the budget.
* With `RebuildFlushThreshold` set, a rebuild keeps snapshots in memory across pages until they are flushed. Neither
  setting bounds that memory.
* Event subscriptions build no projection batch, so `SerializeTenantProjectionBatches` does not apply to them.

## Waking the Daemon with LISTEN/NOTIFY <Badge type="tip" text="9.0" /> {#waking-the-daemon-with-listen-notify}

By default the async daemon discovers new events by polling the high water mark. If you want projections
and subscriptions to react to an append almost immediately, opt into PostgreSQL `LISTEN`/`NOTIFY`:

<!-- snippet: sample_async_daemon_listen_notify -->
<a id='snippet-sample_async_daemon_listen_notify'></a>
```cs
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // Off by default
    opts.Events.UseListenNotifyForEventAppends = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L103-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_listen_notify' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With the flag on, every `SaveChangesAsync()` that appends events also issues a `NOTIFY` on the
`mt_events_appended` channel, and the daemon holds a dedicated connection that `LISTEN`s on it and wakes the
high water detection as soon as a notification arrives. Polling stays in place as the safety net: if the
listening connection cannot be established or is lost, the daemon falls back to timed polling and
reconnects on a later cycle, so a missed notification only costs latency, never events.

Things to be aware of:

* The daemon needs one extra, long-lived connection per database for the `LISTEN`. Each daemon opens its own
  and closes it when the daemon is disposed, and any left open are closed when the store is disposed. Stopping
  a host disposes its daemons, so a stopped host leaves no listening sessions behind.
* `LISTEN` is a session-level feature, so the listening connection cannot go through PgBouncer in
  transaction pooling mode. Connect it to the database directly or use session pooling.
* The flag does nothing for events appended by other tools that do not send the `NOTIFY`; those are still
  picked up by polling.

## Daemon Settings Reference {#daemon-settings-reference}

The daemon's timing, leadership and parking settings are all on `opts.Projections`, where `opts` is the
`StoreOptions` passed to `AddMarten()`. This sample sets each of them to its default, except for `DaemonLockId`:

<!-- snippet: sample_async_daemon_settings_reference -->
<a id='snippet-sample_async_daemon_settings_reference'></a>
```cs
// Every value below is the default, except DaemonLockId
opts.Projections.FastPollingTime = 250.Milliseconds();
opts.Projections.SlowPollingTime = 1.Seconds();
opts.Projections.StaleSequenceThreshold = 3.Seconds();
opts.Projections.UseTransactionEvidenceForGapSkipping = true;
opts.Projections.HealthCheckPollingTime = 5.Seconds();
opts.Projections.ShardHeartbeatInterval = 10.Seconds();
opts.Projections.HighWaterStalenessThreshold = 30.Seconds();
opts.Projections.HighWaterProgressStallThreshold = 2.Minutes();

// HotCold leadership. LeadershipPollingTime is in milliseconds
opts.Projections.LeadershipPollingTime = 5000;
opts.Projections.AgentPauseTime = 1.Seconds();

// The default is 4444. Give every application that shares a database its own value
opts.Projections.DaemonLockId = 5150;

// Parking guard rails and replay batching
opts.Projections.Errors.ParkedTripMinimum = 20;
opts.Projections.Errors.ParkedTripFraction = 0.5;
opts.Projections.Errors.ParkedReplayBatchSize = 10;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/DaemonDocsSamples.cs#L18-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_settings_reference' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| Setting | Default | What it does |
| --- | --- | --- |
| `FastPollingTime` | 250 milliseconds | How long the high water agent waits before polling again after the mark moved. |
| `SlowPollingTime` | 1 second | How long the high water agent waits before polling again when it is caught up, or after a failed poll. |
| `StaleSequenceThreshold` | 3 seconds | How long a gap in the event sequence has to sit unfilled before the high water agent considers skipping it. See [Sequence Gaps and the High Water Mark](/events/async-daemon/high-water-mark#sequence-gaps-and-the-high-water-mark). |
| `UseTransactionEvidenceForGapSkipping` | `true` | Before skipping a stale gap, check PostgreSQL for a transaction that could still fill it, and hold while there is one. `false` goes back to skipping on time alone. |
| `HealthCheckPollingTime` | 5 seconds | How often the high water agent's watchdog runs. The projection coordinator also starts a paused shard again once it has been paused for longer than this. |
| `ShardHeartbeatInterval` | 10 seconds | How often each running shard publishes its state, picks up replay and discard requests for [parked identities](/events/async-daemon/errors#parking-a-failing-identity) from other processes, and prunes what it keeps for parking. A shorter interval picks requests up sooner but queries for them more often. 10 seconds is also the maximum: zero, negative or longer values are refused. |
| `HighWaterStalenessThreshold` | 30 seconds | How long the high water agent's poll loop can go without finishing a cycle before the watchdog restarts it. This measures the loop, not the mark, so a quiet store is never stale. |
| `HighWaterProgressStallThreshold` | 2 minutes | How long the mark can stay still while there are committed events above it before the watchdog restarts the high water agent. A restart never moves the mark. `null` turns this off. |
| `LeadershipPollingTime` | 5000 | Milliseconds between the projection coordinator's passes, in which it tries to take leadership locks and starts any shard that isn't running. |
| `AgentPauseTime` | 1 second | Used instead of `LeadershipPollingTime` between passes while any shard is paused. |
| `DaemonLockId` | 4444 | The advisory lock id HotCold leadership is built on. With one database, each shard's lock is this value plus a hash of the schema name and shard name. With several databases, it is the lock for each database as it is. **Give every application that shares a database its own value.** |
| `Wakeup` | `null` | An `IDaemonWakeup` that can end the high water agent's wait between polls early. With `null`, the agent just waits. With `opts.Events.UseListenNotifyForEventAppends` on, each daemon uses its own `LISTEN` listener instead, and this setting is left as it is. See [Waking the Daemon with LISTEN/NOTIFY](#waking-the-daemon-with-listen-notify). |
| `OtelPrefix` | `"marten"` | The prefix of the high water agent's span and its skipping counter, `{OtelPrefix}.daemon.highwatermark` and `{OtelPrefix}.daemon.skipping`. It doesn't change the per-shard spans and metrics. See [Open Telemetry and Metrics](/events/async-daemon/monitoring#open-telemetry-and-metrics). |

Three more settings on `opts.Projections.Errors` tune [parking](/events/async-daemon/errors#parking-a-failing-identity):

| Setting | Default | What it does |
| --- | --- | --- |
| `ParkedTripMinimum` | 20 | The fewest identities one batch has to fail before the systemic failure trip pauses the shard instead of parking them. |
| `ParkedTripFraction` | 0.5 | The share of a batch's identities that has to fail, more than this, before that trip pauses the shard. |
| `ParkedReplayBatchSize` | 10 | The most parked identities a "replay all" or "replay oldest N" puts into one batch of the shard. |

`MaxParkedIdentitiesPerShard` (default 1,000) is on the same object. The
[connection governors](#daemon-connection-governors) and the [tenant load budget](#the-tenant-load-budget) are described above.
See also [`StopAndDrainTimeout`](/events/async-daemon/operations#graceful-shutdown-and-the-drain-timeout) and the
[late event settings](/events/async-daemon/high-water-mark#events-that-commit-late).
