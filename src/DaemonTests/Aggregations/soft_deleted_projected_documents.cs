#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Metadata;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations.SoftDeletedTabs;

public record TabOpened(string Guest);

public record TabCharged(int Amount);

public record TabClosed;

#region sample_soft_deleted_projected_document

// ISoftDeleted makes Tab a soft-deleted document type, and Marten
// fills in Deleted when it loads a soft-deleted row
public class Tab: ISoftDeleted
{
    public Guid Id { get; set; }
    public string Guest { get; set; } = "";
    public int Total { get; set; }

    public bool Deleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public partial class TabProjection: SingleStreamProjection<Tab, Guid>
{
    public override (Tab?, ActionType) DetermineAction(Tab? snapshot, Guid identity, IReadOnlyList<IEvent> events)
    {
        var action = ActionType.Store;

        foreach (var data in events.ToQueueOfEventData())
        {
            switch (data)
            {
                case TabOpened opened when snapshot is { Deleted: true }:
                    // The tab was closed, and soft deleted, before. Start the new
                    // tab from nothing. To bring the old tab back with its old
                    // state instead, keep the snapshot and just clear Deleted
                    snapshot = new Tab { Id = identity, Guest = opened.Guest };
                    action = ActionType.UnDeleteAndStore;
                    break;

                case TabOpened opened:
                    snapshot = new Tab { Id = identity, Guest = opened.Guest };
                    break;

                case TabCharged charged when snapshot is { Deleted: false }:
                    snapshot.Total += charged.Amount;
                    break;

                case TabClosed when snapshot is { Deleted: false }:
                    snapshot.Deleted = true;
                    action = ActionType.StoreThenSoftDelete;
                    break;
            }
        }

        return snapshot == null ? (null, ActionType.Nothing) : (snapshot, action);
    }
}

#endregion

public class soft_deleted_projected_documents: OneOffConfigurationsContext
{
    private readonly Guid _tab = Guid.NewGuid();

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_tab, events);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<Tab?> loadAsync()
    {
        await using var session = theStore.QuerySession();
        return await session.LoadAsync<Tab>(_tab, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_tab_opened_again_starts_from_nothing(bool eachStepInItsOwnPage)
    {
        StoreOptions(opts => opts.Projections.Add<TabProjection>(ProjectionLifecycle.Async));

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        if (eachStepInItsOwnPage) await daemon.StartAllAsync();

        await appendAsync(new TabOpened("Ann"), new TabCharged(15));
        if (eachStepInItsOwnPage)
        {
            await daemon.WaitForNonStaleData(30.Seconds());
            (await loadAsync())!.Total.ShouldBe(15);
        }

        await appendAsync(new TabClosed());
        if (eachStepInItsOwnPage)
        {
            await daemon.WaitForNonStaleData(30.Seconds());
            // LoadAsync() still finds a soft-deleted document
            (await loadAsync())!.Deleted.ShouldBeTrue();
        }

        await appendAsync(new TabOpened("Bob"), new TabCharged(2));
        if (!eachStepInItsOwnPage) await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        var tab = await loadAsync();
        tab.ShouldNotBeNull();
        tab.Guest.ShouldBe("Bob");
        tab.Total.ShouldBe(2);
        tab.Deleted.ShouldBeFalse();

        // And a rebuild gives the same tab
        await daemon.RebuildProjectionAsync<TabProjection>(TestContext.Current.CancellationToken);
        var rebuilt = await loadAsync();
        rebuilt.ShouldNotBeNull();
        rebuilt.Total.ShouldBe(2);
        rebuilt.Deleted.ShouldBeFalse();
    }
}
