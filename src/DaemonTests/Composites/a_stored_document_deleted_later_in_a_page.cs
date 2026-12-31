using System;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

/// <summary>
/// The document of an earlier stage was stored by an earlier page. It is deleted in a page that also has other events of
/// the later document.
/// </summary>
public class a_stored_document_deleted_later_in_a_page: OneOffConfigurationsContext
{
    private readonly Guid _parcel = Guid.NewGuid();

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_parcel, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("scan and voided, a page each", null)]
    [InlineData("scan, voided, one page", null)]
    [InlineData("voided, scan, one page", "Boston")]
    public async Task the_later_document_depends_on_the_order_of_the_events_only(string order, string? depot)
    {
        StoreOptions(opts => opts.Projections.CompositeProjectionFor("Parcels", x =>
        {
            x.Add<ParcelProjection>();
            x.Add<ParcelDetailsProjection>(2);
        }));
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(new ParcelRegistered("Main Street 1"), new ParcelScanned("Austin"));
        await daemon.WaitForNonStaleData(30.Seconds());

        // One commit each, and the daemon is stopped, so it takes them as one page when it starts again
        if (order.StartsWith("scan and")) await appendAsync(new ParcelScanned("Boston"));
        if (order.StartsWith("scan and")) await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
        if (order.StartsWith("scan and")) await appendAsync(new ParcelVoided());
        else if (order.StartsWith("scan,")) await appendAsync(new ParcelScanned("Boston"), new ParcelVoided());
        else await appendAsync(new ParcelVoided(), new ParcelScanned("Boston"));
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var session = theStore.QuerySession();
        (await session.LoadAsync<Parcel>(_parcel, TestContext.Current.CancellationToken)).ShouldBeNull();
        var details = await session.LoadAsync<ParcelDetails>(_parcel, TestContext.Current.CancellationToken);
        details?.Depot.ShouldBe(depot);
        (details == null).ShouldBe(depot == null, $"details with depot '{details?.Depot}' and address '{details?.Address}'");
    }
}
