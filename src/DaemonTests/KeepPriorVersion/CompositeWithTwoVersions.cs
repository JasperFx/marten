using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Services;
using Shouldly;

namespace DaemonTests.KeepPriorVersion;

public record OrderPlaced(string Customer, int Amount);

public record OrderChanged(int Amount);

public record OrderAnnounced(Guid Order, int Amount, string By);

/// <summary>
///     Reference data that no projection writes
/// </summary>
public class Region
{
    public string Id { get; set; }
    public string Name { get; set; }
}

public class Order
{
    public Guid Id { get; set; }
    public string Customer { get; set; }
    public int Amount { get; set; }
    public string By { get; set; }
}

public class OrderDetail
{
    public Guid Id { get; set; }
    public string Customer { get; set; }
    public int Amount { get; set; }
    public string Region { get; set; }

    // What wrote this, and what wrote the document of the stage before that this was made from
    public string By { get; set; }
    public string OrderBy { get; set; }
    public string LoadedOrderBy { get; set; }
}

public class CustomerTotal
{
    public string Id { get; set; }
    public Dictionary<Guid, int> Orders { get; set; } = new();
    public string By { get; set; }
    public string DetailBy { get; set; }
}

public partial class OrderProjection: SingleStreamProjection<Order, Guid>
{
    private readonly string _release;

    public OrderProjection(string release) => _release = release;

    public override Order Evolve(Order snapshot, Guid id, IEvent e)
    {
        snapshot ??= new Order { Id = id };
        switch (e.Data)
        {
            case OrderPlaced placed:
                snapshot.Customer = placed.Customer;
                snapshot.Amount = placed.Amount;
                break;
            case OrderChanged changed:
                snapshot.Amount = changed.Amount;
                break;
        }

        snapshot.By = _release;
        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Order> slice)
    {
        slice.PublishMessage(new OrderAnnounced(slice.Snapshot!.Id, slice.Snapshot.Amount, _release));
        return ValueTask.CompletedTask;
    }
}

public partial class OrderDetailProjection: MultiStreamProjection<OrderDetail, Guid>
{
    private readonly string _release;

    public OrderDetailProjection(string release)
    {
        _release = release;
        Identity<Updated<Order>>(x => x.Entity.Id);
    }

    public override async Task EnrichEventsAsync(SliceGroup<OrderDetail, Guid> group, IQuerySession querySession,
        CancellationToken cancellation)
    {
        var orders = group.Slices.SelectMany(x => x.Events()).Select(x => x.Data).OfType<Updated<Order>>()
            .Select(x => x.Entity).ToArray();

        // Written by an earlier batch, so this is about the table that the session reads
        var before = await querySession.LoadManyAsync<Order>(cancellation, orders.Select(x => x.Id).ToArray());
        var regions = await querySession.LoadManyAsync<Region>(cancellation, orders.Select(x => x.Customer).Distinct().ToArray());

        foreach (var slice in group.Slices)
        {
            if (before.FirstOrDefault(x => x.Id == slice.Id) is { } order) slice.Reference(new Loaded(order.By));
            var customer = orders.FirstOrDefault(x => x.Id == slice.Id)?.Customer;
            if (regions.FirstOrDefault(x => x.Id == customer) is { } region) slice.Reference(region);
        }
    }

    public record Loaded(string By);

    public override (OrderDetail, ActionType) DetermineAction(OrderDetail snapshot, Guid identity,
        IReadOnlyList<IEvent> events)
    {
        snapshot ??= new OrderDetail { Id = identity };
        foreach (var order in events.Select(x => x.Data).OfType<Updated<Order>>().Select(x => x.Entity))
        {
            snapshot.Customer = order.Customer;
            snapshot.Amount = order.Amount;
            snapshot.OrderBy = order.By;
        }

        if (events.TryFindReference<Loaded>(out var loaded)) snapshot.LoadedOrderBy = loaded.By;
        if (events.TryFindReference<Region>(out var region)) snapshot.Region = region.Name;
        snapshot.By = _release;
        return (snapshot, ActionType.Store);
    }
}

public partial class CustomerTotalProjection: MultiStreamProjection<CustomerTotal, string>
{
    private readonly string _release;

    public CustomerTotalProjection(string release)
    {
        _release = release;
        Identity<Updated<OrderDetail>>(x => x.Entity.Customer);
    }

    public override (CustomerTotal, ActionType) DetermineAction(CustomerTotal snapshot, string identity,
        IReadOnlyList<IEvent> events)
    {
        snapshot ??= new CustomerTotal { Id = identity };
        foreach (var detail in events.AllReferenced<OrderDetail>())
        {
            snapshot.Orders[detail.Id] = detail.Amount;
            snapshot.DetailBy = detail.By;
        }

        snapshot.By = _release;
        return (snapshot, ActionType.Store);
    }
}

/// <summary>
///     marten#6420: a composite of three stages, in which every document says what it was made from
/// </summary>
public abstract class CompositeContext: KeepPriorVersionContext
{
    protected static void Orders(StoreOptions opts, string release, uint version,
        Action<CompositeProjection> configure = null)
    {
        opts.Projections.CompositeProjectionFor("Orders", p =>
        {
            p.Version = version;
            p.Add(new OrderProjection(release));
            p.Add(new OrderDetailProjection(release), 2);
            p.Add(new CustomerTotalProjection(release), 3);
            configure?.Invoke(p);
        });
    }

    /// <summary>
    ///     The next release, once nothing runs the one before it any more
    /// </summary>
    protected async Task Replace(Action<StoreOptions> configure)
    {
        await theStore.DisposeAsync();
        NextRelease(configure);
    }

    /// <summary>
    ///     This release has no version before the one it keeps, and the ones that did are gone
    /// </summary>
    protected async Task NothingRunsTheOneBefore(uint version)
    {
        await CatchUp();
        (await theStore.Advanced.ProjectionRollouts.FetchStateAsync("Orders", version)).ShouldBe(ProjectionRolloutState.Retired);
    }

    protected async Task Place(Guid order, string customer, int amount, string tenant = null)
    {
        await using var session = tenant == null ? theStore.LightweightSession() : theStore.LightweightSession(tenant);
        session.Events.StartStream(order, new OrderPlaced(customer, amount));
        await session.SaveChangesAsync();
    }

    protected async Task<(Order Order, OrderDetail Detail, CustomerTotal Total)> Read(Guid order, string customer,
        string tenant = null, params ProjectionVersionSelector[] versions)
    {
        var options = Reading(versions);
        if (tenant != null) options.TenantId = tenant;
        await using var session = theStore.QuerySession(options);
        return (await session.LoadAsync<Order>(order), await session.LoadAsync<OrderDetail>(order),
            await session.LoadAsync<CustomerTotal>(customer));
    }

    protected static readonly ProjectionVersionSelector NewOrders = ProjectionVersionSelector.New("Orders");

    protected Task<string[]> Progress() => List(
        $"select name || '=' || last_seq_id from {SchemaName}.mt_event_progression where name not like 'HighWater%' order by 1");
}
