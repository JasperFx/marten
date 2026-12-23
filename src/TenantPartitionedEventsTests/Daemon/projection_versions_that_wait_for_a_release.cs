#nullable enable
using System;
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
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using IProjectionCoordinator = Marten.Events.Daemon.Coordination.IProjectionCoordinator;

namespace TenantPartitionedEventsTests.Daemon;

/// <summary>
///     #6420: under per-tenant event partitioning every tenant runs an agent of its own. A held version has none of
///     them, one release starts them all, and a tenant that is added later gets its agent without another release.
/// </summary>
public partial class projection_versions_that_wait_for_a_release
{
    private static readonly string Schema = $"tp_rollouts_p{Environment.ProcessId}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public record Weighed(int Kilos);

    public class HeldWeight
    {
        public Guid Id { get; set; }
        public int Kilos { get; set; }
    }

    public partial class HeldWeightProjection: SingleStreamProjection<HeldWeight, Guid>
    {
        public HeldWeightProjection()
        {
            Name = "HeldWeight";
            Version = 2;
            Options.StartWhenReleased();
        }

        public void Apply(Weighed e, HeldWeight weight) => weight.Kilos += e.Kilos;
    }

    private static void configure(StoreOptions opts)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = Schema;
        opts.DisableNpgsqlLogging = true;
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Events.UseTenantPartitionedEvents = true;
        opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Projections.LeadershipPollingTime = 100;
        opts.Schema.For<HeldWeight>().DocumentAlias("held_weight");
        opts.Projections.Add<HeldWeightProjection>(ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task one_release_covers_every_tenant_including_one_added_later()
    {
        // Stands in for the command line: another process over the same database
        await using var elsewhere = DocumentStore.For(configure);
        await elsewhere.Advanced.Clean.CompletelyRemoveAllAsync(Token);
        await elsewhere.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), Token);
        await elsewhere.Advanced.AddMartenManagedTenantsAsync(Token, "one", "two");

        var one = await appendAsync(elsewhere, "one");
        var two = await appendAsync(elsewhere, "two");

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(configure).AddAsyncDaemon(DaemonMode.HotCold))
            .StartAsync(Token);
        var store = host.Services.GetRequiredService<IDocumentStore>();

        await Task.Delay(1.Seconds(), Token);
        (await runningAsync(host)).ShouldBeEmpty();

        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            (await Should.ThrowAsync<ShardStartException>(() =>
                    daemon.StartAgentAsync("HeldWeight:V2:All:one", Token)))
                .Reason.ShouldBe(ShardStartFailureReason.Held);
        }

        (await elsewhere.Advanced.ProjectionRollouts.ReleaseAsync("HeldWeight", 2, Token)).ShouldBeTrue();
        await waitForAsync(store, "one", one);
        await waitForAsync(store, "two", two);

        await store.Advanced.AddMartenManagedTenantsAsync(Token, "three");
        await waitForAsync(store, "three", await appendAsync(store, "three"));

        (await runningAsync(host)).ShouldBe(["HeldWeight:V2:All:one", "HeldWeight:V2:All:three", "HeldWeight:V2:All:two"]);

        await host.StopAsync(Token);
        await elsewhere.Advanced.Clean.CompletelyRemoveAllAsync(Token);
    }

    private static async Task<string[]> runningAsync(IHost host)
        => (await host.Services.GetRequiredService<IProjectionCoordinator>().AllDaemonsAsync())
            .SelectMany(x => x.CurrentAgents())
            .Where(x => x.Status == AgentStatus.Running)
            .Select(x => x.Name.Identity)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static async Task<Guid> appendAsync(IDocumentStore store, string tenantId)
    {
        var id = Guid.NewGuid();
        await using var session = store.LightweightSession(tenantId);
        session.Events.StartStream<HeldWeight>(id, new Weighed(10), new Weighed(5));
        await session.SaveChangesAsync(Token);
        return id;
    }

    private static async Task waitForAsync(IDocumentStore store, string tenantId, Guid id)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            await using var query = store.QuerySession(tenantId);
            if ((await query.LoadAsync<HeldWeight>(id, Token))?.Kilos == 15) return;

            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, $"The projection never built {id} for tenant {tenantId}");
            await Task.Delay(50, Token);
        }
    }
}
