using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

public record ParcelRegistered(string Address);

public record ParcelScanned(string Depot);

public record ParcelVoided;

public class Parcel
{
    public Guid Id { get; set; }
    public string Address { get; set; } = "";
}

public class ParcelDetails
{
    public Guid Id { get; set; }
    public string Address { get; set; } = "";
    public string Depot { get; set; } = "";
}

public partial class ParcelProjection: SingleStreamProjection<Parcel, Guid>
{
    public ParcelProjection() => DeleteEvent<ParcelVoided>();

    public static Parcel Create(ParcelRegistered e) => new() { Address = e.Address };
}

// The shape of AppointmentDetailsProjection in the documentation: a second document per parcel, removed with the first
public partial class ParcelDetailsProjection: MultiStreamProjection<ParcelDetails, Guid>
{
    public ParcelDetailsProjection()
    {
        Identity<IEvent<ParcelScanned>>(x => x.StreamId);
        Identity<Updated<Parcel>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<Parcel, Guid>>(x => x.Identity);
    }

    public override ParcelDetails? Evolve(ParcelDetails? snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case ParcelScanned scanned:
                snapshot ??= new ParcelDetails { Id = id };
                snapshot.Depot = scanned.Depot;
                break;

            case Updated<Parcel> updated:
                snapshot ??= new ParcelDetails { Id = id };
                snapshot.Address = updated.Entity.Address;
                break;

            case ProjectionDeleted<Parcel>:
                return null;
        }

        return snapshot;
    }
}

public class ParcelTombstone
{
    public Guid Id { get; set; }
    public int Deletions { get; set; }
}

// jasperfx#886: a document for each parcel that was deleted
public partial class ParcelTombstoneProjection: MultiStreamProjection<ParcelTombstone, Guid>
{
    public ParcelTombstoneProjection() => Identity<ProjectionDeleted<Parcel, Guid>>(x => x.Identity);

    public void Apply(ProjectionDeleted<Parcel, Guid> _, ParcelTombstone tombstone) => tombstone.Deletions++;
}

/// <summary>
/// A document of an earlier stage is created and deleted again. The later stage removes its own document when it hears
/// of the deletion, so none is left, wherever the pages of the daemon happen to end.
/// </summary>
public class a_document_that_comes_and_goes_in_one_page: OneOffConfigurationsContext
{
    private readonly Guid _parcel = Guid.NewGuid();

    public a_document_that_comes_and_goes_in_one_page()
    {
        StoreOptions(opts => opts.Projections.CompositeProjectionFor("Parcels", x =>
        {
            x.Add<ParcelProjection>();
            x.Add<ParcelDetailsProjection>(2);
            x.Add<ParcelTombstoneProjection>(2);
        }));
    }

    private void rebuildByIdentity()
        => StoreOptions(opts => opts.Projections.CompositeProjectionFor("Parcels", x =>
        {
            x.Add<ParcelProjection>();
            x.Add<ParcelDetailsProjection>(o =>
            {
                o.UseSliceIndex(SliceIndexRetention.Full);
                o.UpstreamStateIsEnough = true;
                o.HasOneUpstreamDocument = true;
            }, 2);
            x.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        }));

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_parcel, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task nothingShouldBeLeftAsync(string when)
    {
        await using var session = theStore.QuerySession();
        (await session.LoadAsync<Parcel>(_parcel, TestContext.Current.CancellationToken)).ShouldBeNull(when);
        (await session.LoadAsync<ParcelDetails>(_parcel, TestContext.Current.CancellationToken)).ShouldBeNull(when);
    }

    [Fact]
    public async Task a_rebuild_leaves_what_the_running_daemon_left()
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await appendAsync(new ParcelRegistered("Main Street 1"), new ParcelScanned("Austin"));
        await daemon.WaitForNonStaleData(30.Seconds());

        await using (var session = theStore.QuerySession())
        {
            var details = await session.LoadAsync<ParcelDetails>(_parcel, TestContext.Current.CancellationToken);
            details.ShouldNotBeNull().Address.ShouldBe("Main Street 1");
        }

        await appendAsync(new ParcelVoided());
        await daemon.WaitForNonStaleData(30.Seconds());
        await nothingShouldBeLeftAsync("after the running daemon, in two pages");

        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync("Parcels", 1.Minutes(), CancellationToken.None);
        await nothingShouldBeLeftAsync("after a rebuild, in one page");
    }

    [Fact]
    public async Task the_running_daemon_leaves_nothing_when_it_was_all_in_one_page()
    {
        await appendAsync(new ParcelRegistered("Main Street 1"), new ParcelScanned("Austin"), new ParcelVoided());

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await nothingShouldBeLeftAsync("after the running daemon, in one page");
        (await tombstoneAsync()).ShouldBeNull();
    }

    private async Task<ParcelTombstone?> tombstoneAsync()
    {
        await using var session = theStore.QuerySession();
        return await session.LoadAsync<ParcelTombstone>(_parcel, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_deletion_of_a_stored_document_makes_a_document_as_before()
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(new ParcelRegistered("Main Street 1"));
        await daemon.WaitForNonStaleData(30.Seconds());
        await appendAsync(new ParcelVoided());
        await daemon.WaitForNonStaleData(30.Seconds());

        (await tombstoneAsync()).ShouldNotBeNull().Deletions.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_rebuild_by_identity_leaves_nothing_either(bool onlyThisParcel)
    {
        rebuildByIdentity();

        // The slice index has to start before the parcel does
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new ParcelScanned("Boston"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await appendAsync(new ParcelRegistered("Main Street 1"), new ParcelScanned("Austin"), new ParcelVoided());
        await daemon.WaitForNonStaleData(30.Seconds());
        await nothingShouldBeLeftAsync("after the running daemon");

        // What an earlier version of Marten left behind
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new ParcelDetails { Id = _parcel, Depot = "Austin" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        if (onlyThisParcel)
        {
            await daemon.RebuildIdentityAsync(new ParcelProjection().Name, null, _parcel, CancellationToken.None);
        }
        else
        {
            await daemon.StopAllAsync();
            await daemon.RebuildProjectionAsync("Parcels", 1.Minutes(), CancellationToken.None);
        }

        await nothingShouldBeLeftAsync("after the rebuild by identity");
    }
}
