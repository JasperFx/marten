#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using Marten.Events.Daemon;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace Marten.AspNetCore.Testing;

public interface IBug6294Store: IDocumentStore;

/// <summary>
/// https://github.com/JasperFx/marten/issues/6294. The high-water check's auto-restart looked up the last
/// restart, restarted, and only then recorded it, so concurrent probes (/health and /ready at once) all found no
/// recent restart and all restarted the agent.
/// </summary>
public class Bug_6294_concurrent_probes_restart_the_high_water_agent_once
{
    private const string Schema = "bug_6294_high_water";
    private const int Probes = 4;

    /// <summary>
    /// Holds each caller until every probe has arrived, or a second has passed, so probes that all get this far
    /// overlap for certain. Counts the restarts the daemons it hands out are asked for.
    /// </summary>
    private sealed class GatheringCoordinator: Marten.Events.Daemon.Coordination.IProjectionCoordinator<IBug6294Store>
    {
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        private int _restarts;

        public int Restarts => Volatile.Read(ref _restarts);

        public async ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
        {
            if (Interlocked.Increment(ref _arrived) == Probes) _allArrived.TrySetResult();
            await Task.WhenAny(_allArrived.Task, Task.Delay(1.Seconds()));

            var daemon = DispatchProxy.Create<IProjectionDaemon, RestartCountingDaemon>();
            ((RestartCountingDaemon)(object)daemon).OnRestart = () => Interlocked.Increment(ref _restarts);
            return daemon;
        }

        public IProjectionDaemon DaemonForMainDatabase() => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync() => throw new NotSupportedException();

        public Task PauseAsync() => Task.CompletedTask;

        public Task ResumeAsync() => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public class RestartCountingDaemon: DispatchProxy
    {
        public Action OnRestart { get; set; } = () => { };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IProjectionDaemon.RestartHighWaterAgentAsync))
            {
                OnRestart();
                return Task.CompletedTask;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    // Puts a stalled agent on the store: events past a high-water row that will not move
    private static async Task stallAsync(IDocumentStore store)
    {
        await store.Advanced.Clean.CompletelyRemoveAllAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var session = store.LightweightSession())
        {
            for (var i = 0; i < 5; i++)
            {
                session.Events.StartStream(Guid.NewGuid(), new Bug5705Event());
            }

            await session.SaveChangesAsync();
        }

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(
                $"insert into {store.Options.Events.DatabaseSchemaName}.mt_event_progression (name, last_seq_id, last_updated) " +
                "values ('HighWaterMark', 1, now()) " +
                "on conflict (name) do update set last_seq_id = excluded.last_seq_id")
            .ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task concurrent_probes_of_a_stalled_agent_restart_it_once()
    {
        var threshold = 200.Milliseconds();
        var coordinator = new GatheringCoordinator();

        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMartenStore<IBug6294Store>(opts =>
                    {
                        opts.Connection(ConnectionSource.ConnectionString);
                        opts.DatabaseSchemaName = Schema;
                        opts.Projections.Subscribe(new Bug5705Subscription());
                    })
                    .AddAsyncDaemon(DaemonMode.Solo);

                // Registered last, so it is the one resolved for this store
                services.AddSingleton<Marten.Events.Daemon.Coordination.IProjectionCoordinator<IBug6294Store>>(
                    coordinator);

                services.AddHealthChecks()
                    .AddMartenHighWaterHealthCheck<IBug6294Store>(staleThreshold: threshold, autoRestart: true);
            })
            .Build();

        await stallAsync(host.Services.GetRequiredService<IBug6294Store>());

        // The gap heuristic needs two readings a threshold apart: the first notes the stuck mark
        var health = host.Services.GetRequiredService<HealthCheckService>();
        await health.CheckHealthAsync();
        await Task.Delay(threshold + 100.Milliseconds());

        var reports = await Task.WhenAll(Enumerable.Range(0, Probes)
            .Select(_ => Task.Run(() => health.CheckHealthAsync())));

        reports.ShouldAllBe(x => x.Status == HealthStatus.Unhealthy);
        coordinator.Restarts.ShouldBe(1);
    }
}
