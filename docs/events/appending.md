---
description: Append events to streams in Marten's event store. Covers starting streams, appending to existing streams, Rich vs Quick append modes, and optimistic concurrency.
---

# Appending Events

::: tip
For CQRS style command handlers that append events to an existing event stream, the Marten team very
strongly recommends the [FetchForWriting](/scenarios/command_handler_workflow) API. This API is used underneath
the Wolverine [Aggregate Handler Workflow](https://wolverinefx.net/guide/durability/marten/event-sourcing.html) that is probably the very simplest possible way to build command handlers
with Marten event sourcing today.
:::

With Marten, events are captured and appended to logical "streams" of events. Marten provides
methods to create a new stream with the initial events, append events to an existing stream, and
also to append events with some protection for concurrent access to single streams.

The event data is persisted to two tables:

1. `mt_events` -- stores the actual event data and some metadata that describes the event
1. `mt_streams` -- stores information about the current state of an event stream. There is a foreign key
   relationship from `mt_events` to `mt_streams`

Events can be captured by either starting a new stream or by appending events to an existing stream. In addition, Marten has some tricks up its sleeve for dealing
with concurrency issues that may result from multiple transactions trying to simultaneously append events to the same stream.

## "Rich" vs "Quick" Appends <Badge type="tip" text="7.25" />

::: tip
The default is `QuickWithServerTimestamps`. The "Quick" modes provide much better performance and scalability than "Rich".
:::

Before diving into starting new event streams or appending events to existing streams, just know that there are two different
modes of event appending you can use with Marten:

<!-- snippet: sample_configuring_event_append_mode -->
<a id='snippet-sample_configuring_event_append_mode'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
    {
        // "Rich" was the default behavior through Marten 8. As of Marten 9
        // the default is EventAppendMode.QuickWithServerTimestamps.
        opts.Events.AppendMode = EventAppendMode.Rich;

        // Lighter weight mode that should result in better
        // performance, but with a loss of available metadata
        // within inline projections
        opts.Events.AppendMode = EventAppendMode.Quick;
    })
    .UseNpgsqlDataSource();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/QuickAppend/Examples.cs#L13-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_event_append_mode' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The classic `Rich` mode will append events in a two step process where the local session will first determine all possible
metadata for the events about to be appended such that inline projections can use event versions and the global event sequence
numbers at the time that the inline projections are created. 

::: warning
If you are using `Inline` projections with the "Quick" mode, just be aware that you will not have access to the final
event sequence or stream version at the time the projections are built. Marten _is_ able to set the stream version into
a single stream projection document built `Inline`, but that's done on the server side. Just be warned.

The same caveat applies to pre-commit `IDocumentSessionListener.BeforeSaveChangesAsync` / `IChangeListener.BeforeCommitAsync` hooks: under `Quick` / `QuickWithServerTimestamps`, events surfaced via `session.PendingChanges.GetEvents()` from those hooks carry `Sequence = 0` and `Version = 0` because assignment happens server-side during the INSERT that runs _after_ the hook returns. Listeners that forward events to downstream consumers keyed on those values (e.g. Wolverine's `UseFastEventForwarding = true` path) need `EventAppendMode.Rich` on the relevant store. See the listener docs at [Diagnostics — Listening for Document Store Events](../diagnostics.md#listening-for-document-store-events) for the matching note.
:::

The `Quick` mode eschews version and sequence metadata in favor of performing the event append and stream creation
operations with minimal overhead. The improved performance comes at the cost of not having the `IEvent.Version` and `IEvent.Sequence`
information available at the time that inline projections are executed.

Under `Quick`, the `mt_quick_append_events` function stamps `mt_events.timestamp` with the database's `now()`. Before
10.7 it used `now() at time zone 'utc'`, which put the timestamp off by the session's UTC offset on a database or
connection whose `TimeZone` is not UTC: an hour early in Europe/Berlin in winter. The schema migration replaces the
function. `QuickWithServerTimestamps` sends the timestamps from the client and was never affected.

From initial load testing, the "Quick" mode appears to lead to a 40-50% time reduction Marten's process of appending
events. Your results will vary of course. Maybe more importantly, the "Quick" mode seems to make a large positive
in the functioning of the asynchronous projections and subscriptions by preventing the event "skipping" issue that
can happen with the "Rich" mode when a system becomes slow under heavy loads. Lastly, the Marten team believes that the
"Quick" mode can alleviate concurrency issues from trying to append events to the same stream without utilizing optimistic
or exclusive locking on the stream.

If using inline projections for a single stream (`SingleStreamProjection` or _snapshots_) and the `Quick` mode, the Marten team
highly recommends using the `IRevisioned` interface on your projected aggregate documents so that Marten can "move" the version
set by the database operations to the version of the projected documents loaded from the database later. Mapping a custom member
to the `Revision` metadata will work as well.

## Starting a new Stream

You can **optionally** start a new event stream against some kind of .Net type that marks the type of stream you're capturing.
Marten stores it as the stream's type, and uses it for [mandatory stream types](#mandatory-stream-types), the
[optimized projection rebuilds](/events/projections/rebuilding#optimized-projection-rebuilds) and to filter the events
an asynchronous projection loads.

As usual, our sample problem domain is the Lord of the Rings style "Quest." For now, you can either start a new stream and let Marten assign the Guid id for the stream:

<!-- snippet: sample_start_stream_with_guid_identifier -->
<a id='snippet-sample_start_stream_with_guid_identifier'></a>
```cs
public async Task start_stream_with_guid_stream_identifiers(IDocumentSession session)
{
    var joined = new MembersJoined { Members = new[] { "Rand", "Matt", "Perrin", "Thom" } };
    var departed = new MembersDeparted { Members = new[] { "Thom" } };

    // Let Marten assign a new Stream Id, and mark the stream with an aggregate type
    // 'Quest'
    var streamId1 = session.Events.StartStream<Quest>(joined, departed).Id;

    // Or pass the aggregate type in without generics
    var streamId2 = session.Events.StartStream(typeof(Quest), joined, departed);

    // Or instead, you tell Marten what the stream id should be
    var userDefinedStreamId = Guid.NewGuid();
    session.Events.StartStream<Quest>(userDefinedStreamId, joined, departed);

    // Or pass the aggregate type in without generics
    session.Events.StartStream(typeof(Quest), userDefinedStreamId, joined, departed);

    // Or forget about the aggregate type whatsoever
    var streamId4 = session.Events.StartStream(joined, departed);

    // Or start with a known stream id and no aggregate type
    session.Events.StartStream(userDefinedStreamId, joined, departed);

    // And persist the new stream of course
    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/StartStreamSamples.cs#L41-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_start_stream_with_guid_identifier' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For stream identity (strings vs. Guids), see [event store configuration](/events/configuration). On a store using
`StreamIdentity.AsString`, `StartStream(events)` and `StartStream<T>(events)` with no key generate one for you,
`Guid.NewGuid().ToString()`, and return it as the stream's `Key`.

Note that `StartStream` checks for an existing stream and throws `ExistingStreamIdCollisionException` if a matching stream already exists.
The remedy is in the exception message: `StartStream` needs a _new_ id, so to add events to a stream that may already exist, use
`Append()` (which starts the stream when it is missing) or `FetchForWriting()`, and make create commands idempotent on the stream id.

::: warning
Under [per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning) (`opts.Events.UseTenantPartitionedEvents = true`), a duplicate `StartStream`
also throws `ExistingStreamIdCollisionException` <Badge type="tip" text="10.6" /> <Badge type="warning" text="behavior change" />.
Before 10.6 it threw `EventStreamUnexpectedMaxEventIdException` there, because that path routes `StartStream` through the bulk
`mt_quick_append_events` function with an expected version of 0, so an id that already exists failed the version assertion
rather than the stream-insert uniqueness check. A `catch` for `EventStreamUnexpectedMaxEventIdException` (or `ConcurrencyException`)
written for a duplicate start under tenant partitioning now has to catch `ExistingStreamIdCollisionException`, as it already did
without partitioning ([#6394](https://github.com/JasperFx/marten/issues/6394)).

Note also that the same stream id under two _different_ tenants is not a collision at all — it is two independent streams in two
partitions.
:::

## Appending Events

::: tip
`Append()` will create a new stream for the stream id if it does not already exist at the time that `IDocumentSession.SaveChangesAsync()` is called.
:::

If you have an existing stream, you can later append additional events with `session.Events.Append()` as shown below:

<!-- snippet: sample_append-events -->
<a id='snippet-sample_append-events'></a>
```cs
var joined = new MembersJoined { Members = new[] { "Rand", "Matt", "Perrin", "Thom" } };
var departed = new MembersDeparted { Members = new[] { "Thom" } };

session.Events.Append(id, joined, departed);

await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/end_to_end_event_capture_and_fetching_the_stream.cs#L510-L519' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_append-events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### A collection is one event <Badge type="tip" text="10.8" />

`Append()` and `StartStream()` take their events as `params object[]`, so a collection passed among them, as in
`Append(id, first, theRest)` with `theRest` a `List<object>`, is stored as **one** event of type `List<object>` that no
projection ever applies. Marten logs a warning the first time it sees event data of a collection type. To refuse such
event data with an `ArgumentException` instead:

```csharp
opts.Events.RefuseCollectionsAsEventData = true;
```

A collection type you mean to store as an event is allowed either way once you register it with
`opts.Events.AddEventType<T>()`. To append several events from a collection, pass them one by one, or pass the
collection as an `IEnumerable<object>` to the overloads that take one.

## Mandatory Stream Types <Badge type="tip" text="7.30" /> {#mandatory-stream-types}

::: warning
Absolutely use this flag on new development work or when you want to take advantage of the optimized projection rebuilds
introduced in Marten 7.30, but be aware of the consequences outlined in this section. 
:::

The default behavior in Marten is to allow you to happily start event streams without a stream type marker (the "T" in `StartStream<T>()`),
but in some cases there are optimizations that Marten can do for performance if it can assume the stream type marker
is present in the database:

* The optimized single stream projection rebuilds
* Specifying event filtering on a projection running asynchronously where Marten cannot derive the event types itself --
  like you'd frequently encounter with projections using explicit code instead of the aggregation method conventions

To make the stream type markers mandatory, you can use this flag in the configuration:

<!-- snippet: sample_usemandatorystreamtypedeclaration -->
<a id='snippet-sample_usemandatorystreamtypedeclaration'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));

    // Force users to supply a stream type on StartStream, and disallow
    // appending events if the stream does not already exist, unless
    // the append itself declares the stream type
    opts.Events.UseMandatoryStreamTypeDeclaration = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/mandatory_stream_type_behavior.cs#L285-L298' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_usemandatorystreamtypedeclaration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This causes a couple side effects that **force stricter usage of Marten**:

1. Marten will throw a `StreamTypeMissingException` exception if you call a `StartStream()` overload that doesn't include the stream type
2. Marten will throw a `NonExistentStreamException` if you try to append events to a stream that does not already exist,
   unless the append declares the stream type (see below)

That second effect is the one that surprises people, because it is the **only** place where plain `Append()` is not
start-or-append. Everywhere else, `Append()` on an unknown stream id quietly starts the stream (see the tip under
[Appending Events](#appending-events) above); with `UseMandatoryStreamTypeDeclaration` turned on, a new stream has to
declare its type. `StartStream<T>()` declares it, and so does an `Append()` whose `StreamAction` carries an `AggregateType`
([#6325](https://github.com/JasperFx/marten/issues/6325)):

```cs
// The stream may not exist yet. Because the append declares its stream type,
// Marten starts the stream if it is missing, and the new mt_streams row records
// the Order type exactly as StartStream<Order>() would. If the stream already
// exists, this is an ordinary append.
var action = session.Events.Append(orderId, new OrderPlaced(...));
action.AggregateType = typeof(Order);

await session.SaveChangesAsync();
```

This is what Wolverine's `Storage.AppendEvents<T>()` side effect does. An `Append()` with no aggregate type that would
start a stream is still refused when the session is saved, with a `NonExistentStreamException` whose message says that the
stream does not exist and that `UseMandatoryStreamTypeDeclaration` requires `StartStream<T>()` or a declared aggregate type.
Nothing from that session is written.

`AppendOptimistic()` and `AppendExclusive()` throw `NonExistentStreamException` for a missing
stream regardless of this setting, and whether or not a type is declared — they read the stream's current version before
appending, so there has to be one, and they look only within the session's tenant. Only their message names them.

## Appending with an Expected Version

`session.Events.Append(streamId, expectedVersion, events)` appends events with an optimistic concurrency check:
`expectedVersion` is the version the stream should be at _after_ these events are appended. It works in every
`EventAppendMode`, including the default `QuickWithServerTimestamps` and `Quick`.

Under the Quick modes the append goes through the `mt_quick_append_events` function, which checks the stream's current
version before it writes anything ([#4765](https://github.com/JasperFx/marten/issues/4765)):

* If the stream does not exist yet and `expectedVersion` equals the number of events being appended, the function
  creates the `mt_streams` row and appends the events, just like a plain `Append()`.
* Otherwise, if the stream's current version is not `expectedVersion` minus the number of events, the save throws
  `EventStreamUnexpectedMaxEventIdException`, a `JasperFx.ConcurrencyException`, before any event sequence number is
  drawn. That includes a stream that does not exist when `expectedVersion` says it should already have events.

::: tip
**Strongly recommended:** use [`FetchForWriting`](/scenarios/command_handler_workflow) instead of
hand-rolling `Append(streamId, expectedVersion, events)`. `FetchForWriting` gives you the current state of the
aggregate along with the same optimistic concurrency guard, and works in every append mode. The
`Append(..., expectedVersion, ...)` overload is preserved for backward compatibility, but new code
should reach for `FetchForWriting`.
:::

## Optimistic Versioned Append

::: tip
This may not be very effective as it only helps you detect changes between calling `AppendOptimistic()`
and `SaveChangesAsync()`.
:::

You can also use the `AppendOptimistic()` method to do optimistic concurrency with the event
stream version with an automatic stream version lookup like this:

<!-- snippet: sample_append_optimistic_event -->
<a id='snippet-sample_append_optimistic_event'></a>
```cs
public async Task append_optimistic(IDocumentSession session, Guid streamId, object[] events)
{
    // This is doing data access, so it's an async method
    await session.Events.AppendOptimistic(streamId, events);

    // Assume that there is other work happening right here...

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/StartStreamSamples.cs#L76-L88' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_append_optimistic_event' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Concurrent Appends to One Stream

Under Quick append, the `mt_quick_append_events` function locks the stream's `mt_streams` row
(`for no key update`) when it reads the stream version, before it draws any event sequence numbers.
Concurrent appends to one stream, and `FetchForExclusiveWriting()` of that stream, wait their turn on that one lock.

An append that carries an expected stream version (`FetchForWriting()`, `AppendOptimistic()`, `StartStream()` with
a version) and had to wait sees the winner's version and throws the concurrency exception _before_ any sequence
number is drawn, so it leaves no gap in `mt_events.seq_id`. A plain `Append()` that had to wait goes in after the
append ahead of it.

Before Marten 10 the function read the version without a lock, so concurrent optimistic appends could both pass the
check, and the loser left a permanent sequence gap that an async daemon projection had to wait out. The lock was only
taken at the end, which could also deadlock ([#6066](https://github.com/JasperFx/marten/issues/6066)).

`UseExclusiveLockOnConcurrentAppends` still works and takes `for update` instead of `for no key update`:

```cs
opts.Events.UseExclusiveLockOnConcurrentAppends = true;
```

There is little reason left to turn it on. Measurements of the locked version read under contention, from when it
was opt-in, are in `src/EventAppenderPerfTester/Results.md`.

A save that appends to more than one stream first locks all of those streams' `mt_streams` rows in one statement, in
stream id order, before any append runs ([#6083](https://github.com/JasperFx/marten/issues/6083)). Two sessions that
append to the same streams in a different order then wait for each other instead of deadlocking. The events are still
appended, and get their sequence numbers, in the order the session appended them. `FetchForExclusiveWriting()` is
different: it takes each stream's lock when you call it, so a session that exclusively fetches several streams should
fetch them in a stable order.

## Serialized Access to the Stream

The `AppendExclusive()` method will actually reserve a database lock on the stream itself until the
`IDocumentSession` is saved or disposed. That usage is shown below:

<!-- snippet: sample_append_exclusive_events -->
<a id='snippet-sample_append_exclusive_events'></a>
```cs
public async Task append_exclusive(IDocumentSession session, Guid streamId)
{
    // You *could* pass in events here too, but doing this establishes a transaction
    // lock on the stream.
    await session.Events.AppendExclusive(streamId);

    var events = determineNewEvents(streamId);

    // The next call can just be Append()
    session.Events.Append(streamId, events);

    // This will commit the unit of work and release the
    // lock on the event stream
    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/StartStreamSamples.cs#L90-L108' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_append_exclusive_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This usage will in effect serialize access to a single event stream.

If another session holds the stream's lock and the command times out waiting for it, `AppendExclusive()` throws
`JasperFx.Events.StreamLockedException`. In Marten 10 that type derives from `JasperFx.ConcurrencyException`, so a
`catch (ConcurrencyException)` handles a lock timeout along with the other concurrency failures.

## Saving Again After a Failed SaveChangesAsync

When `SaveChangesAsync()` throws, the session keeps its pending streams and the operations you queued yourself, so you
can call `SaveChangesAsync()` again on the same session. The failed save takes back everything it derived from the
pending streams (the event inserts, the tag rows, the DCB consistency check and the inline projection writes), and the
next save derives them again. Each event is stored once, in every append mode.

The second save checks the same things the first one did. An append with an expected version fails again unless you
fetch the stream for writing again first, and a DCB boundary that moved fails again with `DcbConcurrencyException`.
The surest retry is still a new session that reads, decides and saves again, which is what a Wolverine message retry
does.

## Tombstone Events

It's an imperfect world, and sometimes transactions involving Marten events will fail in process. That historically caused issues with Marten's asynchronous projection support when there were "gaps"
in the event store sequence due to failed transactions. To avoid that, Marten writes "tombstone" events: it tries to insert placeholder rows in the events table with the
event sequence numbers that failed in a Marten transaction. This is done strictly to improve the functioning of the [async daemon](/events/async-daemon/) that looks for gaps in the event sequence to "know" how
far it's safe to process asynchronous projections. If you see event rows in your database of type "tombstone", it's representative of failed transactions (maybe from optimistic concurrency violations,
transient network issues, timeouts, etc.).

Tombstones are written in the background, after the failed `SaveChangesAsync()` has already thrown, so they can
appear in the events table a moment later rather than by the time your code sees the exception. They fill sequence
numbers the failed transaction drew, so they cannot land until that transaction has ended. That matters if you pass
Marten your own transaction through `SessionOptions.ForTransaction()`: Marten does not roll that transaction back for
you, and the tombstones are retried until you have.

Where this is not _yet_ formal support in Marten's API surface for deleting "tombstone" events, it is 
perfectly safe to delete tombstone events from your database:

* At any time if you do not use any asynchronous projections and do not use the async daemon at runtime
* Where the `seq_id` column value is less than the "high water mark" of the async daemon. You can find the "high water mark"
  value from the `mt_event_progression` table or through this API call:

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
