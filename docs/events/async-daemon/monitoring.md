---
description: "Check projection progress, spans, metrics and shard status for the Marten async daemon."
---

# Monitoring the Daemon

## Diagnostics

The following code shows the diagnostics support for the async daemon as it is today:

<!-- snippet: sample_daemondiagnostics -->
<a id='snippet-sample_daemondiagnostics'></a>
```cs
public static async Task ShowDaemonDiagnostics(IDocumentStore store)
{
    // This will tell you the current progress of each known projection shard
    // according to the latest recorded mark in the database
    var allProgress = await store.Advanced.AllProjectionProgress();
    foreach (var state in allProgress) Console.WriteLine($"{state.ShardName} is at {state.Sequence}");

    // This will allow you to retrieve some basic statistics about the event store
    var stats = await store.Advanced.FetchEventStoreStatistics();
    Console.WriteLine($"The event store highest sequence is {stats.EventSequenceNumber}");

    // This will let you fetch the current shard state of a single projection shard,
    // but in this case we're looking for the daemon high water mark
    var daemonHighWaterMark = await store.Advanced.ProjectionProgressFor(new ShardName(ShardState.HighWaterMark));
    Console.WriteLine($"The daemon high water sequence mark is {daemonHighWaterMark}");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CommandLineRunner/AsyncDaemonBootstrappingSamples.cs#L109-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_daemondiagnostics' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Both `AllProjectionProgress()` and `ProjectionProgressFor()` accept an optional tenant id. With a
tenant id, the read targets the database containing that tenant. When the tenant id is omitted on
a store with a single database, the default database is used. When the tenant id is omitted under
multi-tenancy with multiple databases — including `MultiTenantedWithShardedDatabases()` — the read
spans *every* known database: `AllProjectionProgress()` concatenates each database's progression
rows (with `Events.UseTenantPartitionedEvents` the per-tenant rows carry the tenant id in their
shard identity, `{Name}:{ShardKey}:{tenantId}`, so results remain attributable per tenant), and
`ProjectionProgressFor()` returns the highest progression found for the shard name across the
databases. Since a tenant-qualified shard identity only ever exists in the one database that owns
the tenant, `ProjectionProgressFor()` with such an identity returns that tenant's exact
progression.

`store.Advanced.AllAsyncProjectionShardNames()` lists the shard names of every async projection, the names that
`StartAgentAsync()`, `StopAgentAsync()` and `StatusFor()` take. It doesn't include subscriptions.

If the high water mark ever ends up above the highest assigned event sequence in the database, which has been seen
when an application was connected to a PostgreSQL server that was shutting down, `store.Advanced.TryCorrectProgressInDatabaseAsync()`
pulls the high water mark, and the progression of any projection or subscription that is also above that sequence,
back to the highest assigned event sequence in that database. A shard whose progression is behind that sequence keeps
its position, so it still processes the events in between. When the mark isn't above that sequence it does nothing. The overload taking a tenant id corrects only the database that holds that tenant. The `marten --correct`
command does the same thing from the command line.

<!-- snippet: sample_async_daemon_correct_progress -->
<a id='snippet-sample_async_daemon_correct_progress'></a>
```cs
public static async Task CorrectProgression(IDocumentStore store, CancellationToken token)
{
    // The shard names of every async projection, e.g. "Trip:All"
    foreach (var shardName in store.Advanced.AllAsyncProjectionShardNames())
    {
        Console.WriteLine(shardName.Identity);
    }

    // Every database of the store
    await store.Advanced.TryCorrectProgressInDatabaseAsync(token);

    // Or only the database that holds one tenant
    await store.Advanced.TryCorrectProgressInDatabaseAsync("tenant1", token);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/DaemonDocsSamples.cs#L93-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_correct_progress' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Open Telemetry and Metrics <Badge type="tip" text="7.10" /> {#open-telemetry-and-metrics}

::: info
All of these facilities are used automatically by Marten. 
:::

See [Open Telemetry and Metrics](/otel) to learn more about exporting Open Telemetry data and metrics
from systems using Marten. 

If your system is configured to export metrics and Open Telemetry data from Marten like this:

<!-- snippet: sample_enabling_open_telemetry_exporting_from_marten -->
<a id='snippet-sample_enabling_open_telemetry_exporting_from_marten'></a>
```cs
// This is passed in by Project Aspire. The exporter usage is a little
// different for other tools like Prometheus or SigNoz
var endpointUri = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
Console.WriteLine("OLTP endpoint: " + endpointUri);

builder.Services.AddOpenTelemetry().UseOtlpExporter();

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing.AddSource("Marten");
    })
    .WithMetrics(metrics =>
    {
        metrics.AddMeter("Marten");
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/samples/AspireHeadlessTripService/Program.cs#L22-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_open_telemetry_exporting_from_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

*And* you are running the async daemon in your system, you should see these spans for each running projection or
subscription shard, named `marten.{name}.{shard key}.page.*`, where the name is the projection or subscription name
in lower case, without its version. The shard key is `all`, or a range such as `0000-0255` for a projection that runs in
[several shards](/events/projections/shards):

* `marten.{name}.{shard key}.page.execution` -- the execution of a page of events through the projection or
  subscription, tagged with `page.size`, `event.floor`, `event.ceiling` and `database.uri`
* `marten.{name}.{shard key}.page.loading` -- the loading of a page of events, tagged with `event.floor` and
  `database.uri`
* `marten.{name}.{shard key}.page.grouping` -- the grouping that a projection does before execution, with the same tags
  as `execution`. Subscriptions don't group

Each shard also gets seven metrics under the prefix `marten.{name}.{shard key}`. Metric names never include the
database: every measurement carries a `database.uri` tag instead, so with separate databases for multi-tenancy you
tell the databases apart by that tag.

* `processed` -- a counter of the events the shard has processed
* `gap` -- a histogram of the distance between the high water mark and the shard's progression
* `skipped` -- a counter of the events the shard skipped. Depending on your configuration, Marten skips events
  because of serialization errors, unknown events, or errors in *your* code when you've configured the daemon to skip
  them (see [Error Handling](/events/async-daemon/errors#error-handling))
* `parked` -- a counter of the identities the shard [parked](/events/async-daemon/errors#parking-a-failing-identity)
* `unparked` -- a counter of the identities taken off the parked list, with an `outcome` tag as well
* `parked.held_events` -- a counter of the events held back because their identity is parked
* `parked.current` -- a gauge of how many identities the shard holds parked right now. It's registered the first time
  the shard reports a parked count

::: tip
The `gap` metrics are a good health check on the performance of any given projection or subscription. If this gap
is growing, that's a sign that your projection or subscription isn't being able to keep up with the incoming
events
:::

## High Water Mark Spans and Metrics <Badge type="tip" text="7.33" /> {#high-water-mark}

Marten emits [Open Telemetry](https://opentelemetry.io/) spans and metrics around the high water mark detection in the
async daemon. For why the mark holds or skips a gap, see
[Sequence Gaps and the High Water Mark](/events/async-daemon/high-water-mark#sequence-gaps-and-the-high-water-mark).

Each poll of the high water agent is a span named `marten.daemon.highwatermark`, whatever the number of databases. It
carries a `database.uri` tag to say which database it polled, and these tags:

* `sequence` -- the largest event sequence that has been assigned to the database at this point
* `status` -- either `CaughtUp`, `Changed`, or `Stale` meaning "all good", "proceeding normally", or "uh, oh, something is up with outstanding transactions"
* `current.mark` -- the current, detected "high water mark" where Marten says is the ceiling on where events can be safely processed
* `skipped` -- this tag will only be present as a "true" value if Marten is forcing the high water detection to skip stale gaps in the event sequence
* `last.mark` -- if skipping event sequences, this will be the last good mark before the high water detection calculated the skip

There is also a counter called `marten.daemon.skipping` that counts each time the high water detection skips a stale
gap. It has no tags. The `marten` prefix of both comes from `opts.Projections.OtelPrefix`.

## Extended Progression Tracking

Extended progression tracking adds nine monitoring columns (`heartbeat`,
`agent_status`, `pause_reason`, `running_on_node`, `failure_category`, `failure_event_sequence`,
`failure_event_type`, `failure_event_tenant_id`, `parked_count`) to `mt_event_progression`. The async daemon writes
them from existing runtime state and the shard-state selector reads them back
into `ShardState` so monitoring tooling such as CritterWatch can display
per-shard health.

Two further columns, `warning_behind_threshold` and `critical_behind_threshold`, are also created but
are neither written nor read — nothing has ever owned the value, and every lag threshold lives in the
monitoring tool. They are kept rather than dropped purely so that upgrading does not change this
table's schema: `alter table … drop column` needs an ACCESS EXCLUSIVE lock on a small, hot table that
every running daemon writes, and while that lock waits it blocks every reader and writer behind it.
Two always-NULL columns are the cheaper trade.

### Why a shard is down <Badge type="tip" text="9.20" /> {#why-a-shard-is-down}

The four `failure_*` columns record the *classified* reason a shard paused or stopped, so a consumer
polling the database — which is exactly what a monitoring tool must fall back to when the node that
was running the shard is down — sees the same reason an in-process `ShardState` observer does instead
of only that the shard is `Paused`. They are read back onto `ShardState.Failure`:

<!-- snippet: sample_async_daemon_reading_shard_failures -->
<a id='snippet-sample_async_daemon_reading_shard_failures'></a>
```cs
var states = await store.Storage.Database.AllProjectionProgress();
foreach (var state in states.Where(x => x.Failure != null))
{
    // ApplyEvent, EventSerialization, UnknownEventType, ProgressionOutOfOrder,
    // ParkedLimitReached, or Other
    Console.WriteLine($"{state.ShardName}: {state.Failure!.Category} on {state.Failure.Event}");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L134-L144' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_reading_shard_failures' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`failure_category` stores the enum *name* rather than its ordinal, so reordering
`ShardFailureCategory` in a future release can never silently re-label rows an older deployment wrote.
The reason *text* has no column of its own — `ShardFailure.Detail` is exactly what `pause_reason` has
always carried.

Marten's own read-path exceptions declare their category, so a body that fails to deserialize reports
`EventSerialization` with the offending event's sequence and type alias, and an event type alias with
no registered .NET type reports `UnknownEventType`. The two are kept apart deliberately: bad data
needs a serializer or data fix, while a missing registration is usually a deployment gap or a rollback
past the event type's introduction.

A shard that recovers clears its failure columns on the next successful start, so a supervisor built on
them does not keep alerting on a failure that was fixed an hour ago.

**Default: on** <Badge type="tip" text="10.0" />. The columns are useful for any stuck-shard diagnosis -- not
just CritterWatch -- and the write-side cost is negligible, because they carry already-computed
daemon-internal values. It was on by default in 9.7.0, reverted in 9.7.1, and is on again in 10.0
(see [marten#5763](https://github.com/JasperFx/marten/issues/5763)). The `mt_mark_event_progression_extended`
database function is no longer part of the schema -- the daemon always wrote through plain `UPDATE`
statements -- so the flip needs no DDL on a database migrated by 9.31 or later.

The columns themselves are created for **every** store regardless of this setting, and the next
`ApplyAllConfiguredChangesToDatabaseAsync()` adds them to an existing database. They are nullable, so
no backfill is required.

That the shape does not depend on the setting is deliberate. It used to, and two `DocumentStore`s
pointed at the same `DatabaseSchemaName` that disagreed about the flag then stripped each other's
columns on every schema application -- last writer wins, with no warning on either side. Two
processes over one schema is an ordinary arrangement (a service beside a seeder, a reporting job or
a migration tool), so the table shape is now the same for all of them
(see [marten#5309](https://github.com/JasperFx/marten/issues/5309)).

To restore the 9.x behavior, opt out by setting the toggle (`IEventStoreInstrumentation.ExtendedProgressionEnabled`
is the same switch under its storage-agnostic name; both read and write one field):

```cs
opts.Events.EnableExtendedProgressionTracking = false;
```

Marten registers a storage-agnostic
[`IEventStoreInstrumentation`](https://github.com/JasperFx/jasperfx/blob/main/src/JasperFx.Events/IEventStoreInstrumentation.cs)
adapter (from JasperFx.Events 2.9.0) in the container. Satellite packages such as
`Wolverine.CritterWatch.Marten` control the same columns by resolving that service
from DI and setting its `ExtendedProgressionEnabled` property -- no reference to Marten's concrete
`EventGraph` required.

The adapter's value is applied at store build only if something actually set it, so it does **not**
overwrite a direct `opts.Events.EnableExtendedProgressionTracking = ...` of either polarity and the
two paths compose. Setting `ExtendedProgressionEnabled = false` on the adapter is a real opt-out, not
merely the absence of an opt-in. (Note that `opts.Events` -- Marten's `EventGraph` -- does not itself
implement `IEventStoreInstrumentation`; use the `EnableExtendedProgressionTracking` property shown
above.)

### What extended progression actually costs

The columns themselves are free -- they ride along on writes the daemon already makes when a shard
starts, pauses or stops. What is **not** free is the *periodic* heartbeat: a timer-driven flush that
opens its own connection and transaction **per shard database, per node**.

Marten 9.22.4 / JasperFx 2.39 turns that periodic beat **off by default**. Only status transitions
reach the database, so an idle store makes no telemetry writes at all. Before that it ran on a
hardcoded 5-second interval with no configuration path, which on a 512-shard-database store worked out
to roughly 37 connection acquisitions per second per node to keep a handful of rows current -- enough
to exhaust a small per-database connection pool and queue application requests behind it
(see [marten#5167](https://github.com/JasperFx/marten/issues/5167)).

If you want the periodic beat back -- a monitoring console that needs to distinguish "this shard is
alive but idle" from "this shard's agent died" -- opt in explicitly and pick a cadence that suits your
database count:

<!-- snippet: sample_async_daemon_extended_progression_heartbeat -->
<a id='snippet-sample_async_daemon_extended_progression_heartbeat'></a>
```cs
opts.Events.EnableExtendedProgressionTracking = true;

// Off by default. Any positive value restores the periodic flush at that cadence;
// null, zero or negative keeps it off.
opts.Projections.ExtendedProgressionHeartbeatInterval = TimeSpan.FromSeconds(30);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L149-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_extended_progression_heartbeat' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Budget it as `databases-on-this-node / interval` connection acquisitions per second. All shard states
that arrive within one interval are coalesced into a single flush on one rented connection, so the
connection cost scales with the number of databases rather than the number of shards.

Within that flush each shard's row is written by its **own single-row statement, in its own implicit
transaction**. That is deliberate and load-bearing: a batch is there to amortize the *connection*, not
the transaction. Marten 9.22.4 and earlier folded the flush into one `UPDATE ... FROM unnest(...)`,
which takes a row lock on every shard in the batch and holds all of them until it commits — so a single
slow projection batch sitting on one progression row stalled the telemetry write of every *other* shard
on that database, and whatever was queued behind those. If you are diagnosing lock waits on
`mt_event_progression` on an older version, note that `pg_blocking_pids()` reports only *direct*
blockers: the telemetry `UPDATE` genuinely is the blocker, and the projection transaction that is the
real root is one hop further down the chain. Walk it recursively.

::: tip
Status transitions are always written immediately regardless of this setting, so `agent_status`,
`pause_reason` and the `failure_*` columns stay current with the beat switched off. The only thing you
lose is the periodic refresh of `heartbeat` on a shard that is quietly making progress.
:::
