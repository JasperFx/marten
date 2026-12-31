#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon;
using Marten.Events.Daemon.Coordination;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace Marten.AspNetCore.Testing;

public interface IIdleTenantStore: IDocumentStore;

/// <summary>
/// https://github.com/JasperFx/jasperfx/issues/1582. Under UseTenantPartitionedEvents the high-water health check
/// read last_updated of a HighWaterMark:{tenant} row as the time of the last poll. Since jasperfx#644 the daemon only
/// writes that row when the tenant's mark advances, so every tenant without new events looked like a stopped agent.
/// </summary>
public class idle_tenants_and_the_high_water_health_check
{
    private const string Tenant = "idle";
    private static readonly TimeSpan Threshold = 2.Seconds();

    private static string schemaFor(bool separateStore) => separateStore ? "hw_idle_tenant_sep" : "hw_idle_tenant";

    private static void configure(StoreOptions opts, bool separateStore)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = schemaFor(separateStore);
        opts.DisableNpgsqlLogging = true;
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Events.UseTenantPartitionedEvents = true;
        opts.Policies.AllDocumentsAreMultiTenanted();

        opts.Projections.SlowPollingTime = 200.Milliseconds();
        opts.Projections.LeadershipPollingTime = 250;
        opts.Projections.Subscribe(new Bug5705Subscription());
    }

    // The default store's check and a separate store's check are built in two different places
    private static IHost buildHost(bool separateStore, bool autoRestart = false, bool withDaemon = true)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.ClearProviders())
            .ConfigureServices(services =>
            {
                if (separateStore)
                {
                    var expression = services.AddMartenStore<IIdleTenantStore>(opts => configure(opts, true));
                    if (withDaemon) expression.AddAsyncDaemon(DaemonMode.Solo);

                    services.AddHealthChecks()
                        .AddMartenHighWaterHealthCheck<IIdleTenantStore>(Threshold, autoRestart: autoRestart);
                }
                else
                {
                    var expression = services.AddMarten(opts =>
                    {
                        configure(opts, false);
                        if (!withDaemon) opts.Projections.AsyncMode = DaemonMode.Solo;
                    });
                    if (withDaemon) expression.AddAsyncDaemon(DaemonMode.Solo);

                    services.AddHealthChecks().AddMartenHighWaterHealthCheck(Threshold, autoRestart: autoRestart);
                }
            })
            .Build();
    }

    private static IDocumentStore storeOf(IHost host, bool separateStore) => separateStore
        ? host.Services.GetRequiredService<IIdleTenantStore>()
        : host.Services.GetRequiredService<IDocumentStore>();

    private static IProjectionDaemon daemonOf(IHost host, bool separateStore) => separateStore
        ? host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IIdleTenantStore>>()
            .DaemonForMainDatabase()
        : host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>()
            .DaemonForMainDatabase();

    private static Task<HealthReport> probeAsync(IHost host) =>
        host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

    // One tenant with a few events, all of them behind the daemon, and nothing new after that
    private static async Task startWithAnIdleTenantAsync(IHost host, bool separateStore)
    {
        var store = storeOf(host, separateStore);
        await store.Advanced.Clean.CompletelyRemoveAllAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, Tenant);

        await using (var session = store.LightweightSession(Tenant))
        {
            session.Events.StartStream(Guid.NewGuid(), new Bug5705Event(), new Bug5705Event(), new Bug5705Event());
            await session.SaveChangesAsync();
        }

        await host.StartAsync();

        await waitForAsync(async () => await ageOfTheTenantRowAsync(separateStore) != null,
            "the tenant's high-water row");
    }

    private static async Task waitForAsync(Func<Task<bool>> condition, string what)
    {
        using var timeout = new CancellationTokenSource(30.Seconds());
        while (!await condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException($"Gave up waiting for {what}");
            await Task.Delay(100.Milliseconds());
        }
    }

    private static async Task<TimeSpan?> ageOfTheTenantRowAsync(bool separateStore)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var age = await conn.CreateCommand(
                $"select clock_timestamp() - last_updated from {schemaFor(separateStore)}.mt_event_progression where name = 'HighWaterMark:{Tenant}'")
            .ExecuteScalarAsync();

        return age as TimeSpan?;
    }

    private static TimeSpan sinceLastPoll(IProjectionDaemon daemon) =>
        DateTimeOffset.UtcNow - daemon.HighWaterLastPolledAt!.Value;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_idle_tenant_is_healthy_and_its_agent_is_not_restarted(bool separateStore)
    {
        using var host = buildHost(separateStore, autoRestart: true);
        await startWithAnIdleTenantAsync(host, separateStore);

        var daemon = daemonOf(host, separateStore);
        var restarts = new RestartCounter();
        using var subscription = daemon.Tracker.Subscribe(restarts);

        // The row is older than the threshold, and the loop went on polling all the time
        await waitForAsync(async () => await ageOfTheTenantRowAsync(separateStore) > Threshold + 500.Milliseconds(),
            "the tenant's row to be older than the threshold");
        sinceLastPoll(daemon).ShouldBeLessThan(Threshold);

        // More than two restart windows, so a check that takes the agent for dead asks for a restart more than once
        var unhealthy = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            var report = await probeAsync(host);
            if (report.Status != HealthStatus.Healthy) unhealthy.Add(describe(report));
            await Task.Delay(500.Milliseconds());
        }

        (unhealthy.Count, restarts.Count).ShouldBe((0, 0), string.Concat(unhealthy));

        await host.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_loop_that_stopped_polling_is_unhealthy(bool separateStore)
    {
        using var host = buildHost(separateStore);
        await startWithAnIdleTenantAsync(host, separateStore);

        // The shards keep running, but nothing polls the tenants' marks any more
        var daemon = daemonOf(host, separateStore);
        await ((ProjectionDaemon)daemon).PauseHighWaterAgentAsync();
        await waitForAsync(() => Task.FromResult(sinceLastPoll(daemon) > Threshold + 500.Milliseconds()),
            "the last poll to be older than the threshold");

        var report = await probeAsync(host);
        report.Status.ShouldBe(HealthStatus.Unhealthy);
        describe(report).ShouldContain("poll cycle");

        await host.StopAsync();
    }

    [Fact]
    public async Task a_process_that_runs_no_daemon_does_not_judge_another_ones_rows()
    {
        using var node = buildHost(false);
        await startWithAnIdleTenantAsync(node, false);
        await waitForAsync(async () => await ageOfTheTenantRowAsync(false) > Threshold + 500.Milliseconds(),
            "the tenant's row to be older than the threshold");

        using var webOnly = buildHost(false, withDaemon: false);
        var report = await probeAsync(webOnly);
        report.Status.ShouldBe(HealthStatus.Healthy, describe(report));
        describe(report).ShouldContain("per-tenant high-water marks of database 'Main' were not judged");

        // The node that hosts the daemon did judge them
        describe(await probeAsync(node)).ShouldNotContain("not judged");

        await node.StopAsync();
    }

    [Fact]
    public async Task a_node_waiting_for_its_turn_is_healthy_and_the_probe_builds_no_daemon()
    {
        using var node = buildHost(true);
        await startWithAnIdleTenantAsync(node, true);
        await waitForAsync(async () => await ageOfTheTenantRowAsync(true) > Threshold + 500.Milliseconds(),
            "the tenant's row to be older than the threshold");

        // Has a coordinator that was given nothing to run
        using var standby = Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddMartenStore<IIdleTenantStore>(opts => configure(opts, true)).AddAsyncDaemon(DaemonMode.HotCold);
                services.AddSingleton<StandbyCoordinator>();
                services.AddSingleton<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IIdleTenantStore>>(s =>
                    s.GetRequiredService<StandbyCoordinator>());
                services.AddHealthChecks()
                    .AddMartenHighWaterHealthCheck<IIdleTenantStore>(Threshold, autoRestart: true);
            })
            .Build();

        var report = await probeAsync(standby);
        report.Status.ShouldBe(HealthStatus.Healthy, describe(report));
        describe(report).ShouldContain("were not judged");
        standby.Services.GetRequiredService<StandbyCoordinator>().DaemonsBuilt.ShouldBe(0);

        await node.StopAsync();
    }

    [Fact]
    public async Task without_tenant_partitioning_a_process_without_a_daemon_still_judges_the_mark()
    {
        // The store-global mark is judged by the events behind it, which any process can read
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                {
                    opts.Connection(ConnectionSource.ConnectionString);
                    opts.DatabaseSchemaName = "hw_not_partitioned";
                    opts.Projections.Subscribe(new Bug5705Subscription());
                    opts.Projections.AsyncMode = DaemonMode.Solo;
                });
                services.AddHealthChecks().AddMartenHighWaterHealthCheck(300.Milliseconds());
            })
            .Build();

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.Advanced.Clean.CompletelyRemoveAllAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new Bug5705Event(), new Bug5705Event(), new Bug5705Event());
            await session.SaveChangesAsync();
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand(
                    "insert into hw_not_partitioned.mt_event_progression (name, last_seq_id, last_updated) values ('HighWaterMark', 1, now())")
                .ExecuteNonQueryAsync();
        }

        var first = await probeAsync(host);
        first.Status.ShouldBe(HealthStatus.Healthy);
        describe(first).ShouldNotContain("not judged");

        await Task.Delay(500.Milliseconds());
        var second = await probeAsync(host);
        second.Status.ShouldBe(HealthStatus.Unhealthy);
        describe(second).ShouldContain("has been stuck at 1");
    }

    private static string describe(HealthReport report)
    {
        var text = "";
        foreach (var entry in report.Entries) text += $"{entry.Key}: {entry.Value.Status} {entry.Value.Description}\n";
        return text;
    }

    public class StandbyCoordinator: ProjectionCoordinator<IIdleTenantStore>
    {
        public StandbyCoordinator(IIdleTenantStore store, ILogger<ProjectionCoordinator> logger): base(store, logger)
        {
        }

        public int DaemonsBuilt => ResolvedDaemons().Count;
    }

    private class RestartCounter: IObserver<ShardState>
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(ShardState value)
        {
            if (value.ShardName == ShardState.HighWaterMark && value.Action == ShardAction.Restarted)
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
