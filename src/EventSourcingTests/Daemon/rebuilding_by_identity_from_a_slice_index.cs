using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Daemon;

public record InvoiceLineBooked(Guid InvoiceId, decimal Amount);

public class InvoiceTotal
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
}

#region sample_rebuild_strategy_by_identity_from_a_slice_index
public partial class InvoiceTotalProjection: MultiStreamProjection<InvoiceTotal, Guid>
{
    public InvoiceTotalProjection()
    {
        // Marten can't turn this around and ask for the events of one invoice...
        Identity<InvoiceLineBooked>(x => x.InvoiceId);

        // ...so record which invoices every event went to, and keep all of it...
        Options.UseSliceIndex(SliceIndexRetention.Full);

        // ...and rebuild this projection one invoice at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
    }

    public void Apply(InvoiceLineBooked e, InvoiceTotal invoice) => invoice.Amount += e.Amount;
}
#endregion

/// <summary>
/// jasperfx#1571. <c>RebuildByIdentityFromSliceIndexCompliance</c> covers the rebuild; this is the example of the docs, on a
/// store with events from before the index.
/// </summary>
public class rebuilding_by_identity_from_a_slice_index: OneOffConfigurationsContext
{
    [Fact]
    public async Task the_first_rebuild_records_the_history_and_the_second_goes_by_identity()
    {
        var invoice = Guid.NewGuid();
        StoreOptions(_ => { });
        await appendAsync(new InvoiceLineBooked(invoice, 10), new InvoiceLineBooked(Guid.NewGuid(), 1));

        // The projection is new, and its events are not
        var token = TestContext.Current.CancellationToken;
        await using var store = SeparateStore(opts =>
            opts.Projections.Add(new InvoiceTotalProjection(), ProjectionLifecycle.Async));
        using var daemon = await store.BuildProjectionDaemonAsync();

        await daemon.RebuildProjectionAsync<InvoiceTotalProjection>(token);
        (await amountAsync(store, invoice)).ShouldBe(10);

        await daemon.RebuildProjectionAsync<InvoiceTotalProjection>(token);
        (await amountAsync(store, invoice)).ShouldBe(10);
        var status = await store.Storage.Database.As<MartenDatabase>()
            .ReadRebuildByIdentityStatusAsync(store.Options.Projections.AllShards().Single().Name, token);
        status.ShouldNotBeNull("the second rebuild went by sequence").Total.ShouldBe(2);
    }

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        foreach (var e in events) session.Events.StartStream(Guid.NewGuid(), e);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<decimal?> amountAsync(IDocumentStore store, Guid invoice)
    {
        await using var session = store.QuerySession();
        return (await session.LoadAsync<InvoiceTotal>(invoice, TestContext.Current.CancellationToken))?.Amount;
    }
}
