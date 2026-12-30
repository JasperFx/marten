#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace DaemonTests.Switchover;

/// <summary>
///     marten#6519: every database of a store switches by itself. One that can't goes on with its live tables, and is asked
///     again on its own.
/// </summary>
public class switching_over_with_a_database_per_tenant: IAsyncLifetime
{
    private const string Schema = "switchover_databases";
    private const string Projection = "Hauls";
    private static readonly string[] _tenants = ["red", "blue"];
    private readonly Dictionary<string, string> _connections = new();
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        HaulProjection.Code = "old";
        await using var admin = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await admin.OpenAsync(Cancellation);
        foreach (var tenant in _tenants)
        {
            var name = "switchover_" + tenant;
            if (!await admin.DatabaseExists(name, Cancellation)) await new DatabaseSpecification().BuildDatabase(admin, name);
            _connections[tenant] = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = name }.ConnectionString;
            await using var conn = new NpgsqlConnection(_connections[tenant]);
            await conn.OpenAsync(Cancellation);
            foreach (var suffix in new[] { "", "_shadow", "_retired" }) await conn.DropSchemaAsync(Schema + suffix, Cancellation);
        }
    }

    public ValueTask DisposeAsync() => default;

    private static async Task appendAsync(IDocumentStore store)
    {
        foreach (var tenant in _tenants)
        {
            await using var session = store.LightweightSession(tenant);
            for (var i = 0; i < 20; i++) session.Events.StartStream(Guid.NewGuid(), new HaulStarted("a"), new HaulMoved("a", 1), new HaulMoved("b", 2));
            await session.SaveChangesAsync(Cancellation);
        }
    }

    private static async Task untilAsync(Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            clock.Elapsed.ShouldBeLessThan(60.Seconds());
            await Task.Delay(50, Cancellation);
        }
    }

    private static async Task<IReadOnlyList<Haul>> haulsAsync(IDocumentStore store, string tenant)
    {
        await using var session = store.QuerySession(tenant);
        return await session.Query<Haul>().ToListAsync(Cancellation);
    }

    [Fact]
    public async Task one_database_switches_and_the_other_goes_on()
    {
        using var store = DocumentStore.For(opts =>
        {
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.MultiTenantedDatabases(x =>
            {
                foreach (var tenant in _tenants) x.AddSingleTenantDatabase(_connections[tenant], tenant);
            });
            opts.Projections.Add(new HaulProjection(), ProjectionLifecycle.Async);
            opts.Projections.EnableSwitchover = true;
            opts.Projections.Switchover.OlderTransactionTimeout = 1.Seconds();
            opts.Projections.SwitchoverPolling.Idle = 250.Milliseconds();
            opts.Projections.SwitchoverPolling.Active = 100.Milliseconds();
            opts.Projections.SwitchoverPolling.Switching = 50.Milliseconds();
            opts.Projections.SwitchoverPolling.Report = 500.Milliseconds();
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await appendAsync(store);

        var daemons = new List<IProjectionDaemon>();
        try
        {
            foreach (var tenant in _tenants)
            {
                daemons.Add(await store.BuildProjectionDaemonAsync(tenant));
                await daemons[^1].StartAllAsync();
            }

            var switchovers = ((IEventStore)store).ProjectionSwitchovers();
            foreach (var tenant in _tenants) await untilAsync(async () => (await haulsAsync(store, tenant)).Count(x => x is { Code: "old", Count: 2 }) == 20);
            HaulProjection.Code = "new";
            var started = await switchovers.StartAsync(Projection, token: Cancellation);
            started.Select(x => x.Succeeded).ShouldBe([true, true]);
            started.Select(x => x.Database).Distinct().Count().ShouldBe(2);
            await untilAsync(async () => (await switchovers.ReadStatusAsync(Projection, token: Cancellation)).All(x => x is { Ready: true, LastComparison: not null }));

            // A report in one of the two databases, which began before the switch and still sees the old tables
            ProjectionSwitchoverResult refused;
            await using (var report = new NpgsqlConnection(_connections["blue"]))
            {
                await report.OpenAsync(Cancellation);
                await using var transaction = await report.BeginTransactionAsync(IsolationLevel.RepeatableRead, Cancellation);
                await using var command = new NpgsqlCommand($"select count(*) from {Schema}.mt_streams", report, transaction);
                await command.ExecuteScalarAsync(Cancellation);

                var results = await switchovers.SwitchAsync(Projection, token: Cancellation);
                results.Count(x => x.Succeeded).ShouldBe(1);
                refused = results.Single(x => !x.Succeeded);
                refused.Problems.ShouldContain(x => x.Code == "old-snapshot");
            }

            (await haulsAsync(store, "red")).ShouldAllBe(x => x.Code == "new");
            (await haulsAsync(store, "blue")).ShouldAllBe(x => x.Code == "old");

            // The live shards of both go on
            await appendAsync(store);
            foreach (var tenant in _tenants) await untilAsync(async () => (await haulsAsync(store, tenant)).Count(x => x.Count == 2) == 40);

            (await switchovers.SwitchAsync(Projection, databaseIdentifier: refused.Database, token: Cancellation)).Single().Succeeded.ShouldBeTrue();
            foreach (var tenant in _tenants)
            {
                var hauls = await haulsAsync(store, tenant);
                hauls.Count.ShouldBe(40);
                hauls.ShouldAllBe(x => x.Code == "new" && x.Count == 2);
            }
        }
        finally
        {
            foreach (var daemon in daemons)
            {
                await daemon.StopAllAsync();
                daemon.Dispose();
            }
        }
    }
}
