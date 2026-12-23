using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Daemon.HighWater;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace DaemonTests.Coordination;

/// <summary>
///     #6420: <c>AsyncOptions.StartWhenReleased()</c> in running applications. Every release here comes from a store of
///     its own, the way the command line or another node does it, so the application has to find out through the
///     database.
/// </summary>
public class projection_versions_that_wait_for_a_release: IAsyncLifetime
{
    private const string Schema = "rollouts";
    private static readonly TimeSpan Generous = 60.Seconds();

    // Ten leadership polls: plenty for a node that was going to start something to have started it
    private static readonly TimeSpan Quiet = 1.Seconds();

    private readonly List<IHost> _hosts = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await dropSchemaAsync(ConnectionSource.ConnectionString);

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }

    private static async Task dropSchemaAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(Token);
        await conn.DropSchemaAsync(Schema);
    }

    private static void configure(StoreOptions opts, uint version, bool held)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        shared(opts);

        var projection = new ClaimTotalProjection { Version = version };
        if (held) projection.Options.StartWhenReleased();
        opts.Projections.Add(projection, ProjectionLifecycle.Async);
    }

    private static void shared(StoreOptions opts)
    {
        opts.DatabaseSchemaName = Schema;
        opts.DisableNpgsqlLogging = true;
        opts.Projections.LeadershipPollingTime = 100;
    }

    private async Task<IHost> startAsync(Action<StoreOptions> configuration, DaemonMode mode = DaemonMode.HotCold)
    {
        var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(configuration)
                .ApplyAllDatabaseChangesOnStartup()
                .AddAsyncDaemon(mode))
            .StartAsync(Token);

        _hosts.Add(host);
        return host;
    }

    private static IDocumentStore storeOf(IHost host) => host.Services.GetRequiredService<IDocumentStore>();

    private static async Task<string[]> runningAsync(IHost host)
    {
        var coordinator = host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>();
        return (await coordinator.AllDaemonsAsync())
            .SelectMany(x => x.CurrentAgents())
            .Where(x => x.Status == AgentStatus.Running)
            .Select(x => x.Name.Identity)
            .Order()
            .ToArray();
    }

    private static async Task<Guid> appendAsync(IDocumentStore store, string tenantId = null)
    {
        var id = Guid.NewGuid();
        await using var session = tenantId == null ? store.LightweightSession() : store.LightweightSession(tenantId);
        session.Events.StartStream(id, new ClaimFiled(10), new ClaimFiled(5));
        await session.SaveChangesAsync(Token);
        return id;
    }

    private static async Task<ClaimTotal> loadAsync(IDocumentStore store, Guid id, string tenantId = null)
    {
        await using var query = tenantId == null ? store.QuerySession() : store.QuerySession(tenantId);
        return await query.LoadAsync<ClaimTotal>(id, Token);
    }

    private static async Task waitForTotalAsync(IDocumentStore store, Guid id, string tenantId = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(Generous);
        while ((await loadAsync(store, id, tenantId))?.Amount != 15)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, $"The projection never built {id} for tenant {tenantId}");
            await Task.Delay(50, Token);
        }
    }

    private static async Task<bool> releaseFromElsewhereAsync(Action<StoreOptions> configuration, uint? version = null)
    {
        await using var store = DocumentStore.For(configuration);
        return await store.Advanced.ProjectionRollouts.ReleaseAsync("Claims", version, Token);
    }

    [Theory]
    [InlineData(DaemonMode.Solo)]
    [InlineData(DaemonMode.HotCold)]
    public async Task a_running_application_starts_the_version_after_its_release_without_a_restart(DaemonMode mode)
    {
        Action<StoreOptions> held = opts => configure(opts, 1, true);
        var host = await startAsync(held, mode);
        var id = await appendAsync(storeOf(host));

        await Task.Delay(Quiet, Token);
        (await runningAsync(host)).ShouldBeEmpty();
        (await loadAsync(storeOf(host), id)).ShouldBeNull();
        (await storeOf(host).Advanced.AllProjectionProgress(token: Token)).ShouldNotContain(x => x.ShardName == "Claims:All");

        // There is nothing to wait for, so test helpers don't hang on a held version
        await storeOf(host).WaitForNonStaleProjectionDataAsync(Generous);

        (await releaseFromElsewhereAsync(held)).ShouldBeTrue();
        (await releaseFromElsewhereAsync(held)).ShouldBeFalse();

        await waitForTotalAsync(storeOf(host), id);
        (await runningAsync(host)).ShouldBe(["Claims:All"]);
    }

    [Fact]
    public async Task a_release_survives_a_restart()
    {
        Action<StoreOptions> held = opts => configure(opts, 1, true);
        await releaseFromElsewhereAsync(held);

        var host = await startAsync(held);
        var id = await appendAsync(storeOf(host));

        await waitForTotalAsync(storeOf(host), id);
    }

    [Fact]
    public async Task the_prior_version_keeps_running_and_a_held_version_that_is_replaced_leaves_nothing_behind()
    {
        var blue = await startAsync(opts => configure(opts, 1, false));
        var id = await appendAsync(storeOf(blue));
        await waitForTotalAsync(storeOf(blue), id);

        // Version 2 is deployed next to it, held, and replaced by version 3 before anybody released it
        var second = await startAsync(opts => configure(opts, 2, true));
        await Task.Delay(Quiet, Token);
        (await runningAsync(second)).ShouldBeEmpty();
        await second.StopAsync(Token);

        Action<StoreOptions> third = opts => configure(opts, 3, true);
        var green = await startAsync(third);

        await Should.ThrowAsync<ArgumentException>(() => releaseFromElsewhereAsync(third, 2));
        (await storeOf(green).Advanced.ProjectionRollouts.AllAsync(Token)).ShouldHaveSingleItem()
            .ShouldBe(new ProjectionRollout("Claims", 3, ProjectionRolloutState.Held));

        (await releaseFromElsewhereAsync(third, 3)).ShouldBeTrue();
        await waitForTotalAsync(storeOf(green), id);

        (await runningAsync(blue)).ShouldBe(["Claims:All"]);
        (await runningAsync(green)).ShouldBe(["Claims:V3:All"]);
        (await storeOf(green).Advanced.AllProjectionProgress(token: Token))
            .ShouldNotContain(x => x.ShardName.StartsWith("Claims:V2"));
    }

    [Fact]
    public async Task adding_the_call_to_the_version_that_is_serving_does_not_stop_it()
    {
        var before = await startAsync(opts => configure(opts, 1, false));
        await waitForTotalAsync(storeOf(before), await appendAsync(storeOf(before)));
        await before.StopAsync(Token);

        var after = await startAsync(opts => configure(opts, 1, true));
        await waitForTotalAsync(storeOf(after), await appendAsync(storeOf(after)));
    }

    [Fact]
    public async Task a_composite_waits_as_a_whole()
    {
        Action<StoreOptions> held = opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            shared(opts);
            opts.Projections.CompositeProjectionFor("Claims", composite =>
            {
                composite.Version = 2;
                composite.Options.StartWhenReleased();
                composite.Add(new ClaimTotalProjection { Name = "Totals" });
                composite.Snapshot<ClaimCount>(2);
            });
        };

        var host = await startAsync(held);
        var id = await appendAsync(storeOf(host));
        await Task.Delay(Quiet, Token);
        (await runningAsync(host)).ShouldBeEmpty();

        (await releaseFromElsewhereAsync(held, 2)).ShouldBeTrue();

        await waitForTotalAsync(storeOf(host), id);
        (await runningAsync(host)).ShouldBe(["Claims:V2:All"]);
    }

    [Fact]
    public async Task whatever_distributes_the_agents_sees_the_release_through_the_store()
    {
        // What Wolverine does on every heartbeat: ask for the databases, then for the shards
        Action<StoreOptions> held = opts => configure(opts, 1, true);
        await using var store = DocumentStore.For(held);
        IEventStore events = store;

        await events.TryDescribeDatabasesAsync(Token);
        events.RegisteredShardNames().ShouldBeEmpty();
        events.RegisteredShardNames(includeCompositeMembers: true).ShouldHaveSingleItem();

        await releaseFromElsewhereAsync(held);

        await events.TryDescribeDatabasesAsync(Token);
        events.RegisteredShardNames().ShouldHaveSingleItem().Identity.ShouldBe("Claims:All");
    }

    [Fact]
    public async Task a_held_version_never_owns_late_event_detection()
    {
        Action<StoreOptions> held = opts =>
        {
            configure(opts, 1, true);
            opts.Projections.Snapshot<ClaimCount>(SnapshotLifecycle.Async);
        };

        await using var store = (DocumentStore)DocumentStore.For(held);
        LateEventRecovery.LeadShard(store.Events)!.Name.ShouldBe("ClaimCount");

        // Nor after the release, because nodes don't see that at the same moment
        await store.Advanced.ProjectionRollouts.ReleaseAsync("Claims", token: Token);
        LateEventRecovery.LeadShard(store.Events)!.Name.ShouldBe("ClaimCount");
    }

    [Theory]
    [InlineData(DaemonMode.Solo)]
    [InlineData(DaemonMode.HotCold)]
    public async Task one_release_covers_every_tenant_database_including_one_added_later(DaemonMode mode)
    {
        var connections = new Dictionary<string, string>();
        await using (var admin = new NpgsqlConnection(ConnectionSource.AdminConnectionString))
        {
            await admin.OpenAsync(Token);
            await admin.DropSchemaAsync("rollout_tenants");
            foreach (var tenant in new[] { "rollout1", "rollout2", "rollout3" })
            {
                if (!await admin.DatabaseExists(tenant, Token))
                {
                    await new DatabaseSpecification().BuildDatabase(admin, tenant, Token);
                }

                connections[tenant] = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
                    { Database = tenant }.ConnectionString;
                await dropSchemaAsync(connections[tenant]);
            }
        }

        Action<StoreOptions> held = opts =>
        {
            opts.MultiTenantedDatabasesWithMasterDatabaseTable(ConnectionSource.ConnectionString, "rollout_tenants");
            shared(opts);

            var projection = new ClaimTotalProjection();
            projection.Options.StartWhenReleased();
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        };

        var host = await startAsync(held, mode);
        var store = storeOf(host);
        var tenancy = (MasterTableTenancy)store.Options.Tenancy;
        await tenancy.AddDatabaseRecordAsync("rollout1", connections["rollout1"]);
        await tenancy.AddDatabaseRecordAsync("rollout2", connections["rollout2"]);

        var one = await appendAsync(store, "rollout1");
        var two = await appendAsync(store, "rollout2");
        await Task.Delay(Quiet, Token);
        (await runningAsync(host)).ShouldBeEmpty();

        (await releaseFromElsewhereAsync(held)).ShouldBeTrue();
        await waitForTotalAsync(store, one, "rollout1");
        await waitForTotalAsync(store, two, "rollout2");

        // The database is new, so it has no copy of the release. It follows the others, and gets its copy.
        await tenancy.AddDatabaseRecordAsync("rollout3", connections["rollout3"]);
        var three = await appendAsync(store, "rollout3");
        await waitForTotalAsync(store, three, "rollout3");

        var added = (IEventDatabase)(await store.Storage.AllDatabases()).Single(x => x.Identifier == "rollout3");
        (await added.FetchProjectionRolloutsAsync(Token)).ShouldHaveSingleItem().ProjectionName.ShouldBe("Claims");
    }
}

public record ClaimFiled(int Amount);

public class ClaimTotal
{
    public Guid Id { get; set; }
    public int Amount { get; set; }
}

public partial class ClaimTotalProjection: SingleStreamProjection<ClaimTotal, Guid>
{
    public ClaimTotalProjection() => Name = "Claims";

    public void Apply(ClaimFiled e, ClaimTotal total) => total.Amount += e.Amount;
}

public partial class ClaimCount
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(ClaimFiled _) => Count++;
}
