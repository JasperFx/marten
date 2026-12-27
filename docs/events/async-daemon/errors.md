---
description: "What the Marten async daemon does when a projection fails: retry, park the failing identity, pause or skip."
---

# Error Handling and Parked Identities

## Error Handling

In all examples, `opts` is a `StoreOptions` object.

A transient failure while the daemon builds a projection batch, like a dropped connection, a deadlock, a command timeout
or an exhausted connection pool, goes through the daemon's own Polly pipeline first: by default the batch is built again
up to 3 times, and then the shard pauses. Replace that pipeline with `opts.ConfigureDaemonPolly(...)`, and start the
builder with `AddMartenDaemonBatchDefaults()` to keep the default and add to it. `opts.ConfigureDaemonPolly(_ => { })`
turns the retries off. See [The async daemon builds a failed batch again](/configuration/retries#the-async-daemon-builds-a-failed-batch-again).

When your own projection code fails on an event, you choose what the daemon does: park the one failing identity, pause
the projection, or skip the event. Marten 10 parks by default. Parking, its guard rails, transient retries and replaying or
discarding a parked identity are covered in
[Parking a Failing Projection Identity](https://shared-libs.jasperfx.net/events/parked-identities).

The sample below turns skipping on for continuous runs:

::: warning
Setting `SkipApplyErrors` and `SkipSerializationErrors` to `true`, as this sample does, turns parking off and goes back
to skipping failed events the way Marten 9 did. Leave those two lines out if you want to keep Marten 10's default of
parking a failing identity.
:::

<!-- snippet: sample_async_daemon_error_policies -->
<a id='snippet-sample_async_daemon_error_policies'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(opts =>
            {
                // connection information...

                opts.Projections.Errors.SkipApplyErrors = true;
                opts.Projections.Errors.SkipSerializationErrors = true;
                opts.Projections.Errors.SkipUnknownEvents = true;

                opts.Projections.RebuildErrors.SkipApplyErrors = false;
                opts.Projections.RebuildErrors.SkipSerializationErrors = false;
                opts.Projections.RebuildErrors.SkipUnknownEvents = false;
            })
            .AddAsyncDaemon(DaemonMode.HotCold);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/ErrorHandling.cs#L13-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_error_policies' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| Option                | Description                                                                                                            | Continuous Default | Rebuild Default |
|-----------------------|------------------------------------------------------------------------------------------------------------------------|--------------------|-----------------|
| `ApplyErrors`         | What happens when projection code (not Marten or PostgreSQL) throws on an event: `Park`, `Pause` or `Skip`             | `Park`             | `Pause`         |
| `SerializationErrors` | What happens when an event can't be deserialized or upcast: `Park`, `Pause` or `Skip`                                  | `Park`<sup>*</sup> | `Pause`         |
| `SkipUnknownEvents`   | Should unknown event types be skipped by the daemon?                                                                   | True               | False           |

<sup>*</sup> Only a single-stream projection parks on a serialization error. A multi-stream projection needs the event's
body to know which identity it belongs to, so it pauses instead.

`SkipApplyErrors` and `SkipSerializationErrors` still work: `true` means `Skip` and `false` means `Pause`.

`Skip` writes a `DeadLetterEvent` for the event and moves on. `Pause` stops that one projection. During a rebuild, any
error that isn't skipped stops the rebuild. `Park` is new in Marten 10 and is described below.

`Park` doesn't apply to every failure. An exception from your own projection code parks the identity. A systemic
database failure, like a missing column or a permissions problem, pauses the projection instead, because every identity
would fail the same way. A transient failure, like a deadlock or a connection pool timeout, doesn't park, pause or skip
anything at first: the daemon retries the whole batch through its Polly pipeline, and pauses only when that gives up.
Inline projections never park, and neither does a full rebuild. The complete rules are in
[What fails and what parks](https://shared-libs.jasperfx.net/events/parked-identities#what-fails-and-what-parks).

### Parking a failing identity <Badge type="tip" text="10.0" /> {#parking-a-failing-identity}

By default in Marten 10, when an async aggregation projection throws on an event, the daemon parks that one identity
(one aggregate document) instead of skipping the event or pausing the whole projection. The parked identity's document
stays at its last good state, its later events are held back, and every other document keeps moving. You can see what's
parked in the `mt_parked_identities` table, and replay or discard a parked identity once you've fixed the problem:

<!-- snippet: sample_async_daemon_replay_or_discard_parked_identity -->
<a id='snippet-sample_async_daemon_replay_or_discard_parked_identity'></a>
```cs
var daemon = await store.BuildProjectionDaemonAsync();

// After deploying the fix
await daemon.ReplayParkedIdentityAsync("Trip", tenantId: null, tripId, token);

// Or accept the loss: the events that still fail are dead-lettered, the rest are applied
await daemon.DiscardParkedIdentityAsync("Trip", tenantId: null, tripId, token);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L119-L129' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_replay_or_discard_parked_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The same thing works from the command line with `dotnet run -- projections parked` (see
[Command Line Support](/events/async-daemon/operations#command-line-support)). To see parked identities in your
health checks, see [the parked identities health check](/events/async-daemon/healthchecks#parked-identities-healthcheck).

If the projection's aggregate has a [natural key](/events/natural-keys), the parked list shows it next to the stream id,
so you can find the aggregate by the key people actually know it by. `projections parked` has a "Natural Key" column,
and `ParkedIdentity.NaturalKey` is filled in when you read the list yourself:

<!-- snippet: sample_reading_the_natural_key_of_a_parked_identity -->
<a id='snippet-sample_reading_the_natural_key_of_a_parked_identity'></a>
```cs
var database = (IEventDatabase)theStore.Storage.Database;
var withKeys = await database.FetchParkedIdentitiesAsync(
    new ParkedIdentityQuery { ProjectionName = nameof(NaturalKeyLedger) },
    TestContext.Current.CancellationToken);

// The natural key the ledger was opened with, or null for a stream that never got one
withKeys.Single(x => x.IdentityText == keyed.ToString("D")).NaturalKey.ShouldBe("L-100");
withKeys.Single(x => x.IdentityText == neverKeyed.ToString("D")).NaturalKey.ShouldBeNull();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Parking/natural_keys_on_the_parked_identity_list.cs#L156-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_the_natural_key_of_a_parked_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The key is read from the aggregate's natural key table when the list is read; it isn't stored on the parked row. It's
blank (or null) when the aggregate has no natural key or the stream never got one. A replay or a discard still takes the
stream id.

A single-stream projection can always park. A multi-stream projection parks only when Marten can find one identity's
events again: group it with `IdentityFromStream<TEvent>()` or [`IdentityFromTag<TTag>()`](/events/projections/grouping-by-tags), or turn on its slice index with
`Options.UseSliceIndex()`, which keeps one `mt_slice_index_*` table per projection version. Anything else, including
event projections, flat table projections and composite projections, pauses instead. When the daemon starts, Marten logs
how each async projection finds one identity's events and whether it parks.

The rules, the guard rails, replaying and discarding, rebuilding one identity of a multi-stream projection and the
command line are all described in the JasperFx documentation for
[parking a failing projection identity](https://shared-libs.jasperfx.net/events/parked-identities).

To go back to skipping errors the way Marten 9 did, call `opts.RestoreV9Defaults()`, or set
`opts.Projections.Errors.ApplyErrors` and `opts.Projections.Errors.SerializationErrors` to `ProjectionErrorAction.Skip`.

::: tip
Skipping unknown event types is important for "blue/green" deployment of system changes where a new application version
introduces an entirely new event type.
:::

## Daemon Logging

The daemon logs through the standard .NET `ILogger` registered in your application's DI container. When a projection
shard starts and that projection can't park a failing identity, the daemon logs why, and that a failing event will
pause the shard instead.

By default in Marten 10, an event that fails in your projection code parks its identity rather than being skipped, and
the parked identity is recorded in the `mt_parked_identities` table along with the error. An event is only recorded in
the `DeadLetterEvent` storage (the `mt_doc_deadletterevent` table), with its exception, when it's actually dropped:
when you've configured the daemon to skip errors, or when you discard a parked identity and an event still fails. See
[Error Handling](#error-handling).
