using System;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

#region sample_natural_key_aggregate_types

public record OrderNumber(string Value);

public record InvoiceNumber(string Value);

public class OrderAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public OrderNumber OrderNum { get; set; }

    public decimal TotalAmount { get; set; }
    public string CustomerName { get; set; }
    public bool IsComplete { get; set; }

    [NaturalKeySource]
    public void Apply(OrderCreated e)
    {
        OrderNum = e.OrderNumber;
        CustomerName = e.CustomerName;
    }

    public void Apply(OrderItemAdded e)
    {
        TotalAmount += e.Price;
    }

    [NaturalKeySource]
    public void Apply(OrderNumberChanged e)
    {
        OrderNum = e.NewOrderNumber;
    }

    public void Apply(OrderCompleted e)
    {
        IsComplete = true;
    }
}

public class OrderAggregateAsString
{
    public string Id { get; set; }

    [NaturalKey]
    public OrderNumber OrderNum { get; set; }

    public decimal TotalAmount { get; set; }
    public string CustomerName { get; set; }

    [NaturalKeySource]
    public void Apply(OrderCreated e)
    {
        OrderNum = e.OrderNumber;
        CustomerName = e.CustomerName;
    }

    public void Apply(OrderItemAdded e)
    {
        TotalAmount += e.Price;
    }

    [NaturalKeySource]
    public void Apply(OrderNumberChanged e)
    {
        OrderNum = e.NewOrderNumber;
    }
}

public class InvoiceAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public InvoiceNumber InvoiceCode { get; set; }

    public decimal Amount { get; set; }

    [NaturalKeySource]
    public void Apply(InvoiceCreated e)
    {
        InvoiceCode = e.Code;
        Amount = e.Amount;
    }
}

public record OrderCreated(OrderNumber OrderNumber, string CustomerName);
public record OrderItemAdded(string ItemName, decimal Price);
public record OrderNumberChanged(OrderNumber NewOrderNumber);
public record OrderCompleted;
public record InvoiceCreated(InvoiceNumber Code, decimal Amount);

#endregion

// marten#6412 / jasperfx#1562: what NaturalKeyCompliance covers outright is gone from here, the live, append, exclusive,
// string-identity and wrapped-key facts with JasperFx 3.43. Of what stays, fetch_for_writing_existing_stream_by_natural_key
// and fetch_latest_by_natural_key hold docs samples; fetch_for_writing_with_expected_version_by_natural_key calls the plain
// overload and asserts the versions, where the shared fact uses the (key, expectedVersion) overload; the others have no
// exact shared counterpart.
public class fetching_by_natural_key: OneOffConfigurationsContext
{
    #region Guid Stream Identity + Inline Lifecycle

    [Fact]
    public async Task fetch_for_writing_new_stream_by_natural_key_returns_null_aggregate()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var orderNumber = new OrderNumber("ORD-999");

        var stream = await theSession.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);

        stream.Aggregate.ShouldBeNull();
        stream.CurrentVersion.ShouldBe(0);
    }

    [Fact]
    public async Task fetch_for_writing_existing_stream_by_natural_key()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var orderNumber = new OrderNumber("ORD-001");
        var streamId = Guid.NewGuid();

        theSession.Events.StartStream<OrderAggregate>(streamId,
            new OrderCreated(orderNumber, "Alice"),
            new OrderItemAdded("Widget", 9.99m));
        await theSession.SaveChangesAsync();

        #region sample_marten_fetch_for_writing_by_natural_key
        // FetchForWriting by the business identifier instead of stream id
        var stream = await theSession.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);

        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.OrderNum.ShouldBe(orderNumber);

        // Append new events through the stream
        stream.AppendOne(new OrderItemAdded("Gadget", 19.99m));
        await theSession.SaveChangesAsync();
        #endregion
    }

    [Fact]
    public async Task fetch_latest_by_natural_key()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var orderNumber = new OrderNumber("ORD-003");
        var streamId = Guid.NewGuid();

        theSession.Events.StartStream<OrderAggregate>(streamId,
            new OrderCreated(orderNumber, "Charlie"),
            new OrderItemAdded("Thingamajig", 15.00m));
        await theSession.SaveChangesAsync();

        #region sample_marten_fetch_latest_by_natural_key
        // Read-only access by natural key
        var aggregate = await theSession.Events.FetchLatest<OrderAggregate, OrderNumber>(orderNumber);
        #endregion

        aggregate.ShouldNotBeNull();
        aggregate.OrderNum.ShouldBe(orderNumber);
        aggregate.CustomerName.ShouldBe("Charlie");
        aggregate.TotalAmount.ShouldBe(15.00m);
    }

    [Fact]
    public async Task null_natural_key_value_is_silently_skipped()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var streamId = Guid.NewGuid();

        // OrderCreated with a null OrderNumber - the extractor will return null
        // and the natural key projection should skip creating a mapping
        theSession.Events.StartStream<OrderAggregate>(streamId,
            new OrderCreated(null, "Frank"));
        await theSession.SaveChangesAsync();

        // Appending events with non-null key afterwards should work
        var orderNumber = new OrderNumber("ORD-LATE");
        theSession.Events.Append(streamId, new OrderNumberChanged(orderNumber));
        await theSession.SaveChangesAsync();

        var stream = await theSession.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);
        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.CustomerName.ShouldBe("Frank");
    }

    #endregion

    #region Concurrency

    [Fact]
    public async Task fetch_for_writing_with_expected_version_by_natural_key()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var orderNumber = new OrderNumber("ORD-VER-001");
        var streamId = Guid.NewGuid();

        theSession.Events.StartStream<OrderAggregate>(streamId,
            new OrderCreated(orderNumber, "Karen"),
            new OrderItemAdded("Bolt", 1.50m));
        await theSession.SaveChangesAsync();

        // First fetch - version should be 2
        var stream = await theSession.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);
        stream.CurrentVersion.ShouldBe(2);

        // Append more events
        stream.AppendOne(new OrderItemAdded("Nut", 0.75m));
        await theSession.SaveChangesAsync();

        // Second fetch - version should now be 3
        using var session2 = theStore.LightweightSession();
        var stream2 = await session2.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);
        stream2.CurrentVersion.ShouldBe(3);
        stream2.Aggregate.TotalAmount.ShouldBe(2.25m);
    }

    [Fact]
    public async Task concurrent_fetches_by_natural_key_with_optimistic_concurrency()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<OrderAggregate>(SnapshotLifecycle.Inline);
        });

        var orderNumber = new OrderNumber("ORD-CONC-001");
        var streamId = Guid.NewGuid();

        theSession.Events.StartStream<OrderAggregate>(streamId,
            new OrderCreated(orderNumber, "Leo"));
        await theSession.SaveChangesAsync();

        // Session 1 fetches for writing
        await using var session1 = theStore.LightweightSession();
        var stream1 = await session1.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);
        stream1.AppendOne(new OrderItemAdded("Washer", 0.25m));

        // Session 2 fetches for writing (same stream, same version)
        await using var session2 = theStore.LightweightSession();
        var stream2 = await session2.Events.FetchForWriting<OrderAggregate, OrderNumber>(orderNumber);
        stream2.AppendOne(new OrderItemAdded("Screw", 0.10m));

        // First save succeeds
        await session1.SaveChangesAsync();

        // Second save should throw a concurrency exception because the version has moved
        await Should.ThrowAsync<ConcurrencyException>(async () =>
        {
            await session2.SaveChangesAsync();
        });
    }

    #endregion

    [Fact]
    public async Task natural_key_source_on_projection_class_with_string_streams()
    {
        StoreOptions(opts =>
        {
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            opts.Projections.Add<BookListingProjection>(ProjectionLifecycle.Inline);
        });

        theSession.Events.StartStream<BookListing>("SHELF-1",
            new BookAcquired(new Isbn("978-0-13-468599-1"), "O'Reilly", 2019, "Kernighan", "Unix"));
        await theSession.SaveChangesAsync();

        var latest = await theSession.Events.FetchLatest<BookListing, Isbn>(new Isbn("978-0-13-468599-1"));

        latest.ShouldNotBeNull();
        latest.Author.ShouldBe("Kernighan");
    }
}


public sealed class BookListing
{
    public required string Id { get; init; }

    [NaturalKey]
    public required Isbn Isbn { get; set; }
    public required string Publisher { get; set; }
    public required int Year { get; set; }
    public required string Author { get; set; }
    public required string Title { get; set; }
}


public readonly record struct Isbn(string Value);

public sealed partial class BookListingProjection : SingleStreamProjection<BookListing, string>
{
    [NaturalKeySource]
    public static BookListing Create(BookAcquired data, IEvent e) =>
        new()
        {
            Id = e.StreamKey!,
            Isbn = data.Isbn,
            Publisher = data.Publisher,
            Year = data.Year,
            Author = data.Author,
            Title = data.Title
        };

    [NaturalKeySource]
    public static BookListing Create(IEvent<BookTransferred> @event) =>
        new()
        {
            Id = @event.StreamKey!,
            Isbn = @event.Data.Isbn,
            Publisher = @event.Data.Publisher,
            Year = @event.Data.Year,
            Author = @event.Data.Author,
            Title = @event.Data.Title
        };

    [NaturalKeySource]
    public static void Apply(BookListing current, IEvent<BookAcquired> @event)
    {
        current.Isbn = @event.Data.Isbn;
        current.Publisher = @event.Data.Publisher;
        current.Year = @event.Data.Year;
        current.Author = @event.Data.Author;
        current.Title = @event.Data.Title;
    }
}

public record BookTransferred(Isbn Isbn, string Publisher, int Year, string Author, string Title);

public record BookAcquired(Isbn Isbn, string Publisher, int Year, string Author, string Title);
