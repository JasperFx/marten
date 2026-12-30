---
description: "Control the Marten async daemon at runtime and from the command line, shut it down cleanly, and move projections to it."
---

# Operating the Daemon

## Accessing the Executing Async Daemon

Marten supports access to the executing instance of the daemon for each database in your system.
You can use this approach to track progress or start or stop individual projections like so:

<!-- snippet: sample_using_projection_coordinator -->
<a id='snippet-sample_using_projection_coordinator'></a>
```cs
public static async Task accessing_the_daemon(IHost host)
{
    // IProjectionCoordinator is registered as a singleton in your
    // application by IServiceCollection.AddMarten()

    var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

    // If targeting only a single database with Marten
    var daemon = coordinator.DaemonForMainDatabase();
    await daemon.StopAgentAsync("Trip:All");

    // If targeting multiple databases for multi-tenancy
    var daemon2 = await coordinator.DaemonForDatabase("tenant1");
    await daemon2.StopAllAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/DaemonUsage.cs#L10-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_projection_coordinator' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
While the coordinator is running (`Solo` or `HotCold`), it starts any shard it owns that isn't running on its next pass,
within `LeadershipPollingTime` (5 seconds by default). A shard you stop with `StopAgentAsync()` or `PauseShardAsync()`
therefore comes back on its own. To keep shards stopped, call `PauseAsync()` on the coordinator first, and
`ResumeAsync()` when you're done.
:::

For a store registered with `AddMartenStore<TStore>()`, resolve `IProjectionCoordinator<TStore>` instead. These are the
members for controlling the coordinator and its daemons at runtime:

| Member | What it does |
| --- | --- |
| `IProjectionCoordinator.PauseAsync()` | Stops the coordinator's leadership loop, so nothing is restarted, and stops every running shard on every database. Leadership locks are kept. |
| `IProjectionCoordinator.ResumeAsync()` | Starts the leadership loop again, which starts the shards again. Pair it with `PauseAsync()`. |
| `IProjectionCoordinator.AllDaemonsAsync()` | The daemon of each of the store's databases. |
| `IProjectionDaemon.PauseShardAsync(projectionName, tenantId, token)` | Stops every running shard of a projection, matched by the projection's name, so you don't need the shard's key or version. A tenant id stops only that tenant's shards, and `null` stops them all. Start them again with `StartAgentAsync()` or `StartAllAsync()`. |
| `IProjectionDaemon.StatusFor(shardName)` | `Running`, `Paused` or `Stopped`. A shard this daemon doesn't hold is `Stopped`. |
| `IProjectionDaemon.HasAnyPaused()` | Whether any of this daemon's shards is paused. |
| `IProjectionDaemon.EjectPausedShard(shardName)` | Removes a paused shard from the daemon without stopping it, so that it can be started fresh. The coordinator uses it when it fails to restart a paused shard. |
| `IProjectionDaemon.RestartHighWaterAgentAsync(token)` | Restarts the high water agent's poll loop. It never moves the mark. Check `IsHighWaterStale` and `HighWaterLastPolledAt` first. |
| `IProjectionDaemon.CatchUpAsync(token)` | Stops the running shards and runs every async projection and subscription up to the high water mark inline. It's for tests: nothing is restarted afterwards. `ForceAllMartenDaemonActivityToCatchUpAsync()` on `IHost` pauses the coordinator, calls it on every daemon, and by default starts the coordinator again. |
| `IProjectionDaemon.FetchParkedIdentitiesAsync(projectionName, tenantId, token)` | The identities of a projection parked in this daemon's database, oldest first, with the error that parked each one. |
| `IProjectionDaemon.ReplayParkedIdentitiesAsync(projectionName, tenantId, selection, token)` | Replays `ParkedSelection.All` or `ParkedSelection.OldestFirst(n)` of a projection's parked identities in the shards this daemon runs, at most `ParkedReplayBatchSize` to a batch. |
| `IProjectionDaemon.IsIdentityParked(projectionName, tenantId, identity)` | Whether an identity is parked in a shard this daemon runs. `false` when the shard isn't running here. |

<!-- snippet: sample_async_daemon_runtime_controls -->
<a id='snippet-sample_async_daemon_runtime_controls'></a>
```cs
public static async Task ControlTheRunningDaemon(IHost host, CancellationToken token)
{
    var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

    // Stop the coordinator from starting shards again, and stop every running shard
    // on every database. Nothing restarts until ResumeAsync()
    await coordinator.PauseAsync();

    foreach (var daemon in await coordinator.AllDaemonsAsync())
    {
        // Running, Paused or Stopped. A shard this daemon doesn't hold is Stopped
        Console.WriteLine($"Trip:All is {daemon.StatusFor("Trip:All")}");
    }

    await coordinator.ResumeAsync();
}

public static async Task WorkWithOneDaemon(IProjectionDaemon daemon, CancellationToken token)
{
    // Stop every running shard of one projection, matched by name. Pass a
    // tenant id to stop only that tenant's shards
    await daemon.PauseShardAsync("Trip", tenantId: null, token);

    // Restart the high water agent's poll loop if it has stopped cycling.
    // This never moves the high water mark
    if (daemon.IsHighWaterStale)
    {
        await daemon.RestartHighWaterAgentAsync(token);
    }

    // The identities parked in this daemon's database, oldest first
    var parked = await daemon.FetchParkedIdentitiesAsync("Trip", tenantId: null, token);
    Console.WriteLine($"{parked.Count} Trip identities are parked");

    // Replay the five identities parked first, in the shard that runs them here
    var results = await daemon.ReplayParkedIdentitiesAsync("Trip", tenantId: null,
        ParkedSelection.OldestFirst(5), token);

    foreach (var result in results)
    {
        Console.WriteLine($"{result.Identity}: {result.Outcome}");
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/DaemonDocsSamples.cs#L45-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_runtime_controls' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Command Line Support

If you're using [Marten's command line support](/configuration/cli), you have the `projections` command to help
manage the daemon at development or even deployment time.

The command takes an action as its first argument: `run` (the default), `list`, `rebuild`, `parked`, `floor` or
`definitions`. Options like `--projection` and `--tenant` are flags.

To just start up and run the async daemon for your application in a console window, use:

```bash
dotnet run -- projections
```

To list out all the known projection shards, use:

```bash
dotnet run -- projections list
```

To run a single projection, use:

```bash
dotnet run -- projections --projection [projection name]
```

or

```bash
dotnet run -- projections -p [projection name]
```

To rebuild all the known projections with both asynchronous and inline lifecycles, use:

```bash
dotnet run -- projections rebuild
```

To rebuild a single projection at a time, use:

```bash
dotnet run -- projections rebuild -p [projection name]
```

If you are using multi-tenancy with multiple Marten databases, you can choose to rebuild the
projections for only one tenant database -- but note that this will rebuild the entire database
across all the tenants in that database -- by using the `--tenant` flag like so:

```bash
dotnet run -- projections rebuild --tenant tenant1
```

To list the identities that are [parked](/events/async-daemon/errors#parking-a-failing-identity), or to ask the node running a projection to
replay or discard them, use the `parked` action:

```bash
dotnet run -- projections parked
dotnet run -- projections parked --projection Trip --replay --identity [stream id]
dotnet run -- projections parked --projection Trip --discard --identity [stream id] --yes
```

`--replay --all`, `--replay --oldest N` and `--wait` are described in the JasperFx documentation for
[the parked command line](https://shared-libs.jasperfx.net/events/parked-identities#command-line).

To print the definition of every projection, to check a build against a lock file, or to accept a changed definition, use
the `definitions` action. See [the definitions action](#the-definitions-action) below.

::: tip
The help also lists the `release` and `rollouts` actions. They are for event stores that support `StartWhenReleased()`.
Marten doesn't, so both answer with an error and change nothing.
:::

These are the `projections` command's own flags. `dotnet run -- help projections` lists them along with the shared
host flags such as `--environment`.

| Flag | Applies to | What it does |
| --- | --- | --- |
| `-p`, `--projection <name>` | all but `list` | Only this projection. `floor` and `parked` need it to change anything. Not with `definitions --write` or `--check`, because a lock file holds every projection. |
| `-s`, `--store <store>` | all but `list` | Only the event store whose subject uri matches, or whose uri scheme matches a bare name. Ignored when there's only one store. Not with `definitions --write` or `--check`. |
| `-d`, `--database <identifier>` | all but `list` | Only this database of a store with several. Ignored with only one database. With `definitions`, only for `--accept` and `--keep-report`. |
| `-t`, `--tenant <tenant>` | all but `list`, `definitions` | Only the database that holds this tenant, all of it. For `floor` and `parked`, also that tenant's own floor or parked identities. |
| `--shard-timeout <time>` | `rebuild` | How long each shard's rebuild may take, such as `10m` or `90s`. The default is 5 minutes. |
| `-a`, `--advance` | `run`, `rebuild` | First advance the high water mark of every selected database to the latest committed event sequence. Any gap below it is skipped for good. |
| `--max-concurrent <n>` | `rebuild` | The most projections rebuilt at once within one database. The default is `MaxConcurrentRebuildsPerDatabase`. |
| `--show`, `--pin-current`, `--set <n>`, `--clear` | `floor` | See [the floor action](#the-floor-action) below. |
| `--replay`, `--discard`, `--identity <id>`, `--all`, `--oldest <n>`, `--wait <seconds>` | `parked` | See the [parked command line](https://shared-libs.jasperfx.net/events/parked-identities#command-line). |
| `--write <file>`, `--check <file>`, `--fail-on <answer>`, `--accept <projection>`, `--keep-report`, `--against <file>`, `--json <file>` | `definitions` | See [the definitions action](#the-definitions-action) below. |
| `--yes` | `floor`, `parked`, `definitions --accept` | Don't ask for confirmation before changing anything. |

`--advance` is the command line form of `AdvanceHighWaterMarkToLatestAsync()`, with the same warning as in
[Sequence Gaps and the High Water Mark](/events/async-daemon/high-water-mark#sequence-gaps-and-the-high-water-mark): events still in flight below the new
mark are never seen by the async projections.

```bash
dotnet run -- projections rebuild -p Trip --shard-timeout 10m
dotnet run -- projections --advance
```

### The floor action {#the-floor-action}

A projection's start floor is the event sequence below which it never starts, even when it's rebuilt. It's stored in
the `mt_event_projection_floors` table, keyed by the projection's name without its version and, under
`UseTenantPartitionedEvents`, by tenant. `SubscribeFromFirstRun()` pins one, as described in
[Pinning the start on the first run](/events/subscriptions#pinning-the-start-on-the-first-run). The `floor` action shows
or changes it without SQL:

```bash
# Show the stored floor of every projection (--show is the default)
dotnet run -- projections floor

# Pin Trip's floor at the highest event sequence in the database right now
dotnet run -- projections floor --projection Trip --pin-current

# Set it to a sequence, or clear it
dotnet run -- projections floor --projection Trip --set 250000 --yes
dotnet run -- projections floor --projection Trip --clear
```

* Use only one of `--show`, `--pin-current`, `--set` and `--clear`.
* A change needs `--projection`, applies to every selected database, and asks for confirmation unless you pass `--yes`.
  When nobody can answer, because input is redirected, it changes nothing and tells you to use `--yes`.
* `--tenant` picks that tenant's floor. Leave it off for the store-global floor, which is also the one a database per
  tenant store uses.
* Nothing is replayed when you change a floor. The next continuous start or rebuild of the projection uses it. A
  cleared floor means the next rebuild replays from the beginning, or from the floor configured in code.
* The `floor` action doesn't start a daemon, and `--advance` does nothing with it.

### The definitions action <Badge type="tip" text="10.8" /> {#the-definitions-action}

Marten can describe each projection as a *definition*, and say from two definitions whether a change needs a rebuild. The
`definitions` action prints them, keeps them in a lock file, and checks a build against that file:

```bash
# Print the definition of every projection
dotnet run -- projections definitions

# Write them to a lock file, and check that file in
dotnet run -- projections definitions --write projections.lock.json

# Compare the build with the lock file. Fails when they differ
dotnet run -- projections definitions --check projections.lock.json
```

* None of these opens a database. The application's host is built and never started, so a CI job without a database can
  run them.
* `--check` fails for any difference. `--fail-on Refold` and `--fail-on NewVersion` let smaller ones pass.
* `--accept <projection>` is the one that writes to a database, for a store that uses `TrackDefinitions()`. It takes the
  definition a projection has now as the one its documents were built under, asks for confirmation unless you pass `--yes`,
  and applies to every database unless you name one with `--database`.
* `--keep-report` reports
  [which members of a composite could keep their documents](/events/projections/definitions#which-members-of-a-composite-could-keep-their-documents)
  under a new version. It is only a report: Marten 10.8 still rebuilds every member.
* `projections fingerprint`, the earlier name of this action, does the same.

[Tracking Projection Definitions](/events/projections/definitions) explains the definitions, the answers and what they
don't see.

## Graceful Shutdown and the Drain Timeout <Badge type="tip" text="9.20" /> {#graceful-shutdown-and-the-drain-timeout}

When a projection or subscription shard is stopped, the daemon does not simply cancel it. It first tries to
*drain* the agent: let the in-flight page of events finish being applied, then flush the shard's progression row
so the next start picks up exactly where this one left off. `StopAndDrainTimeout` bounds how long the daemon
waits for that drain on **a single** shard:

```cs
// The default is 5 seconds
opts.Projections.StopAndDrainTimeout = 30.Seconds();
```

The bound applies to every stop path: stopping one agent, stopping all agents (the `SIGTERM`/host shutdown
path), and the internal stop-if-already-running replacement that happens when an agent is reassigned.

### What a drain actually does <Badge type="tip" text="9.47" /> {#what-a-drain-actually-does}

A drain is deliberately **not** "process everything that is queued". Three things happen:

1. The page or range **in flight** is allowed to finish, and its progression is committed.
2. Pages or ranges still **queued** behind it are skipped. They are not lost — the next owner of the shard
   resumes them from the committed progression row.
3. If the in-flight page is still running when `StopAndDrainTimeout` expires, it is **cancelled**, and its
   transaction — the projection or subscription writes *plus* the progression update — rolls back together. That
   page is processed again by whichever node runs the shard next.

This is what makes shutdown bounded rather than proportional to the backlog, and it is what stops a node that
has lost a shard's lock from continuing to apply its backlog alongside the new owner. That overlap used to end
in `ProgressionProgressOutOfOrderException` and a **Stopped** shard, because progression is written with an
optimistic `last_seq_id` guard and only one of the two nodes can win it.

Two copies of a shard that start together from no progression row race on the row's first insert instead, and the
loser fails with PostgreSQL's duplicate key error (23505) on `mt_event_progression`. That is the same conflict, and
since 10.7 <Badge type="tip" text="10.7" /> the daemon reports it the same way: `ShardFailureCategory.ProgressionOutOfOrder`
and a **Stopped** shard. Before 10.7 it was reported as `Other` and the shard paused. A duplicate key on any other
table, such as a projected document's, is still the projection's failure and pauses the shard.

::: warning
**A page slower than `StopAndDrainTimeout` is re-processed on every shutdown and every rebalance.** Delivery has
always been at-least-once, so this is not a new guarantee — but duplicates become far more likely for slow
pages. Anything a projection or subscription does *outside* the store session does not roll back with the
cancelled transaction: HTTP calls, or sends that bypass the [transactional outbox](https://wolverinefx.net/guide/durability/).
If your pages are legitimately slow, raise `StopAndDrainTimeout` rather than discover this as duplicate
processing.
:::

**Why you would raise it.** So that in-flight pages finish instead of being cancelled and re-processed. Raise
the timeout when pages legitimately take longer than five seconds — a large `BatchSize`, expensive projection
code, heavy rebuild load, or a slow or contended database. A shard whose pages never finish inside the bound
makes no forward progress across a restart loop: every attempt is cancelled and rolled back, and the next one
starts from the same place. This is most visible shutting down a host with a large agent universe: a
[database-per-tenant](/multi-tenancy/database-per-tenant) deployment with thousands of (projection × tenant) shards all
draining inside a Kubernetes termination grace window.

::: tip
A per-shard bound is only useful if the process lives long enough to spend it. Match a raised
`StopAndDrainTimeout` with the host's own `HostOptions.ShutdownTimeout` and, on Kubernetes, the pod's
`terminationGracePeriodSeconds`.
:::

**Why you would lower it.** A deployment that would rather cut a wedged shard loose quickly and take the
progression replay hit — to keep node failover and reassignment latency low, for instance — can set it below
the default.

**Opting out.** `Timeout.InfiniteTimeSpan`, or any non-positive value, removes the separate bound so the drain
is limited only by the daemon's own cancellation. Be aware that this means a genuinely wedged shard can hold up
shutdown indefinitely.

## Migrating a Projection from Inline to Async <Badge type="tip" text="7.35" /> {#migrating-a-projection-from-inline-to-async}

::: warning
This will only work correctly *if* you have system downtime before migrating the new version of the code with this option
enabled. This feature cannot support a "blue/green" deployment model. Marten needs to system to be at rest before it starts
up the projection asynchronously or there's a chance you may "skip" events in the projection.
:::

During the course of a system's lifetime, you may find that you want to change a projection that's currently running
with a lifecycle of `Inline` to running asynchronously instead. If you need to do this *and* there is no structural change
to the projection that would require a projection rebuild, you can direct Marten to start that projection at the highest
sequence number assigned by the system (not the high water mark, but the event sequence number which may be higher).

To do so, use this option when registering the projection:

<!-- snippet: sample_using_subscribe_as_inline_to_async -->
<a id='snippet-sample_using_subscribe_as_inline_to_async'></a>
```cs
opts
    .Projections
    .Snapshot<SimpleAggregate>(SnapshotLifecycle.Async, o =>
    {
        // This option tells Marten to start the async projection at the highest
        // event sequence assigned as the processing floor if there is no previous
        // async daemon progress for this projection
        o.SubscribeAsInlineToAsync();
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Aggregations/converting_projection_from_inline_to_async.cs#L30-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_subscribe_as_inline_to_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Just to be clear, when Marten's async daemon starts a projection with this starting option:

1. If there is no previously recorded progression, Marten will start processing this projection with the highest assigned event sequence
   in the database as the floor and record that value as the current progress
2. If there is a previously recorded progression, Marten will start processing this projection at the recorded sequence as normal
