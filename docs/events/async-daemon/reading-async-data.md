---
description: "Wait for asynchronous Marten projections to catch up, or for your own events, before you read their documents."
---

# Reading Async Projection Data

## Querying for Non Stale Data

There are some potential benefits to running projections asynchronously, namely:

* Avoiding concurrent updates to aggregated documents so that the results are accurate, especially when the aggregation is "multi-stream"
* Putting the work of building aggregates into a background process so you don't take the performance "hit" of doing that work during requests from a client

All that being said, using asynchronous projections means you're going into the realm of [eventual consistency](https://en.wikipedia.org/wiki/Eventual_consistency), and sometimes
that's really inconvenient when your users or clients expect up to date information about the projected aggregate data. 

Not to worry though, because Marten will allow you to "wait" for an asynchronous projection to catch up so that you
can query the latest information as all the events captured at the time of the query are processed through the asynchronous
projection like so:

<!-- snippet: sample_using_query_for_non_stale_data -->
<a id='snippet-sample_using_query_for_non_stale_data'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));
    opts.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
}).AddAsyncDaemon(DaemonMode.HotCold);

using var host = builder.Build();
await host.StartAsync();

// DocumentStore() is an extension method in Marten just
// as a convenience method for test automation
await using var session = host.DocumentStore().LightweightSession();

// This query operation will first "wait" for the asynchronous projection building the
// Trip aggregate document to catch up to at least the highest event sequence number assigned
// at the time this method is called
var latest = await session.QueryForNonStaleData<Trip>(5.Seconds())
    .OrderByDescending(x => x.Started)
    .Take(10)
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Aggregation/querying_with_non_stale_data.cs#L143-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_query_for_non_stale_data' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Do note that this can time out if the projection just can't catch up to the latest event sequence in time. You may need to
be both cautious with using this in general, and also cautious especially with the timeout setting. 

### Returning stale data instead of throwing on timeout

By default `QueryForNonStaleData` throws a `TimeoutException` if the asynchronous projection cannot catch up
to the event store high water mark within the supplied timeout. In some scenarios — for example when a gap in
the event sequence (left by a failed append) makes the high water mark effectively unreachable — that would
make *every* call throw, even though the projection has perfectly usable, slightly stale data already
materialized. If you would rather serve the latest available data than fail the request, use the overload that
takes a `NonStaleDataTimeoutMode`:

<!-- snippet: sample_async_daemon_return_stale_data_on_timeout -->
<a id='snippet-sample_async_daemon_return_stale_data_on_timeout'></a>
```cs
// Wait up to 5 seconds for the projection to catch up, but if it cannot,
// return the latest available (possibly stale) data instead of throwing.
var latest = await session
    .QueryForNonStaleData<Trip>(5.Seconds(), NonStaleDataTimeoutMode.ReturnStaleData)
    .OrderByDescending(x => x.Started)
    .Take(10)
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/async_daemon_documentation_samples.cs#L162-L172' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_async_daemon_return_stale_data_on_timeout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`NonStaleDataTimeoutMode.ThrowException` is the default and matches the behavior of the single-argument
`QueryForNonStaleData<T>(timeout)` overload, so existing usages are unaffected. Choose
`NonStaleDataTimeoutMode.ReturnStaleData` only when serving slightly stale data is preferable to a failed query.

## Reading Your Own Writes <Badge type="tip" text="10.0" /> {#reading-your-own-writes}

`QueryForNonStaleData` waits for the highest event sequence in the store at the time of the call. On a busy
system that includes everybody else's events, so a request waits for work it doesn't care about. And a timeout
there is an exception, even though your write went through just fine.

If what you want is to read back what you just wrote, wait for your own events instead. After
`SaveChangesAsync()`, `session.LastAppendedPosition` tells you where that commit's events are, and
`IDocumentStore.WaitForProjectionsAsync()` waits for the named asynchronous projections to get that far:

<!-- snippet: sample_read_your_writes -->
<a id='snippet-sample_read_your_writes'></a>
```cs
await using var session = store.LightweightSession();
session.Events.StartStream(Guid.NewGuid(), new RywCounted(false));
await session.SaveChangesAsync();

// Where this commit's events are: database, tenant and sequence
var position = session.LastAppendedPosition!;

var result = await store.WaitForProjectionsAsync(position, [typeof(RywTally)], 5.Seconds());
if (result.Reached)
{
    var tally = await session.LoadAsync<RywTally>("tally");
}
else
{
    // Timed out, or the projection is paused or rebuilding. The write succeeded either way,
    // and result.Shards says how far each shard got
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/read_your_writes.cs#L114-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_your_writes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Some things to know:

* The result is a value, not an exception. `Reached` means the projections have your events. `TimedOut` means they
  don't yet, and `Shards` tells you how far each one got. Return a 202, read anyway, or fall back to a live
  aggregation. That's your call.
* A projection that is paused or being rebuilt returns right away with `Paused` or `Rebuilding` instead of making
  you sit through the timeout. Another node sees a pause only with
  [extended progression tracking](/events/async-daemon/monitoring#extended-progression-tracking) turned on, and a rebuild is only visible on
  the node running it.
* The wait polls `mt_event_progression`, so it works on any node, whether or not that node runs the daemon.
* Pass the projection classes, the documents they write, or the projection names. Asking about something that
  isn't an asynchronous projection is an `ArgumentException`. An inline projection is already current when
  `SaveChangesAsync()` returns.
* The position is the database, the tenant and the sequence. With `UseTenantPartitionedEvents` every tenant has its
  own sequence, and with a database per tenant every database has its own, and the wait reads the matching
  progression rows.
* A [gap in the event sequence](/events/async-daemon/high-water-mark#sequence-gaps-and-the-high-water-mark) below your events holds the wait until the
  daemon's gap detection skips it, and the daemon's polling interval is the floor on how fast any of this can be.

The position is small and serializes as JSON. It also has a compact text form if you want to hand it to the next
request in a header:

<!-- snippet: sample_event_store_position_as_header -->
<a id='snippet-sample_event_store_position_as_header'></a>
```cs
var position = new EventStorePosition("main", "tenant-a", 1234);

// "main/tenant-a/1234", safe to put in a header
var header = position.ToString();

var back = EventStorePosition.Parse(header);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/read_your_writes.cs#L183-L192' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_event_store_position_as_header' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
