using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.Coordination;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace CoreTests;

public class setting_solo_mode_in_test_support: HostedStoreContext
{
    private static readonly TimeSpan CatchUp = 15.Seconds();

    [Fact]
    public async Task override_every_store_to_use_a_solo_async_daemon()
    {
        // Mostly just to prove we can mix and match daemon registrations
        var host = await StartHostAsync(_ => { }, DaemonMode.HotCold,
            configureServices: services =>
            {
                services.AddMartenStore<IFirstStore>(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = $"{SchemaName}_first";
                }).AddAsyncDaemon(DaemonMode.HotCold);

                services.AddMartenStore<ISecondStore>(s =>
                {
                    var opts = new StoreOptions();
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = $"{SchemaName}_second";

                    return opts;
                }).AddAsyncDaemon(DaemonMode.HotCold);

                // Forget what the application says, let's make all the daemons run in solo mode!
                services.MartenDaemonModeIsSolo();
            });

        // #6200: every store here called AddAsyncDaemon(), so each keeps the coordinator that call registered
        // (together with the IHostedService that starts it at host start). The helper only flips the mode to Solo.
        // 9.0: JFx.Events 2.0 introduced its own IProjectionCoordinator(<T>); qualify
        // with the full Marten namespace path to disambiguate the resolution this test
        // asserts on.
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>()
            .ShouldBeOfType<ProjectionCoordinator>().Mode.ShouldBe(DaemonMode.Solo);
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IFirstStore>>()
            .ShouldBeOfType<ProjectionCoordinator<IFirstStore>>().Mode.ShouldBe(DaemonMode.Solo);
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<ISecondStore>>()
            .ShouldBeOfType<ProjectionCoordinator<ISecondStore>>().Mode.ShouldBe(DaemonMode.Solo);

        StoreOf(host).Options.Projections.AsyncMode.ShouldBe(DaemonMode.Solo);
    }

    [Fact]
    public async Task stores_that_never_called_add_async_daemon_get_the_explicit_coordinator()
    {
        var host = await StartHostAsync(opts => opts.DatabaseSchemaName = $"{SchemaName}_mixed",
            configureServices: services =>
            {
                // No AddAsyncDaemon() on this one...
                services.AddMartenStore<IFirstStore>(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = $"{SchemaName}_mixed_first";
                });

                // ... but the application hosts this store's daemon itself
                services.AddMartenStore<ISecondStore>(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = $"{SchemaName}_mixed_second";
                }).AddAsyncDaemon(DaemonMode.Solo);

                services.MartenDaemonModeIsSolo();
            });

        // A store with no AddAsyncDaemon() behaves as it did before #6200: an explicit coordinator that the
        // test drives by hand through DaemonForMainDatabase() / DaemonForDatabase(), and no hosted service
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>()
            .ShouldBeOfType<ExplicitProjectionCoordinator>();
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IFirstStore>>()
            .ShouldBeOfType<ExplicitProjectionCoordinator<IFirstStore>>();
        host.Services.GetServices<IHostedService>().OfType<ExplicitProjectionCoordinator>().ShouldBeEmpty();

        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<ISecondStore>>()
            .ShouldBeOfType<ProjectionCoordinator<ISecondStore>>().Mode.ShouldBe(DaemonMode.Solo);
    }

    [Theory]
    [InlineData(DaemonMode.Solo)]
    [InlineData(DaemonMode.HotCold)]
    public async Task add_async_daemon_then_the_helper_leaves_a_running_solo_daemon(DaemonMode applicationMode)
    {
        // #6200: the shape of Marten.AspNetCore.Testing's AppFixture and of Wolverine's write-specs fixture
        // template. The application registers its daemon, the test fixture then calls MartenDaemonModeIsSolo().
        // Before the fix the helper swapped in ExplicitProjectionCoordinator, whose StartAsync only starts daemons
        // already in its cache, so the hosted service started nothing and this wait timed out.
        var host = await StartHostAsync(opts =>
        {
            opts.DatabaseSchemaName = $"{SchemaName}_{applicationMode}".ToLowerInvariant();
            opts.Projections.Snapshot<SoloHelperView>(SnapshotLifecycle.Async);
        }, applicationMode, configureServices: services => services.MartenDaemonModeIsSolo());

        var store = StoreOf(host);
        var streamId = await appendOneEventAsync(store);

        await host.WaitForNonStaleProjectionDataAsync(CatchUp);

        await using var query = store.QuerySession();
        var view = await query.LoadAsync<SoloHelperView>(streamId, TestContext.Current.CancellationToken);
        view.ShouldNotBeNull().Count.ShouldBe(1);

        // ... because the coordinator AddAsyncDaemon() registered is still the one the host started
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>()
            .ShouldBeOfType<ProjectionCoordinator>().Mode.ShouldBe(DaemonMode.Solo);
    }

    [Fact]
    public async Task the_helper_without_add_async_daemon_still_leaves_the_daemon_to_the_caller()
    {
        var host = await StartHostAsync(opts =>
        {
            opts.DatabaseSchemaName = $"{SchemaName}_explicit";
            opts.Projections.Snapshot<SoloHelperView>(SnapshotLifecycle.Async);
        }, configureServices: services => services.MartenDaemonModeIsSolo());

        var coordinator = host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>()
            .ShouldBeOfType<ExplicitProjectionCoordinator>();
        coordinator.Mode.ShouldBe(DaemonMode.Disabled);
        host.Services.GetServices<IHostedService>().OfType<ExplicitProjectionCoordinator>().ShouldBeEmpty();

        var store = StoreOf(host);

        // This schema outlives the test run, so start from nothing to make the "nothing ran" check below honest
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        var streamId = await appendOneEventAsync(store);

        // Nothing starts on its own: no high water mark, no projection progress
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);
        (await store.Advanced.AllProjectionProgress(token: TestContext.Current.CancellationToken)).ShouldBeEmpty();

        // ... until the caller asks for the daemon and starts it
        await coordinator.DaemonForMainDatabase().StartAllAsync();
        await host.WaitForNonStaleProjectionDataAsync(CatchUp);

        await using var query = store.QuerySession();
        var view = await query.LoadAsync<SoloHelperView>(streamId, TestContext.Current.CancellationToken);
        view.ShouldNotBeNull().Count.ShouldBe(1);
    }

    private static async Task<Guid> appendOneEventAsync(IDocumentStore store)
    {
        var streamId = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream<SoloHelperView>(streamId, new SoloHelperEvent("one"));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return streamId;
    }
}

public record SoloHelperEvent(string Name);

public class SoloHelperView
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(SoloHelperEvent e)
    {
        Count++;
    }
}
