using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

public class OrderAggregate: EfCoreSingleStreamProjection<Order, Guid, TestDbContext>
{
    public override Order ApplyEvent(Order snapshot, Guid identity, IEvent @event,
        TestDbContext dbContext, IQuerySession session)
    {
        switch (@event.Data)
        {
            case OrderPlaced placed:
                // Also write an OrderSummary side effect through the DbContext
                dbContext.OrderSummaries.Add(new OrderSummary
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    ItemCount = placed.Items,
                    Status = "Placed"
                });
                return new Order
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    ItemCount = placed.Items
                };

            case OrderShipped:
                if (snapshot != null)
                {
                    snapshot.IsShipped = true;
                }
                return snapshot;

            case OrderCancelled:
                if (snapshot != null)
                {
                    snapshot.IsCancelled = true;
                }
                return snapshot;
        }

        return snapshot;
    }
}

public class EfCoreSingleStreamProjectionLiveTests: IAsyncLifetime
{
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "efcore_ss_live";
            opts.Projections.Add(new OrderAggregate(), ProjectionLifecycle.Live);
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync();
    }

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return default;
    }

    [Fact]
    public async Task live_aggregation_does_not_persist_aggregate()
    {
        var orderId = Guid.NewGuid();
        await using var session = _store.LightweightSession();
        session.Events.StartStream(orderId,
            new OrderPlaced(orderId, "Heidi", 90.00m, 4));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Live aggregation rebuilds on the fly
        var order = await session.Events.AggregateStreamAsync<Order>(orderId, token: TestContext.Current.CancellationToken);
        order.ShouldNotBeNull();

        // But the aggregate is NOT stored in the document table
        var loaded = await session.LoadAsync<Order>(orderId, TestContext.Current.CancellationToken);
        loaded.ShouldBeNull();
    }
}
