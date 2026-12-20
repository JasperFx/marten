#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Projections.MultiStreamProjections;

public readonly record struct SalesDay(DateOnly Value);

public record OrderPlacedOn(SalesDay Day, decimal Amount);

public class DailyOrderTotal
{
    public SalesDay Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }

    public void Apply(OrderPlacedOn e)
    {
        Amount += e.Amount;
        Orders++;
    }
}

public partial class DailyOrderTotalProjection: MultiStreamProjection<DailyOrderTotal, SalesDay>
{
    public DailyOrderTotalProjection()
    {
        Identity<OrderPlacedOn>(x => x.Day);
    }
}

public class RawDailyOrderTotal
{
    public DateOnly Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }

    public void Apply(OrderPlacedOn e)
    {
        Amount += e.Amount;
        Orders++;
    }
}

public partial class RawDailyOrderTotalProjection: MultiStreamProjection<RawDailyOrderTotal, DateOnly>
{
    public RawDailyOrderTotalProjection()
    {
        Identity<OrderPlacedOn>(x => x.Day.Value);
    }
}

/// <summary>
/// #6341. A multi-stream projection keyed by a strong-typed day, <c>SalesDay(DateOnly)</c>: one read model per day.
/// </summary>
/// <remarks>
/// <c>one_document_per_raw_day</c> keys the same read model by the raw <see cref="DateOnly" />, which needs
/// JasperFx 3.32.1: before jasperfx#1458, <c>EventSlice&lt;TDoc, DateOnly&gt;</c>'s static constructor treated DateOnly
/// as a wrapper type and threw.
/// </remarks>
public class date_only_projection_identity: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task one_document_per_day(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts => opts.Projections.Add<DailyOrderTotalProjection>(lifecycle));

        var monday = new SalesDay(new DateOnly(2026, 12, 21));
        var tuesday = new SalesDay(monday.Value.AddDays(1));
        theSession.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(monday, 10m), new OrderPlacedOn(tuesday, 5m));
        theSession.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(monday, 2.5m));
        await theSession.SaveChangesAsync();

        if (lifecycle == ProjectionLifecycle.Async)
        {
            using var daemon = await theStore.BuildProjectionDaemonAsync();
            await daemon.RebuildProjectionAsync<DailyOrderTotalProjection>(TimeSpan.FromSeconds(30), default);
        }

        await using var query = theStore.QuerySession();
        var mondayTotal = (await query.LoadAsync<DailyOrderTotal>(monday)).ShouldNotBeNull();
        mondayTotal.Amount.ShouldBe(12.5m);
        mondayTotal.Orders.ShouldBe(2);

        (await query.Query<DailyOrderTotal>().OrderBy(x => x.Id).Select(x => x.Orders).ToListAsync())
            .ShouldBe([2, 1]);
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task one_document_per_raw_day(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts => opts.Projections.Add<RawDailyOrderTotalProjection>(lifecycle));

        var monday = new DateOnly(2026, 12, 21);
        var tuesday = monday.AddDays(1);
        theSession.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(new SalesDay(monday), 10m),
            new OrderPlacedOn(new SalesDay(tuesday), 5m));
        theSession.Events.StartStream(Guid.NewGuid(), new OrderPlacedOn(new SalesDay(monday), 2.5m));
        await theSession.SaveChangesAsync();

        if (lifecycle == ProjectionLifecycle.Async)
        {
            using var daemon = await theStore.BuildProjectionDaemonAsync();
            await daemon.RebuildProjectionAsync<RawDailyOrderTotalProjection>(TimeSpan.FromSeconds(30), default);
        }

        await using var query = theStore.QuerySession();
        var mondayTotal = (await query.LoadAsync<RawDailyOrderTotal>(monday)).ShouldNotBeNull();
        mondayTotal.Amount.ShouldBe(12.5m);
        mondayTotal.Orders.ShouldBe(2);

        (await query.Query<RawDailyOrderTotal>().OrderBy(x => x.Id).Select(x => x.Orders).ToListAsync())
            .ShouldBe([2, 1]);
    }
}
