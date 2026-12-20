#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6354: with <c>UseListenNotifyForEventAppends</c>, every daemon got a <c>PostgresqlListenWakeup</c> that
///     opens a dedicated <c>LISTEN mt_events_appended</c> connection, and nothing ever disposed it. Each stopped
///     host left one idle session per database behind until the process ended. Each store here connects with its
///     own <c>application_name</c>, so <c>pg_stat_activity</c> shows only its own listeners however many other
///     tests share the server.
/// </summary>
public class Bug_6354_listen_wakeup_is_disposed
{
    public record Bug6354Started(Guid Id);

    public class Bug6354Aggregate
    {
        public Guid Id { get; set; }

        public static Bug6354Aggregate Create(Bug6354Started e) => new() { Id = e.Id };
    }

    public class Bug6354Projection: SingleStreamProjection<Bug6354Aggregate, Guid>;

    private static string connectionStringFor(string applicationName)
        => new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            ApplicationName = applicationName
        }.ConnectionString;

    private static string uniqueApplicationName(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..40];

    private static async Task<long> listenersAsync(string applicationName)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "select count(*) from pg_stat_activity where datname = current_database() and application_name = @app and query like 'LISTEN mt_events_appended%'";
        cmd.Parameters.AddWithValue("app", applicationName);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // pg_stat_activity trails a closed connection by a moment, so poll rather than read it once
    private static async Task<long> waitForListenersAsync(string applicationName, long expected)
    {
        var watch = Stopwatch.StartNew();
        var count = await listenersAsync(applicationName);
        while (count != expected && watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(100);
            count = await listenersAsync(applicationName);
        }

        return count;
    }

    private static void configure(StoreOptions opts)
    {
        opts.DatabaseSchemaName = "bug6354";
        opts.Events.UseListenNotifyForEventAppends = true;
        opts.Projections.Add<Bug6354Projection>(ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task the_listen_connection_is_closed_when_the_host_stops()
    {
        var application = uniqueApplicationName("bug6354_host");

        var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                {
                    opts.Connection(connectionStringFor(application));
                    configure(opts);
                }).AddAsyncDaemon(DaemonMode.Solo);
            })
            .StartAsync();

        // The daemon really is listening, or the assertion below would pass for the wrong reason
        (await waitForListenersAsync(application, 1)).ShouldBe(1);

        await host.StopAsync();
        host.Dispose();

        (await waitForListenersAsync(application, 0)).ShouldBe(0);
    }

    [Fact]
    public async Task each_database_closes_its_own_listen_connection_when_the_host_stops()
    {
        var first = uniqueApplicationName("bug6354_a");
        var second = uniqueApplicationName("bug6354_b");

        var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                {
                    opts.MultiTenantedDatabases(x =>
                    {
                        x.AddSingleTenantDatabase(connectionStringFor(first), "bug6354_a");
                        x.AddSingleTenantDatabase(connectionStringFor(second), "bug6354_b");
                    });
                    configure(opts);
                }).AddAsyncDaemon(DaemonMode.Solo);
            })
            .StartAsync();

        // One listener per database: each daemon has its own wakeup on its own database
        (await waitForListenersAsync(first, 1)).ShouldBe(1);
        (await waitForListenersAsync(second, 1)).ShouldBe(1);

        await host.StopAsync();
        host.Dispose();

        (await waitForListenersAsync(first, 0)).ShouldBe(0);
        (await waitForListenersAsync(second, 0)).ShouldBe(0);
    }

    [Fact]
    public async Task disposing_a_daemon_closes_its_listen_connection_and_a_new_daemon_opens_one()
    {
        var application = uniqueApplicationName("bug6354_daemon");

        var store = DocumentStore.For(opts =>
        {
            opts.Connection(connectionStringFor(application));
            configure(opts);
        });

        IProjectionDaemon? second = null;
        try
        {
            var first = await store.BuildProjectionDaemonAsync();
            await first.StartAllAsync();
            (await waitForListenersAsync(application, 1)).ShouldBe(1);

            // Through the interface, the way a coordinator disposes the daemons it built
            ((IDisposable)first).Dispose();
            (await waitForListenersAsync(application, 0)).ShouldBe(0);

            // Disposing twice is harmless
            first.Dispose();

            // A daemon built again for the same database, as after a HotCold handover, listens again
            second = await store.BuildProjectionDaemonAsync();
            await second.StartAllAsync();
            (await waitForListenersAsync(application, 1)).ShouldBe(1);

            // A daemon nobody disposed still loses its listener with the store that built it
            await store.DisposeAsync();
            (await waitForListenersAsync(application, 0)).ShouldBe(0);
        }
        finally
        {
            second?.Dispose();
            await store.DisposeAsync();
        }
    }
}
