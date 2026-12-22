using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

// Multi-stream events
public record CustomerOrderPlaced(Guid OrderId, string CustomerName, decimal Amount);
public record CustomerOrderCompleted(Guid OrderId, string CustomerName);

// Multi-stream aggregate keyed by customer name
public class CustomerOrderHistory
{
    public string Id { get; set; } = string.Empty;
    public int TotalOrders { get; set; }
    public decimal TotalSpent { get; set; }
}

public class CustomerOrderHistoryProjection
    : EfCoreMultiStreamProjection<CustomerOrderHistory, string, TestDbContext>
{
    public CustomerOrderHistoryProjection()
    {
        Identity<CustomerOrderPlaced>(e => e.CustomerName);
        Identity<CustomerOrderCompleted>(e => e.CustomerName);
    }

    public override CustomerOrderHistory? ApplyEvent(CustomerOrderHistory? snapshot,
        string identity, IEvent @event, TestDbContext dbContext)
    {
        snapshot ??= new CustomerOrderHistory { Id = identity };

        switch (@event.Data)
        {
            case CustomerOrderPlaced placed:
                snapshot.TotalOrders++;
                snapshot.TotalSpent += placed.Amount;
                break;
        }

        return snapshot;
    }
}

public class EfCoreMultiStreamProjectionLiveTests: IAsyncLifetime
{
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "efcore_ms_live";
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            opts.Projections.Add(new CustomerOrderHistoryProjection(), ProjectionLifecycle.Live);
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync();
    }

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return default;
    }

    [Fact]
    public async Task live_multi_stream_projection_does_not_persist_aggregate()
    {
        await using var session = _store.LightweightSession();

        var stream1 = Guid.NewGuid().ToString();
        session.Events.StartStream(stream1,
            new CustomerOrderPlaced(Guid.NewGuid(), "Dana", 70.00m));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Live multi-stream projections are not persisted
        var history = await session.LoadAsync<CustomerOrderHistory>("Dana", TestContext.Current.CancellationToken);
        history.ShouldBeNull();
    }

    [Fact]
    public async Task live_multi_stream_projection_can_store_events_without_error()
    {
        // Verify the store can be configured and events appended with Live lifecycle
        await using var session = _store.LightweightSession();

        var streamKey = Guid.NewGuid().ToString();
        session.Events.StartStream(streamKey,
            new CustomerOrderPlaced(Guid.NewGuid(), "Eve", 100.00m));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Events are stored successfully even with a Live multi-stream projection registered
        var events = await session.Events.FetchStreamAsync(streamKey, token: TestContext.Current.CancellationToken);
        events.ShouldNotBeEmpty();
    }
}
