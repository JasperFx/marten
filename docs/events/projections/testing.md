---
description: "Test Marten projections with unit tests and with integration tests that run the async daemon."
---

# Testing Projections

So you're using Marten, you've embraced event sourcing and projections, and now you'd like to write some tests against your
projection code. By and large, I think the Marten team would recommend to use integration ("social") testing as much as possible
and test your projection code through Marten itself so you can feel confident that your projection code will work correctly
in production.

For the moment, consider this single stream projection that builds up a simplistic `Invoice` document from a stream of 
related events:

<!-- snippet: sample_simplistic_invoice_projection -->
<a id='snippet-sample_simplistic_invoice_projection'></a>
```cs
public record InvoiceCreated(string Description, decimal Amount);

public record InvoiceApproved;
public record InvoiceCancelled;
public record InvoicePaid;
public record InvoiceRejected;

public class Invoice
{
    public Invoice()
    {
    }

    public static Invoice Create(IEvent<InvoiceCreated> created)
    {
        return new Invoice
        {
            Amount = created.Data.Amount,
            Description = created.Data.Description,

            // Capture the timestamp from the event
            // metadata captured by Marten
            Created = created.Timestamp,
            Status = InvoiceStatus.Created
        };
    }

    public long Version { get; set; }

    public decimal Amount { get; set; }
    public string Description { get; set; }
    public Guid Id { get; set; }
    public DateTimeOffset Created { get; set; }
    public InvoiceStatus Status { get; set; }

    public void Apply(InvoiceCancelled _) => Status = InvoiceStatus.Cancelled;
    public void Apply(InvoiceRejected _) => Status = InvoiceStatus.Rejected;
    public void Apply(InvoicePaid _) => Status = InvoiceStatus.Paid;
    public void Apply(InvoiceApproved _) => Status = InvoiceStatus.Approved;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L29-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simplistic_invoice_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Live Aggregation

You can test single stream projections of any lifecycle through the `AggregateStreamAsync()` behavior as shown below:

<!-- snippet: sample_testing_live_projection -->
<a id='snippet-sample_testing_live_projection'></a>
```cs
[Fact]
public async Task test_live_aggregation()
{
    using var store = DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = "incidents";
    });

    var invoiceId = Guid.NewGuid();

    // Pump in events
    using (var session = store.LightweightSession())
    {

        session.Events.StartStream<Invoice>(invoiceId, new InvoiceCreated("Blue Shoes", 112.24m));
        await session.SaveChangesAsync();

        session.Events.Append(invoiceId,new InvoiceApproved());
        session.Events.Append(invoiceId,new InvoicePaid());
        await session.SaveChangesAsync();
    }

    await using var query = store.QuerySession();

    var invoice = await query.Events.AggregateStreamAsync<Invoice>(invoiceId);
    invoice.Description.ShouldBe("Blue Shoes");
    invoice.Status.ShouldBe(InvoiceStatus.Paid);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L81-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_live_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Inline Aggregation

For projections that are running with an `Inline` lifecycle, you can test any projection by pumping in events, then
loading the newly persisted documents from the database like so:

<!-- snippet: sample_testing_inline_aggregation -->
<a id='snippet-sample_testing_inline_aggregation'></a>
```cs
[Fact]
public async Task test_inline_aggregation()
{
    using var store = DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = "incidents";

        // Notice that the "snapshot" is running inline
        opts.Projections.Snapshot<Invoice>(SnapshotLifecycle.Inline);
    });

    var invoiceId = Guid.NewGuid();

    // Pump in events
    using (var session = store.LightweightSession())
    {

        session.Events.StartStream<Invoice>(invoiceId, new InvoiceCreated("Blue Shoes", 112.24m));
        await session.SaveChangesAsync();

        session.Events.Append(invoiceId,new InvoiceApproved());
        session.Events.Append(invoiceId,new InvoicePaid());
        await session.SaveChangesAsync();
    }

    await using var query = store.QuerySession();

    // Load the document that was "projected" from the events above
    // and immediately persisted to the document store
    var invoice = await query.LoadAsync<Invoice>(invoiceId);

    // Run assertions
    invoice.Description.ShouldBe("Blue Shoes");
    invoice.Status.ShouldBe(InvoiceStatus.Paid);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L116-L155' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_inline_aggregation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Async Projections

For asynchronous projections of any kind, we have a little more complicated situation. We can still pump in events through
Marten as normal to establish the inputs to our test (the "arrange" part of the arrange/act/assert cycle). The challenge with asynchronous
projections is to "know" when the asynchronous daemon running in the 
background has progressed past the events so that it's accurate to check the expected outcome by loading persisted documents
from the database. 

A simple, but potentially expensive approach would be to use the async daemon to rebuild a projection after appending the events
so you "know" the test assertions are running after the daemon has caught up. Here's an example of that approach:

<!-- snippet: sample_simple_test_of_async_aggregation -->
<a id='snippet-sample_simple_test_of_async_aggregation'></a>
```cs
[Fact]
public async Task test_async_aggregation()
{
    // By building the Marten store this way, there is **no** projection daemon running
    // yet.
    using var store = DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = "incidents";

        // Notice that the "snapshot" is running asynchronously
        opts.Projections.Snapshot<Invoice>(SnapshotLifecycle.Async);
    });

    await store.Advanced.Clean.DeleteAllEventDataAsync();
    await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Invoice));

    var invoiceId = Guid.NewGuid();

    // Pump in events
    using (var session = store.LightweightSession())
    {
        session.Events.StartStream<Invoice>(invoiceId, new InvoiceCreated("Blue Shoes", 112.24m));
        await session.SaveChangesAsync();

        session.Events.Append(invoiceId,new InvoiceApproved());
        session.Events.Append(invoiceId,new InvoicePaid());
        await session.SaveChangesAsync();
    }

    // Here I'm going to completely rewind the async projections, then
    // rebuild from 0 to the very end of the event store so we know
    // we got our new stream from up above completely processed
    using var daemon = await store.BuildProjectionDaemonAsync();
    await daemon.RebuildProjectionAsync<Invoice>(CancellationToken.None);

    // NOW, we should expect reliable results by just loading the already
    // persisted documents built by rebuilding the projection
    await using var query = store.QuerySession();

    // Load the document that was "projected" from the events above
    // and immediately persisted to the document store
    var invoice = await query.LoadAsync<Invoice>(invoiceId);

    // Run assertions
    invoice.Description.ShouldBe("Blue Shoes");
    invoice.Status.ShouldBe(InvoiceStatus.Paid);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L157-L208' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_test_of_async_aggregation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The approach above is pretty simple, but it definitely works against your ability to parallelize tests by rewinding the
existing projection. It would also become slower over time as you accumulate more and more events and `Invoice` data from
prior runs, which is why the sample starts by cleaning off the event data and the `Invoice` documents with
`DeleteAllEventDataAsync()` and `DeleteDocumentsByTypeAsync()`.

::: tip
With multi-tenancy through separate databases, `WaitForNonStaleProjectionDataAsync(timeout)` waits on every database
the store knows about, one after another ([#4366](https://github.com/JasperFx/marten/issues/4366)). To wait on just one
of them, use the overload that takes a tenant id or database name.
:::

Or starting with Marten 7.5, you can just use an already running async daemon, but force the test harness to "wait" for
the asynchronous daemon to completely catch up to the latest event captured for all projections with the `WaitForNonStaleProjectionDataAsync(timeout)` API. Using that approach
gives us this test:

<!-- snippet: sample_using_wait_for_non_stale_data -->
<a id='snippet-sample_using_wait_for_non_stale_data'></a>
```cs
[Fact]
public async Task test_async_aggregation_with_wait_for()
{
    // In your tests, you would most likely use the IHost for your
    // application as it is normally built
    using var host = await Host.CreateDefaultBuilder()
        .ConfigureServices(services =>
        {
            services.AddMarten(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = "incidents";

                    // Notice that the "snapshot" is running asynchronously
                    opts.Projections.Snapshot<Invoice>(SnapshotLifecycle.Async);
                })

                // Build the schema before anything else touches it. Otherwise the daemon starting up and
                // the first SaveChangesAsync below both apply it, and on a busy database one of them can
                // give up waiting for the other
                .ApplyAllDatabaseChangesOnStartup()

                // Using Solo in tests will help it start up a little quicker
                .AddAsyncDaemon(DaemonMode.Solo);
        }).StartAsync();

    var store = host.Services.GetRequiredService<IDocumentStore>();

    var invoiceId = Guid.NewGuid();

    // Pump in events
    using (var session = store.LightweightSession())
    {
        session.Events.StartStream<Invoice>(invoiceId, new InvoiceCreated("Blue Shoes", 112.24m));
        await session.SaveChangesAsync();

        session.Events.Append(invoiceId,new InvoiceApproved());
        session.Events.Append(invoiceId,new InvoicePaid());
        await session.SaveChangesAsync();
    }

    // Now, this is going to pause here in this thread until the async daemon
    // running in our IHost is completely caught up to at least the point of the
    // last event captured at the point this method was called
    await store.WaitForNonStaleProjectionDataAsync(5.Seconds());

    // NOW, we should expect reliable results by just loading the already
    // persisted documents built by rebuilding the projection
    await using var query = store.QuerySession();

    // Load the document that was "projected" from the events above
    // and immediately persisted to the document store
    var invoice = await query.LoadAsync<Invoice>(invoiceId);

    // Run assertions
    invoice.Description.ShouldBe("Blue Shoes");
    invoice.Status.ShouldBe(InvoiceStatus.Paid);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L210-L271' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_wait_for_non_stale_data' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the version above, we can just be using a shared `IHost` and the async daemon already running continuously, pump in 
new events, then force the test harness to "wait" for the underlying async daemon to be completely caught up before proceeding
to test the expected documents persisted in the database by the projection. 

### Waiting for the Daemon to Catch Up <Badge type="tip" text="7.0" /> {#testing-async-projections}

::: tip
This method works by polling the progress tables in the database, so it's usable regardless of where or how you've started
up the async daemon in your code.
:::

Asynchronous projections can be a little rough to test because of the timing issues (is the daemon finished with my new events yet?).
To that end, Marten introduced an extension method called `IDocumentStore.WaitForNonStaleProjectionDataAsync()` to help your tests "wait" until any asynchronous
projections are caught up to the latest events posted at the time of the call.

You can see the usage below from one of the Marten tests where we use that method to just wait until the running projection
daemon has caught up:

<!-- snippet: sample_using_waitfornonstaleprojectiondataasync -->
<a id='snippet-sample_using_waitfornonstaleprojectiondataasync'></a>
```cs
[Fact]
public async Task run_simultaneously()
{
    StoreOptions(x => x.Projections.Add(new DistanceProjection(), ProjectionLifecycle.Async));

    NumberOfStreams = 10;

    var agent = await StartDaemon();

    // This method publishes a random number of events
    await PublishSingleThreaded();

    // Wait for all projections to reach the highest event sequence point
    // as of the time this method is called
    await theStore.WaitForNonStaleProjectionDataAsync(15.Seconds());

    await CheckExpectedResults();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/EventProjections/event_projections_end_to_end.cs#L27-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_waitfornonstaleprojectiondataasync' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The basic idea in your tests is to:

1. Start the async daemon running continuously
1. Set up your desired system state by appending events as the test input
1. Call the `WaitForNonStaleProjectionDataAsync()` method **before** checking the expected outcomes of the test

There is also another overload to wait for just one tenant database in the case of using a database per tenant. The default
overload **will wait for the daemon of all known databases to catch up to the latest sequence.**

#### Accessing the daemon from IHost:

If you're integration testing with the `IHost` (e.g. using Alba) object, you can access the daemon and wait for non stale data like this:

<!-- snippet: sample_accessing_daemon_from_ihost -->
<a id='snippet-sample_accessing_daemon_from_ihost'></a>
```cs
[Fact]
public async Task run_simultaneously()
{
    var host = await StartDaemonInHotColdMode(x =>
        x.Projections.Add(new DistanceProjection(), ProjectionLifecycle.Async));

    NumberOfStreams = 10;

    // This method publishes a random number of events
    await PublishSingleThreaded();

    // Wait for all projections to reach the highest event sequence point
    // as of the time this method is called
    await host.WaitForNonStaleProjectionDataAsync(15.Seconds());

    await CheckExpectedResults();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/EventProjections/event_projections_end_to_end_ihost.cs#L25-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_accessing_daemon_from_ihost' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Scripted Scenarios with EventProjectionScenario

For a more declarative way to test a projection end to end, Marten has a built-in scenario runner on
`IDocumentStore.Advanced` that scripts a sequence of event appends and document assertions, then executes
the whole sequence for you:

<!-- snippet: sample_using_event_projection_scenario -->
<a id='snippet-sample_using_event_projection_scenario'></a>
```cs
[Fact]
public async Task happy_path_test_with_inline_projection()
{
    StoreOptions(opts =>
    {
        opts.Projections.Add(new UserProjection(), ProjectionLifecycle.Inline);
    });

    await theStore.Advanced.EventProjectionScenario(scenario =>
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        scenario.Append(Guid.NewGuid(), new CreateUser {UserId = id1, UserName = "Kareem"});
        scenario.Append(Guid.NewGuid(), new CreateUser {UserId = id2, UserName = "Magic"});
        scenario.Append(Guid.NewGuid(), new CreateUser {UserId = id3, UserName = "James"});

        scenario.DocumentShouldExist<User>(id1);
        scenario.DocumentShouldExist<User>(id2);
        scenario.DocumentShouldExist<User>(id3, user => user.UserName.ShouldBe("James"));

        scenario.Append(Guid.NewGuid(), new DeleteUser {UserId = id2});

        scenario.DocumentShouldExist<User>(id1);
        scenario.DocumentShouldNotExist<User>(id2);
        scenario.DocumentShouldExist<User>(id3);

    }, TestContext.Current.CancellationToken);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/EventProjections/event_projection_scenario_tests.cs#L18-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_event_projection_scenario' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The scenario works with any projection lifecycle. If the store has any asynchronous projections registered, the
scenario quietly spins up a projection daemon, waits for it to catch up after each batch of appended events, and
shuts it down afterward — your test code looks identical either way.

A few things to know about how a scenario executes:

- The `Append()` / `StartStream()` / `AppendEvents()` calls **queue** work — nothing touches the database until the
  scenario executes. The `StartStream()` overloads that generate their own stream id return that `Guid` so you can
  capture it for later assertions.
- Consecutive appends are batched into a single commit; the pending work is saved whenever the next step is an
  assertion, and once more at the end of the scenario.
- Assertion steps run against a query session after the projected data is up to date. `DocumentShouldExist<T>()`
  and `DocumentShouldNotExist<T>()` cover the common cases, and `AssertAgainstProjectedData()` is the general
  purpose hook for anything else.
- If an *action* step fails, the scenario stops immediately — the remaining steps would be running against a state
  nobody intended. Failed *assertions* accumulate instead, and everything is reported at the end in a single
  `ProjectionScenarioException` that lists each step and what went wrong. Assertion failures inside the aggregate
  are typed as `ProjectionScenarioAssertionException` so tooling can tell them apart from infrastructure failures.

::: warning
By default the scenario **deletes all event data plus the storage for every registered projection** before it runs,
so each scenario starts from a clean slate. Only use this feature against a test database! To run a scenario on top
of existing data instead, set `scenario.DeleteExistingData = false`.
:::

The scenario object exposes a few knobs:

```cs
await theStore.Advanced.EventProjectionScenario(scenario =>
{
    // Keep any existing event/projection data (the default is to wipe it)
    scenario.DeleteExistingData = false;

    // Apply the whole scenario to one tenant when using multi-tenancy
    scenario.TenantId = "tenant1";

    // Maximum time to wait for async projections to catch up
    // after each batch of events. The default is 30 seconds
    scenario.Timeout = 5.Seconds();

    // ... queue up appends and assertions
});
```

## What about System Time?!?

::: info
See Andrew Lock's blog post [Avoiding flaky tests with TimeProvider and ITimer](https://andrewlock.net/exploring-the-dotnet-8-preview-avoiding-flaky-tests-with-timeprovider-and-itimer/) for more information on using `TimeProvider` in tests
:::

In the example projection, I've been capturing the timestamp in the `Invoice` document from the Marten event metadata:

<!-- snippet: sample_using_event_metadata_in_invoice -->
<a id='snippet-sample_using_event_metadata_in_invoice'></a>
```cs
public static Invoice Create(IEvent<InvoiceCreated> created)
{
    return new Invoice
    {
        Amount = created.Data.Amount,
        Description = created.Data.Description,

        // Capture the timestamp from the event
        // metadata captured by Marten
        Created = created.Timestamp,
        Status = InvoiceStatus.Created
    };
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L44-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_event_metadata_in_invoice' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

But of course, if that timestamp has some meaning later on and you have any kind of business rules that may need to key
off that time, it's very helpful to be able to control the timestamps that Marten is assigning to create predictable
automated tests. As of Marten 7.5, Marten uses the newer .NET [TimeProvider](https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider?view=net-8.0) behind the scenes, and you can replace it in 
testing like so:

<!-- snippet: sample_using_fake_time_provider -->
<a id='snippet-sample_using_fake_time_provider'></a>
```cs
[Fact]
public async Task test_async_aggregation_with_wait_for_and_fake_time_provider()
{
    // Hang on to this for later!!!
    var eventsTimeProvider = new FakeTimeProvider();

    // In your tests, you would most likely use the IHost for your
    // application as it is normally built
    using var host = await Host.CreateDefaultBuilder()
        .ConfigureServices(services =>
        {
            services.AddMarten(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = "incidents";

                    // Notice that the "snapshot" is running asynchronously
                    opts.Projections.Snapshot<Invoice>(SnapshotLifecycle.Async);

                    opts.Events.TimeProvider = eventsTimeProvider;
                })

                // Build the schema before anything else touches it. Otherwise the daemon starting up and
                // the first SaveChangesAsync below both apply it, and on a busy database one of them can
                // give up waiting for the other
                .ApplyAllDatabaseChangesOnStartup()

                // Using Solo in tests will help it start up a little quicker
                .AddAsyncDaemon(DaemonMode.Solo);
        }).StartAsync();

    var store = host.Services.GetRequiredService<IDocumentStore>();

    var invoiceId = Guid.NewGuid();

    // Pump in events
    using (var session = store.LightweightSession())
    {
        session.Events.StartStream<Invoice>(invoiceId, new InvoiceCreated("Blue Shoes", 112.24m));
        await session.SaveChangesAsync();

        session.Events.Append(invoiceId,new InvoiceApproved());
        session.Events.Append(invoiceId,new InvoicePaid());
        await session.SaveChangesAsync();
    }

    // Now, this is going to pause here in this thread until the async daemon
    // running in our IHost is completely caught up to at least the point of the
    // last event captured at the point this method was called
    await store.WaitForNonStaleProjectionDataAsync(5.Seconds());

    // NOW, we should expect reliable results by just loading the already
    // persisted documents built by rebuilding the projection
    await using var query = store.QuerySession();

    // Load the document that was "projected" from the events above
    // and immediately persisted to the document store
    var invoice = await query.LoadAsync<Invoice>(invoiceId);

    // Run assertions, and we'll use the faked timestamp
    // from our time provider
    invoice.Created.ShouldBe(eventsTimeProvider.Start);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/testing_projections.cs#L274-L340' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_fake_time_provider' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the sample above, I used the `FakeTimeProvider` from the Microsoft.Extensions.TimeProvider.Testing Nuget package.

## Testing Tips for Integration Tests

### Solo Daemon Mode <Badge type="tip" text="8.8" />

When running integration tests against an application that uses `DaemonMode.HotCold`, the leader election can cause slow test startup and advisory lock contention. Use `MartenDaemonModeIsSolo()` to
override the daemon mode for faster, more reliable tests:

```cs
Host = await AlbaHost.For<Program>(b =>
{
    b.ConfigureServices((context, services) =>
    {
        // Override production daemon settings for testing
        services.MartenDaemonModeIsSolo();
    });
});
```

This configures the async daemon in Solo mode regardless of the production configuration,
eliminating lock contention when tests rapidly start and stop the host.

If the application registered its own daemon with `AddAsyncDaemon()`, that daemon keeps running at host
start, now in Solo mode, so an `AddAsyncDaemon(DaemonMode.HotCold)` production setting becomes Solo under
test. If the application never called `AddAsyncDaemon()`, nothing starts on its own: the helper registers
an explicit coordinator, and the test drives the daemon by hand through
`IProjectionCoordinator.DaemonForMainDatabase()` or `DaemonForDatabase()`.

<!-- JEREMY: #6200 fixed in 10.0. Before it, calling MartenDaemonModeIsSolo() after AddAsyncDaemon() left the host with no running daemon. Reword or drop this paragraph as you see fit. -->

### Resetting State Between Tests

For test suites that share a database, use `ResetAllMartenDataAsync()` to cleanly reset
state between test runs. This method:

1. Disables all asynchronous projections and subscriptions
2. Resets the data store to baseline (wipes event and document data)
3. Restarts all async projections and subscriptions from the new baseline

```cs
public async Task InitializeAsync()
{
    await Host.ResetAllMartenDataAsync();
}
```

This is much more reliable than manually deleting data, as it ensures the async daemon
restarts cleanly from a known state.

For more details on these testing patterns, see the blog post
[Faster & More Reliable Integration Testing Against Marten Projections](https://jeremydmiller.com/2025/08/19/faster-more-reliable-integration-testing-against-marten-projections-or-subscriptions/).
