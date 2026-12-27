---
description: "Write CQRS command handlers over event-sourced aggregates with Marten's FetchForWriting and optimistic concurrency."
---

# CQRS Command Handler Workflow for Capturing Events

::: tip
Definitely see the
Wolverine [Aggregate Handler Workflow](https://wolverinefx.net/guide/durability/marten/event-sourcing.html) for a low ceremony approach to CQRS "writes" that uses
the `FetchForWriting()` API under the covers that is introduced in this topic.
:::

::: tip
A command handler that takes an `IEventStream<T>` can be unit tested against a `StubEventStream<T>`
with no database at all — see [Unit Testing Event Handlers](/testing/unit-testing-event-handlers).
:::

So you're using Marten's event sourcing functionality within some kind architecture (CQRS maybe?) where your business logic needs to emit events modeling
business state changes based on external inputs (commands). These commands are most likely working on a single event stream at one time. Your business logic
will probably need to evaluate the incoming command against the current state of the event stream to either decide what events should be created, or to reject
the incoming command altogether if the system is not in the proper state for the command. And by the way, you probably also need to be concerned with concurrent access to the
business data represented by a single event stream.

## FetchForWriting <Badge type="tip" text="7.0" />

::: tip
This API is usable with aggregation projections that are running with an asynchronous lifecycle. This 
is key to create "zero downtime deployments" for projection changes.
:::

::: tip
The more recent [FetchLatest](/events/projections/read-aggregates) API is a lighter weight, read
only version of `FetchForWriting` that may be slightly more performant if all you care about
is getting the latest data. Do note that there are significant optimizations for using
`FetchForWriting`, then appending new events, saving the session, and using `FetchLatest` to get the current
state of the aggregate being updated.
:::

::: warning
`FetchForWriting()` is only possible with single stream aggregation projections, which includes the "self-aggregating"
snapshot feature. This API assumes that it's working with one stream, and directly accesses the stream table. Multi-stream
projections will not work with this feature.
:::

To that end, Marten has the `FetchForWriting()` operation for optimized command handling with Marten.

Let's say that you are building an order fulfillment system, so we're naturally going to model our domain as an `Order` aggregate:

<!-- snippet: sample_order_for_optimized_command_handling -->
<a id='snippet-sample_order_for_optimized_command_handling'></a>
```cs
public class Item
{
    public string Name { get; set; }
    public bool Ready { get; set; }
}

public class Order
{
    // This would be the stream id
    public Guid Id { get; set; }

    // This is important, by Marten convention this would
    // be the
    public long Version { get; set; }

    public Order(OrderCreated created)
    {
        foreach (var item in created.Items)
        {
            Items[item.Name] = item;
        }
    }

    public void Apply(IEvent<OrderShipped> shipped) => Shipped = shipped.Timestamp;
    public void Apply(ItemReady ready) => Items[ready.Name].Ready = true;

    public DateTimeOffset? Shipped { get; private set; }

    public Dictionary<string, Item> Items { get; set; } = new();

    public bool IsReadyToShip()
    {
        return Shipped == null && Items.Values.All(x => x.Ready);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L24-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_for_optimized_command_handling' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And with some events like these:

<!-- snippet: sample_order_events_for_optimized_command_handling -->
<a id='snippet-sample_order_events_for_optimized_command_handling'></a>
```cs
public record OrderShipped;
public record OrderCreated(Item[] Items);
public record OrderReady;

public record ItemReady(string Name);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L14-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_events_for_optimized_command_handling' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Let's jump right into the first sample with simple concurrency handling:

<!-- snippet: sample_fetch_for_writing_naive -->
<a id='snippet-sample_fetch_for_writing_naive'></a>
```cs
public async Task Handle1(MarkItemReady command, IDocumentSession session)
{
    // Fetch the current value of the Order aggregate
    var stream = await session
        .Events
        .FetchForWriting<Order>(command.OrderId);

    var order = stream.Aggregate;

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        // Mark that the this item is ready
        stream.AppendOne(new ItemReady(command.ItemName));
    }
    else
    {
        // Some crude validation
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    // If the order is ready to ship, also emit an OrderReady event
    if (order.IsReadyToShip())
    {
        stream.AppendOne(new OrderReady());
    }

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L71-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_for_writing_naive' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In this usage, `FetchForWriting<Order>()` is finding the current state of the stream based on the stream id we passed in. If the `Order` aggregate
is configured as:

1. `Live`, Marten is executing the live stream aggregation on the fly by loading all the events for this stream into memory and calculating
   the full `Order` state by applying each event in memory
2. `Inline`, Marten is loading the persisted `Order` document directly from the underlying database
3. `Async`, Marten is loading the persisted `Order` document, then applying any events the async daemon has not processed yet

Regardless of how Marten is loading or deriving the state of `Order`, it's also quietly fetching the current version of that `Order` stream
at the point that the aggregate was fetched. Stepping down inside the code, we're doing some crude validation of the current state of the
`Order` and potentially rejecting the entire command. Past that we're appending a new event for `ItemReady` and conditionally appending a
second event for `OrderReady` if every item within the `Order` is ready (for shipping I guess, this isn't really a fully formed domain model here).

After appending the events via the new `IEventStream.AppendOne()` (there's also an `AppendMany()` method), we're ready to save the new events with
the standard `IDocumentSession.SaveChangesAsync()` method call. At that point, if some other process has managed to commit changes to the same
`Order` stream between our handler calling `FetchForWriting()` and `IDocumentSession.SaveChangesAsync()`, the entire command will fail with a
`JasperFx.ConcurrencyException`.

### Inline Optimization <Badge type="tip" text="7.25" />

If you are using an `Inline` single stream projection for the aggregate being targeted by `FetchForWriting()`, Marten applies a performance optimization that this setting controls. It has been on by default since Marten 9:

<!-- snippet: sample_use_identity_map_for_inline_aggregates -->
<a id='snippet-sample_use_identity_map_for_inline_aggregates'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
    {
        opts.Connection("some connection string");

        // Force Marten to use the identity map for only the aggregate type
        // that is the targeted "T" in FetchForWriting<T>() when using
        // an Inline projection for the "T". Saves on Marten doing an extra
        // database fetch of the same data you already fetched from FetchForWriting()
        // when Marten needs to apply the Inline projection as part of SaveChangesAsync().
        // This is the default since Marten 9
        opts.Events.UseIdentityMapForAggregates = true;
    })
    // This is non-trivial performance optimization if you never
    // need identity map mechanics in your commands or query handlers
    .UseLightweightSessions();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/FetchForWriting/fetching_inline_aggregates_for_writing.cs#L861-L880' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_identity_map_for_inline_aggregates' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It's pretty involved, but the key takeaway is that _if_ you are using lightweight sessions for a performance optimization
-- which `AddMarten()` has injected by default since Marten 9 -- and _also_ using `FetchForWriting<T>()` with `Inline` projections, this optimizes your system to make fewer network round trips to the database and reuse the data
you already fetched when applying the `Inline` projection. **Marten 9 and 10 ship this flag at `true` by default** (see the [Marten 9 defaults section in the migration guide](../migration-guide.md#changed-defaults)) — the prior V8 default was `false`.

::: warning Aggregate mutations leak under `UseIdentityMapForAggregates = true`
This optimization assumes the **decider pattern**: your handler returns events, the inline projection rebuilds aggregate state from those events on save, and you do _not_ mutate fields on the `stream.Aggregate` instance returned by `FetchForWriting()`. The optimization works by stashing the fetched aggregate in the session's identity map and re-reading it from there when the inline projection applies the new events.

If your handler mutates the aggregate locally — e.g. Wolverine's `[AggregateHandler]` pattern that mutates fields to compute a response object before returning the events — those mutations sit in the identity-mapped reference and become the starting state for the inline projection's apply loop. The persisted snapshot ends up reflecting the mutation **plus** the events, so a field bumped by `aggregate.ACount++` immediately before `AppendOne(new AEvent())` is double-counted on next reload — and the persisted snapshot then diverges from the canonical `AggregateStreamAsync` rebuild. Tracked at [#4439](https://github.com/JasperFx/marten/issues/4439) and [#4509](https://github.com/JasperFx/marten/issues/4509). This is **by design**: the optimization treats the fetched aggregate as the inline projection's apply baseline, so mutating it in place is unsupported. Honor the decider pattern (return events, never mutate `stream.Aggregate`), or set the flag to `false`.

If your handlers self-mutate aggregates from `FetchForWriting()`, set `opts.Events.UseIdentityMapForAggregates = false;` so each save round-trips through the database and the in-memory mutation stays ephemeral.
:::

## FetchManyForWriting <Badge type="tip" text="9.45" />

`FetchForWriting()` handles one stream. When a command spans several — cancelling every reservation on an
order, settling a batch of ledgers — calling it in a loop costs one round trip per stream, and that cost grows
with the size of the batch rather than staying flat.

`FetchManyForWriting()` fetches all of them in **one** round trip:

<!-- snippet: sample_fetch_many_for_writing -->
<a id='snippet-sample_fetch_many_for_writing'></a>
```cs
public static async Task CancelAll(IDocumentSession session, IReadOnlyList<Guid> reservationIds)
{
    // One round trip for every stream, rather than one round trip each.
    var streams = await session.Events
        .FetchManyForWriting<Reservation>(reservationIds);

    // The handles come back in the order you asked for them, so you can
    // zip the result against your own ids.
    foreach (var stream in streams)
    {
        // A stream that does not exist yet is still a handle -- its
        // Aggregate is null and its version is 0.
        if (stream.Aggregate is { Cancelled: false })
        {
            stream.AppendOne(new ReservationCancelled());
        }
    }

    // Each handle kept its own starting version, so this still guards
    // every stream it appended to -- and no others.
    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/BatchReads.cs#L23-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_many_for_writing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

What it guarantees:

- **One handle per id, in the order you asked for them**, so you can zip the result against your own list.
- **A stream that does not exist yet still gets a handle**, with a `null` aggregate at version 0 — never a gap
  in the list. Appending to it starts the stream, exactly as `FetchForWriting()` does.
- **Each handle keeps its own starting version.** `SaveChangesAsync()` still guards every stream it appended
  to and no other, so one contended stream does not fail a sibling that nobody else touched.

A repeated id is rejected with an `ArgumentException` rather than handed back twice, because two handles on
one stream inside a single session would race each other's expected version.

::: warning
This is the non-exclusive form only. There is no `FetchManyForExclusiveWriting()`: an exclusive fetch takes a
row lock per stream, and taking several at once in an order the caller chooses is a deadlock waiting to
happen. Use `FetchForExclusiveWriting()` one stream at a time.
:::

::: tip
Marten implements this natively on top of its batch query. Other Critter Stack stores inherit a correct but
sequential default, so the behavior above is identical everywhere while the round-trip count is not.
:::

## Explicit Optimistic Concurrency

This time let's explicitly opt into optimistic concurrency checks by telling Marten what the expected starting
version of the stream should be in order for the command to be processed. In this usage, you're probably assuming that the command message was based on the starting state.

The ever so slightly version of the original handler is shown below:

<!-- snippet: sample_fetch_for_writing_explicit_optimistic_concurrency -->
<a id='snippet-sample_fetch_for_writing_explicit_optimistic_concurrency'></a>
```cs
public async Task Handle2(MarkItemReady command, IDocumentSession session)
{
    // Fetch the current value of the Order aggregate
    var stream = await session
        .Events

        // Explicitly tell Marten the exptected, starting version of the
        // event stream
        .FetchForWriting<Order>(command.OrderId, command.Version);

    var order = stream.Aggregate;

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        // Mark that the this item is ready
        stream.AppendOne(new ItemReady(command.ItemName));
    }
    else
    {
        // Some crude validation
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    // If the order is ready to ship, also emit an OrderReady event
    if (order.IsReadyToShip())
    {
        stream.AppendOne(new OrderReady());
    }

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L104-L138' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_for_writing_explicit_optimistic_concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In this case, Marten will throw a `ConcurrencyException` if the expected starting version being passed to `FetchForWriting()` has
been incremented by some other process before this command. The same expected version check will also be evaluated during the call to
`IDocumentSession.SaveChangesAsync()`.

## Exclusive Concurrency

The last flavor of concurrency is to leverage Postgresql's ability to do row level locking and wait to achieve an exclusive lock on the event stream. This might be applicable when the result of the command is just dependent upon the initial state of the `Order` aggregate. This usage is shown below:

<!-- snippet: sample_sample_fetch_for_writing_exclusive_lock -->
<a id='snippet-sample_sample_fetch_for_writing_exclusive_lock'></a>
```cs
public async Task Handle3(MarkItemReady command, IDocumentSession session)
{
    // Fetch the current value of the Order aggregate
    var stream = await session
        .Events

        // Explicitly tell Marten the exptected, starting version of the
        // event stream
        .FetchForExclusiveWriting<Order>(command.OrderId);

    var order = stream.Aggregate;

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        // Mark that the this item is ready
        stream.AppendOne(new ItemReady(command.ItemName));
    }
    else
    {
        // Some crude validation
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    // If the order is ready to ship, also emit an OrderReady event
    if (order.IsReadyToShip())
    {
        stream.AppendOne(new OrderReady());
    }

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L140-L174' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sample_fetch_for_writing_exclusive_lock' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Do note that the `FetchForExclusiveWriting()` command can time out if it is unable to achieve a lock in a timely manner. In this case, Marten will throw a `StreamLockedException`. The lock will be released when either `IDocumentSession.SaveChangesAsync()` is called with any pending changes or the `IDocumentSession` is disposed. Calling `IDocumentSession.SaveChangesAsync()` without pending changes will short circuit the transaction logic keeping the lock active.

## Enforcing Consistency Without Appending Events <Badge type="tip" text="8.x" />

In some command handling scenarios, your business logic may evaluate the current aggregate state and decide that no new events need to be emitted. By default, if no events are appended to the stream returned by `FetchForWriting()`, Marten will not perform any concurrency check when `SaveChangesAsync()` is called. This means that if another process has modified the stream between your fetch and save, you won't know about it.

If you need to guarantee that the stream has not been modified even when your handler doesn't emit events, you can set `AlwaysEnforceConsistency = true` on the stream:

```cs
public async Task Handle(ValidateOrder command, IDocumentSession session)
{
    var stream = await session
        .Events
        .FetchForWriting<Order>(command.OrderId);

    // Tell Marten to enforce the optimistic concurrency check
    // even if we don't append any events
    stream.AlwaysEnforceConsistency = true;

    var order = stream.Aggregate;

    // Business logic that may or may not produce events
    if (order.NeedsUpdate(command))
    {
        stream.AppendOne(new OrderUpdated(command.Data));
    }

    // If no events were appended, Marten will still verify that the
    // stream version hasn't changed since FetchForWriting() was called.
    // Throws ConcurrencyException if another process modified the stream.
    await session.SaveChangesAsync();
}
```

When `AlwaysEnforceConsistency` is `true`:

- **If events are appended**, Marten behaves exactly as before -- the normal optimistic concurrency check via `UpdateStreamVersion` is applied.
- **If no events are appended**, Marten issues an `AssertStreamVersion` check that reads the current stream version from the database and throws a `ConcurrencyException` if it doesn't match the version that was fetched.

This is useful in workflows where:

- A command handler conditionally emits events and you need to know if another process raced ahead
- You want to implement "read-then-validate" patterns where consistency of the read matters even without writes
- You're building saga or process manager patterns where skipping an event is a valid but concurrency-sensitive outcome

## WriteToAggregate

Lastly, there are several overloads of a method called `session.Events.WriteToAggregate()` that just puts some syntactic sugar
over the top of `FetchForWriting()` to simplify the entire workflow. Using that method, our handler versions above becomes:

<!-- snippet: sample_using_writetoaggregate -->
<a id='snippet-sample_using_writetoaggregate'></a>
```cs
public Task Handle4(MarkItemReady command, IDocumentSession session)
{
    return session.Events.WriteToAggregate<Order>(command.OrderId, command.Version, stream =>
    {
        var order = stream.Aggregate;

        if (order.Items.TryGetValue(command.ItemName, out var item))
        {
            // Mark that the this item is ready
            stream.AppendOne(new ItemReady(command.ItemName));
        }
        else
        {
            // Some crude validation
            throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
        }

        // If the order is ready to ship, also emit an OrderReady event
        if (order.IsReadyToShip())
        {
            stream.AppendOne(new OrderReady());
        }
    });
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L176-L203' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_writetoaggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`WriteToAggregate()` fetches the stream with `FetchForWriting()`, or with the expected version when you pass one, runs
your `Action<IEventStream<T>>` or `Func<IEventStream<T>, Task>`, and then calls `SaveChangesAsync()` on the session.
That commits everything pending in the session, not only the stream's events. If your lambda throws,
`SaveChangesAsync()` is not called.

### WriteExclusivelyToAggregate

`WriteExclusivelyToAggregate()` is the same sugar over `FetchForExclusiveWriting()`, for the
[exclusive concurrency](#exclusive-concurrency) style:

<!-- snippet: sample_write_exclusively_to_aggregate -->
<a id='snippet-sample_write_exclusively_to_aggregate'></a>
```cs
public static Task Handle(ApiDocsCloseTicket command, IDocumentSession session)
{
    // Takes a row lock on the stream, runs the lambda, then calls SaveChangesAsync()
    return session.Events.WriteExclusivelyToAggregate<ApiDocsTicket>(command.TicketId, stream =>
    {
        if (stream.Aggregate is { IsClosed: false })
        {
            stream.AppendOne(new ApiDocsTicketClosed(command.Resolution));
        }
    });
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/EventStoreApiDocsSamples.cs#L224-L238' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_write_exclusively_to_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It takes the lock on the stream before your lambda runs, and the `SaveChangesAsync()` it calls at the end releases it.
As described above, a `SaveChangesAsync()` with nothing to save keeps the lock until the session is disposed, so when
your lambda appends nothing, the lock lasts as long as the session. Like `FetchForExclusiveWriting()`, it throws a `StreamLockedException` when it cannot get the lock in time. There are
overloads for `Guid` and `string` stream identities, each taking either an `Action<IEventStream<T>>` or a
`Func<IEventStream<T>, Task>`. Unlike `WriteToAggregate()`, there is no overload with an expected version.

## Optimizing FetchForWriting with Inline Aggregates

If you are utilizing `FetchForWriting()` for your command handlers -- and you really, really should! -- and at least some of your aggregates are updated `Inline` as shown below:

<!-- snippet: sample_registering_order_as_inline -->
<a id='snippet-sample_registering_order_as_inline'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // The Order aggregate is updated Inline inside the
    // same transaction as the events being appended
    opts.Projections.Snapshot<Order>(SnapshotLifecycle.Inline);

    // An optimization for the inline aggregates used with
    // FetchForWriting(). This is the default since Marten 9
    opts.Projections.UseIdentityMapForAggregates = true;
})

// This is also a performance optimization in Marten to disable the
// identity map tracking overall in Marten sessions if you don't
// need that tracking at runtime
.UseLightweightSessions();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/OptimizedCommandHandling.cs#L210-L231' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_order_as_inline' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `UseIdentityMapForAggregates` flag shown above, which is on by default since Marten 9, can be a significant performance optimization. To be clear, this optimization mostly helps when you have the combination in a command handler that:

1. Uses `FetchForWriting` for an aggregate type
2. That aggregate type is updated or built through an `Inline` projection or snapshot

With this optimization, Marten will take steps to make sure that it uses the version of the aggregate document that was originally fetched by `FetchForWriting()` as the starting point for updating that aggregate in its `Inline` projection with the events that were appended by the command itself.

**This optimization will be harmful if you alter the loaded aggregate in any way between `FetchForWriting()` and `SaveChangesAsync()` by potentially making your projected data being saved be invalid.**
