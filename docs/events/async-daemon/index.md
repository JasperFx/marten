---
description: "Run Marten projections in the background with the async daemon: setup, settings, error handling and monitoring."
---

# Async Projections Daemon

The *Async Daemon* is the nickname for Marten's built in asynchronous projection processing engine. The async daemon requires no other infrastructure
besides Postgresql and Marten itself. The daemon itself runs inside an [IHostedService](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services) implementation in your application. The **daemon is disabled by default**.

The *Async Daemon* will process events **in order** through all projections registered with an
asynchronous lifecycle.

This section covers:

| Page | What it covers |
| --- | --- |
| This page | Turning the daemon on, choosing a mode, and running it on more than one node |
| [Sequence Gaps and Late Events](/events/async-daemon/high-water-mark) | Why the daemon waits at a gap, what it skips, and events that commit late |
| [Error Handling and Parked Identities](/events/async-daemon/errors) | What happens when a projection fails, and how to replay or discard what was parked |
| [Tuning the Daemon](/events/async-daemon/tuning) | Connection limits, memory with many tenants, `LISTEN`/`NOTIFY`, and every setting |
| [Operating the Daemon](/events/async-daemon/operations) | Pausing and restarting shards, the command line, clean shutdown, and moving a projection from inline to async |
| [Monitoring the Daemon](/events/async-daemon/monitoring) | Projection progress, spans, metrics, and why a shard is down |
| [Health Checks](/events/async-daemon/healthchecks) | ASP.NET Core health checks for lagging, stalled or parked projections |
| [Reading Async Projection Data](/events/async-daemon/reading-async-data) | Waiting for a projection to catch up before you read it |

To test asynchronous projections, see [Testing Projections](/events/projections/testing#testing-async-projections). To rebuild
them, see [Rebuilding Projections](/events/projections/rebuilding).

First, some terminology:

* *Projection* -- a projected view defined by the `IProjection` interface and registered with Marten. See also [Projections](/events/projections/).
* *Projection Shard* -- a logical segment of events that are executed separately by the async daemon
* *High Water Mark* -- the furthest known event sequence that the daemon "knows" that all events with that sequence or lower can be safely processed in order by projections. The high water mark will frequently be a little behind the highest known event sequence number if outstanding gaps in the event sequence are detected.

There are only two basic things to configure the *Async Daemon*:

1. Register the projections that should run asynchronously
2. Turn the daemon on with `AddAsyncDaemon(DaemonMode.Solo)` or `AddAsyncDaemon(DaemonMode.HotCold)` (more on what these options mean later in this page)

As an example, this configures the daemon to run in the current node with a single active projection:

<!-- snippet: sample_bootstrap_daemon_solo -->
<a id='snippet-sample_bootstrap_daemon_solo'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(opts =>
            {
                opts.Connection("some connection string");

                // Register any projections you need to run asynchronously
                opts.Projections.Add<TripProjectionWithCustomName>(ProjectionLifecycle.Async);
            })
            // Turn on the async daemon in "Solo" mode
            .AddAsyncDaemon(DaemonMode.Solo);
    })
    .StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CommandLineRunner/AsyncDaemonBootstrappingSamples.cs#L17-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrap_daemon_solo' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Likewise, we can configure the daemon to run in *HotCold* mode like this:

<!-- snippet: sample_bootstrap_daemon_hotcold -->
<a id='snippet-sample_bootstrap_daemon_hotcold'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(opts =>
            {
                opts.Connection("some connection string");

                // Register any projections you need to run asynchronously
                opts.Projections.Add<TripProjectionWithCustomName>(ProjectionLifecycle.Async);
            })
            // Turn on the async daemon in "HotCold" mode
            // with built in leader election
            .AddAsyncDaemon(DaemonMode.HotCold);
    })
    .StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CommandLineRunner/AsyncDaemonBootstrappingSamples.cs#L88-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrap_daemon_hotcold' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Two articles go deeper on running the daemon in production: [Never Skip an Event: Hardening Marten's High Water Detection](https://jasperfx.net/news/never-skip-an-event-marten-high-water-detection), on how the daemon avoids passing over in-flight transactions, and [Managed Projection Distribution with the Critter Stack](https://jasperfx.net/news/managed-projection-distribution), on spreading projections over a cluster with Wolverine.

## How the Daemon Works

![How Aggregation Works](/images/aggregation-projection-flow.png "How Aggregation Projections Work")

First off, in production usage, events should be continuously flowing into the event storage within a Marten-ized PostgreSQL
database. Part of the async daemon is a little agent that constantly watches your
database to know where the *high water mark* is: the highest assigned event sequence number where it's safe to
process asynchronous projections and subscriptions to. At the same time, the async daemon always knows what the current progression
by event sequence number is for each individual asynchronous projection. Assuming that the "high water mark" is higher than
the current progression point, the daemon loads the next page of events above that projection's progression and applies
it, then records the new progression in the same transaction.

## Solo vs. HotCold

There are three ways to run the daemon:

1. *Solo* -- the daemon will be automatically started when the application is bootstrapped and all projections and projection shards will be started on that node. The assumption with Solo
   is that there is never more than one running system node for your application.
1. *HotCold* -- the daemon uses a built in [leader election](https://en.wikipedia.org/wiki/Leader_election) function, an advisory lock,
   to **ensure that each projection is running on exactly one running process**. With a single database there is one lock per
   projection shard. With [separate databases for multi-tenancy](/multi-tenancy/database-per-tenant) there is one lock per database,
   so whichever node holds it runs all of that database's projections (see [Projection Distribution](#projection-distribution)).
   HotCold is failover only. HotCold can do *some* load distribution through intentionally random assignment polling, but you cannot count on a "fair" distribution.
1. *Wolverine-managed distribution* -- if you have more than one node, this is what we recommend. Wolverine spreads
   the projections and subscriptions evenly across the running nodes, places them by capacity, keeps blue/green
   deployments apart, keeps related shards together, lets an operator pause, restart or pin an agent, and tells you
   why it could not place one. This mode is also more resilient to projection interruptions or a single projection *somehow* hitting the dreaded `ProgressionProgressOutOfOrderException` that can sometimes happen when node clusters are being started or stopped. See [Distributing Work with Wolverine](#distributing-work-with-wolverine) below.

Marten itself will not grow its own distribution of async projections across nodes; that job belongs to Wolverine.

`DaemonMode` has two more values. `Disabled` is the default when you never call `AddAsyncDaemon()`: nothing runs, and
Marten writes a warning to the console when the store is built if any projection is registered as `Async`. `ExternallyManaged` means another
system runs the async projections and subscriptions, which is how Wolverine-managed distribution works. The store
itself hosts no projection coordinator and starts no shards, the same as `Disabled`, but it doesn't warn, because the
projections do run somewhere. Integrations such as Wolverine set this mode; application code shouldn't need to. Under
`ExternallyManaged`, `ForceAllMartenDaemonActivityToCatchUpAsync()` only waits for the externally run shards to reach
the high water mark instead of driving them itself.

By default the `HotCold` leadership lock is session-scoped (`pg_try_advisory_lock`), so the session
holding it keeps no transaction open while it is the leader. Set
`options.Events.UseAdvisoryLockTransaction` to true to use a transaction-scoped lock
(`pg_try_advisory_xact_lock`) instead. That is the better fit behind PgBouncer in transaction pooling
mode, which can hand a session-scoped lock's server connection to another client, but it means the
leader keeps a transaction open for as long as it holds leadership.

<!-- snippet: sample_async_daemon_transaction_scoped_leadership_lock -->
<a id='snippet-sample_async_daemon_transaction_scoped_leadership_lock'></a>
```cs
builder.Services.AddMarten(opts =>
{
    opts.Connection(connectionString);

    // Opt into the transaction-scoped leadership lock
    opts.Events.UseAdvisoryLockTransaction = true;
})
.AddAsyncDaemon(DaemonMode.HotCold);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L26-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_transaction_scoped_leadership_lock' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Leadership lock monitoring

Marten also *monitors* the leadership lock, so that it notices when the connection holding the lock
is lost — a database restart or a fail-over. Without monitoring, `HasLock` keeps reporting true after
the lock is gone, and because the leadership loop only tries to re-attain a lock when `HasLock` says
it does not have one, two nodes can end up running the same projection. That is why monitoring is on
by default:

<!-- snippet: sample_async_daemon_unmonitored_leadership_lock -->
<a id='snippet-sample_async_daemon_unmonitored_leadership_lock'></a>
```cs
builder.Services.AddMarten(opts =>
{
    opts.Connection(connectionString);

    // Opt OUT of leadership lock monitoring. Only do this knowing the failure mode above.
    opts.Events.UseMonitoredAdvisoryLock = false;
})
.AddAsyncDaemon(DaemonMode.HotCold);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L44-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_unmonitored_leadership_lock' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Monitoring used to be visible in the database as a long-running `SELECT pg_catalog.pg_sleep(60)`,
which some monitoring tools reported as load. On a data source Marten owns that is no longer how it
works: the monitor waits client-side for a notification instead, and the backend simply sits `idle`
for up to a minute at a time. It still consumes no database resources.

Releasing the locks at shutdown is bounded by `Projections.StopAndDrainTimeout`
<Badge type="tip" text="9.46" />. Monitoring parks the lock connection in a one-minute wait between
checks, and a session-scoped lock multiplexes several held locks onto one such connection, so the
last release on a connection could end up waiting out that whole window — which made some host stops
take 60 or 120 seconds, with nothing logged
([#5567](https://github.com/JasperFx/marten/issues/5567)). The releases now run concurrently and stop
being waited on once the timeout is up; anything still outstanding finishes in the background and is
logged as a warning naming how many locks it was still waiting on. The practical consequence of
hitting that timeout is that leadership of those projections cannot move to another node until the
releases complete, so a rolling deployment may see a projection sit unowned for up to a minute.
Before 9.46 the stop simply blocked for the same period instead.

::: tip
Marten's gap detection recognizes its own leadership lock connections and never counts them as
possible appenders, so a transaction-scoped lock — whether currently held or leaked from a host that
has already been torn down — does not stall the high water mark. Before 9.23 it could: one such
session was enough to pin the mark for every later daemon in that process, surfacing as
`WaitForNonStaleProjectionDataAsync` timing out and a repeating
`Daemon high water detection is holding before the sequence gap` log. If you are on an older version
and see that, `UseAdvisoryLockTransaction = false` is the workaround, since a session-scoped lock
holds no transaction to be seen.
:::

## Projection Distribution

With HotCold, Marten takes one leadership lock per projection (or, with
[separate databases for multi-tenancy](/multi-tenancy/database-per-tenant), one per database, so that a node holds all of a
database's projections and fewer connections). Whichever node grabs a lock first runs that work. Since every node
races for every lock, the first node to start up usually ends up with all of it, and the others sit idle until it
goes away. That is failover, not load distribution.

A single projection can be split into [several shards](/events/projections/shards), each with a part of the streams and a
lock of its own.

### Distributing Work with Wolverine

If you run more than one node, use Wolverine-managed distribution instead of HotCold:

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

Wolverine's leader assigns every projection and subscription shard to a node and keeps them spread evenly as nodes
come and go. It can also place work by node capacity, keep blue/green versions of a projection on the right nodes,
keep related shards together, let an operator pause, restart or pin a shard, and report why a shard could not be
placed. See [Projection/Subscription Distribution](https://wolverinefx.net/guide/durability/marten/distribution.html)
in the Wolverine docs for the details.

To monitor and manage projections and subscriptions across the whole fleet, use
[CritterWatch](https://critterwatch.jasperfx.net). Wolverine-managed distribution works without CritterWatch too.

### A Shard Stopped by ProgressionProgressOutOfOrderException {#a-shard-stopped-out-of-order}

`ProgressionProgressOutOfOrderException` means a shard tried to commit progress that another process had already
moved past. That usually means two processes ran the same shard for a while, for example while nodes were starting
or stopping, or after the database restarted and two nodes both believed they held a leadership lock.

The shard that loses stops. **Under HotCold, Marten does not restart it**
([#6056](https://github.com/JasperFx/marten/issues/6056)). If the stopped shard is on the node that keeps the
leadership lock, nothing runs that shard any more, and `AsyncDaemonHealthCheck` reports it as unhealthy until that
process stops and another node takes the lock. With HotCold, restarting the process that holds the lock is the way
out.

Recovery from this error is part of [Wolverine-managed distribution](#distributing-work-with-wolverine), not of
Marten's own HotCold coordinator. With Marten 10 and Wolverine 7.4.1 or later, Wolverine restarts a shard that stopped
this way once every other live node confirms that it is not running it. CritterWatch alerts on a shard in this state
and lets an operator restart it from the console.

::: tip
Wolverine's check between nodes is most reliable today with `opts.UseTcpForControlEndpoint()`. In our tests over the
default database control queue, a shard sometimes stayed stopped for more than a minute.
:::

## PgBouncer

If you use Marten's async daemon feature *and* [PgBouncer](https://www.pgbouncer.org/), make sure you're aware of some 
[Npgsql configuration settings](https://www.npgsql.org/doc/compatibility.html#pgbouncer) for best usage with Marten. Marten's
async daemon uses [PostgreSQL Advisory Locks](https://www.postgresql.org/docs/current/explicit-locking.html) to help distribute work across an application cluster, and PgBouncer can
throw off that functionality without the connection settings in the Npgsql documentation linked above. 

::: tip
If you are also using [Wolverine](https://wolverinefx.net), its ability to [distribute Marten projections and subscriptions](https://wolverinefx.net/guide/durability/marten/distribution.html) does not depend on advisory
locks and also spreads work out more evenly through a cluster. 
:::

## Using the Async Daemon from DocumentStore

All of the samples so far assumed that your application used the `AddMarten()` extension
methods to configure Marten in an application bootstrapped by `IHostBuilder`. If instead you
want to use the async daemon from just an `IDocumentStore`, here's how you do it:

<!-- snippet: sample_use_async_daemon_alone -->
<a id='snippet-sample_use_async_daemon_alone'></a>
```cs
public static async Task UseAsyncDaemon(IDocumentStore store, CancellationToken cancellation)
{
    using var daemon = await store.BuildProjectionDaemonAsync();

    // Fire up everything!
    await daemon.StartAllAsync();

    // or instead, rebuild a single projection
    await daemon.RebuildProjectionAsync("a projection name", 5.Minutes(), cancellation);

    // or a single projection by its type
    await daemon.RebuildProjectionAsync<TripProjectionWithCustomName>(5.Minutes(), cancellation);

    // Be careful with this. Wait until the async daemon has completely
    // caught up with the currently known high water mark
    await daemon.WaitForNonStaleData(5.Minutes());

    // Start a single projection shard
    await daemon.StartAgentAsync("shard name", cancellation);

    // Or change your mind and stop the shard you just started
    await daemon.StopAgentAsync("shard name");

    // No, shut them all down!
    await daemon.StopAllAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CommandLineRunner/AsyncDaemonBootstrappingSamples.cs#L130-L160' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_async_daemon_alone' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
