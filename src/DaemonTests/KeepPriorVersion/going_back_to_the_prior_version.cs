using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Storage;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: the content of the new version turns out to be wrong, after it replaced the prior one
/// </summary>
public class going_back_to_the_prior_version: HandoverContext
{
    private static void tenanted(StoreOptions opts)
    {
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Events.UseTenantPartitionedEvents = true;
        opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
    }

    private DocumentStore node(uint version, uint? prior = null) => Node(version, prior, tenanted);

    private async Task arrive(DocumentStore writer, string tenant)
    {
        await writer.Advanced.AddMartenManagedTenantsAsync(TestContext.Current.CancellationToken, tenant);
        await Append(writer, 10, tenant);
    }

    private async Task<int> read(DocumentStore store, string tenant)
    {
        await using var session = store.QuerySession(tenant);
        return (await session.LoadAsync<Tally>(Stream))?.Total ?? 0;
    }

    private async Task readsEventually(DocumentStore store, string tenant, int total)
    {
        for (var i = 0; i < 200 && await read(store, tenant) != total; i++) await Task.Delay(100);
        (await read(store, tenant)).ShouldBe(total);
    }

    // Version 2 is on its own, has seen a tenant that version 1 never did, and version 1 missed events of the other one
    private async Task<(DocumentStore Writer, DocumentStore Alone, IProjectionDaemon Daemon)> version2ReplacedVersion1()
    {
        var writer = node(1);
        await arrive(writer, "one");
        await CatchUp(writer);

        var both = node(2, 1);
        using (await Run(both))
        {
            await Until(both, "Ledger", 2, ProjectionRolloutState.Promoted);
            await EveryEventHadItsSideEffectsOnce();
        }

        await both.DisposeAsync();

        var alone = node(2);
        var daemon = await Run(alone);
        await Until(alone, "Ledger", 2, ProjectionRolloutState.Retired);
        await arrive(writer, "two");
        await daemon.StartAllAsync();
        await Append(writer, 5, "one");
        await EveryEventHadItsSideEffectsOnce();
        return (writer, alone, daemon);
    }

    [Fact]
    public async Task somebody_gives_the_new_version_up()
    {
        var (writer, alone, daemon) = await version2ReplacedVersion1();
        var rollouts = alone.Advanced.ProjectionRollouts;
        (await Should.ThrowAsync<InvalidOperationException>(() => rollouts.AbandonAsync("Ledger", 2))).Message
            .ShouldContain("--accept-behind");
        (await rollouts.AbandonAsync("Ledger", 2, true)).ShouldBeTrue();

        // The one that runs reads version 2 until it starts again, so nothing stands still there
        await arrive(writer, "three");
        await daemon.StartAllAsync();
        await Append(writer, 5, "one");
        await readsEventually(alone, "one", 20);
        await readsEventually(alone, "three", 10);

        // Old documents at first
        var next = node(2, 1);
        (await read(next, "one")).ShouldBe(10);
        (await read(next, "two")).ShouldBe(0);

        using (var running = await Run(next))
        {
            // For a while the two are next to each other, as in any deployment
            await Append(writer, 5, "two");
            await Task.Delay(500);
            daemon.Dispose();
            await alone.DisposeAsync();

            await arrive(writer, "four");
            await running.StartAllAsync();
            await Append(writer, 5, "three");
            await readsEventually(next, "one", 20);
            await readsEventually(next, "two", 15);
            await readsEventually(next, "three", 15);
            await readsEventually(next, "four", 10);
            await EveryEventHadItsSideEffectsOnce();
            (await Numbers($"select seq from {Schema}.ledger where tenant = 'four' and version = 1")).Length.ShouldBe(10);
        }

        await next.DisposeAsync();

        // The corrected version comes next to version 1
        var corrected = node(3, 1);
        using var last = await Run(corrected);
        await Until(corrected, "Ledger", 3, ProjectionRolloutState.Promoted);
        await Append(writer, 5, "two");
        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task the_release_from_before_is_put_back()
    {
        var (writer, alone, daemon) = await version2ReplacedVersion1();
        daemon.Dispose();
        await alone.DisposeAsync();

        var before = node(1);
        (await read(before, "one")).ShouldBe(10);
        (await read(before, "two")).ShouldBe(0);
        using (await Run(before))
        {
            await Append(writer, 5, "one");
            await readsEventually(before, "one", 20);
            await readsEventually(before, "two", 10);
            await EveryEventHadItsSideEffectsOnce();
            await Until(before, "Ledger", 2, ProjectionRolloutState.Building);
        }

        await before.DisposeAsync();

        // And forward again. Version 2 missed something in the meantime, so nobody reads it yet
        await Append(writer, 5, "two");
        var both = node(2, 1);
        (await read(both, "one")).ShouldBe(20);
        both.Advanced.ProjectionRollouts.ServedVersionOf("Ledger").ShouldBe(1u);
        using var last = await Run(both);
        await Until(both, "Ledger", 2, ProjectionRolloutState.Promoted);
        await Append(writer, 5, "one");
        await EveryEventHadItsSideEffectsOnce();
    }
}
