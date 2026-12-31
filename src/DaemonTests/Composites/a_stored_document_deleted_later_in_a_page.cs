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
        StoreOptions(opts => opts.Projections.CompositeProjectionFor("Packages", x =>
        {
            x.Add<PackageProjection>();
            x.Add<PackageDetailsProjection>(2);
        }));
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(new PackageRegistered("Main Street 1"), new PackageScanned("Austin"));
        await daemon.WaitForNonStaleData(30.Seconds());

        // One commit each, and the daemon is stopped, so it takes them as one page when it starts again
        if (order.StartsWith("scan and")) await appendAsync(new PackageScanned("Boston"));
        if (order.StartsWith("scan and")) await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
        if (order.StartsWith("scan and")) await appendAsync(new PackageVoided());
        else if (order.StartsWith("scan,")) await appendAsync(new PackageScanned("Boston"), new PackageVoided());
        else await appendAsync(new PackageVoided(), new PackageScanned("Boston"));
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var session = theStore.QuerySession();
        (await session.LoadAsync<Package>(_parcel, TestContext.Current.CancellationToken)).ShouldBeNull();
        var details = await session.LoadAsync<PackageDetails>(_parcel, TestContext.Current.CancellationToken);
        details?.Depot.ShouldBe(depot);
        (details == null).ShouldBe(depot == null, $"details with depot '{details?.Depot}' and address '{details?.Address}'");
    }
}

/// <summary>
/// marten#6552: the document of the earlier stage was stored by an earlier page, and is deleted and made again in a later
/// one. The later stage gets the deletion where it stands and the update behind it, wherever the pages end.
/// </summary>
public class a_stored_document_deleted_and_made_again: OneOffConfigurationsContext
{
    private readonly Guid _parcel = Guid.NewGuid();

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_parcel, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("one page")]
    [InlineData("a page ends behind the deletion")]
    [InlineData("a page for each event")]
    public async Task the_later_document_is_the_same_wherever_the_pages_end(string pages)
    {
        StoreOptions(opts => opts.Projections.CompositeProjectionFor("Packages", x =>
        {
            x.Add<PackageProjection>();
            x.Add<PackageDetailsProjection>(2);
            x.Add<PackageTombstoneProjection>(2);
        }));
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(new PackageRegistered("Main Street 1"));
        await daemon.WaitForNonStaleData(30.Seconds());

        // One commit each, and the daemon is stopped, so it takes what is appended then as one page when it starts again
        object[][] chunks = pages switch
        {
            "one page" => [[new PackageScanned("Austin"), new PackageVoided(), new PackageRegistered("Elm Street 2")]],
            "a page ends behind the deletion" => [[new PackageScanned("Austin"), new PackageVoided()], [new PackageRegistered("Elm Street 2")]],
            _ => [[new PackageScanned("Austin")], [new PackageVoided()], [new PackageRegistered("Elm Street 2")]]
        };
        foreach (var chunk in chunks)
        {
            await daemon.StopAllAsync();
            await appendAsync(chunk);
            await daemon.StartAllAsync();
            await daemon.WaitForNonStaleData(30.Seconds());
        }

        await using var session = theStore.QuerySession();
        (await session.LoadAsync<Package>(_parcel, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Address.ShouldBe("Elm Street 2");
        var details = (await session.LoadAsync<PackageDetails>(_parcel, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("Elm Street 2", ""));
        (await session.LoadAsync<PackageTombstone>(_parcel, TestContext.Current.CancellationToken)).ShouldNotBeNull()
            .Deletions.ShouldBe(1);
    }
}
