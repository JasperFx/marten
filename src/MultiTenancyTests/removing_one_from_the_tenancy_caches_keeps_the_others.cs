using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events.Daemon.Coordination;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace MultiTenancyTests;

/// <summary>
///     ImHashMap.Remove() can lose other keys along with the one it removes (dadhi/ImTools#66, jasperfx#1517). That
///     takes a map that lost and regained some keys before, so these tests first look for names that it happens to:
///     the hash of a string is different in every process.
/// </summary>
public class a_daemon_that_leaves_the_coordinator_leaves_the_others
{
    [Fact]
    public async Task every_other_database_keeps_its_daemon()
    {
        var databases = NamesThatRemoveLoses.Find();

        await using var store = DocumentStore.For(opts => opts.MultiTenantedDatabases(x =>
        {
            foreach (var database in databases.Names)
            {
                // Nothing connects to these
                x.AddMultipleTenantDatabase($"Host=localhost;Database={database};Username=nobody", database);
            }
        }));

        await using var coordinator = new Coordinator(store);

        var daemons = new Dictionary<string, IProjectionDaemon>();
        foreach (var name in databases.Names)
        {
            daemons[name] = await coordinator.DaemonForDatabase(name);
        }

        foreach (var name in databases.Removals)
        {
            coordinator.Forget(name).ShouldBeSameAs(daemons[name]);

            // A second daemon for a database would run next to the one that nobody can find any more
            foreach (var other in databases.Names.Where(x => x != name))
            {
                (await coordinator.DaemonForDatabase(other)).ShouldBeSameAs(daemons[other],
                    $"{other} got another daemon when {name} left");
            }

            daemons[name] = await coordinator.DaemonForDatabase(name);
        }
    }

    private class Coordinator(IDocumentStore store): ProjectionCoordinator(store, NullLogger<ProjectionCoordinator>.Instance)
    {
        public IProjectionDaemon? Forget(string database)
        {
            TryRemoveResolvedDaemon(database, out var daemon);
            return daemon;
        }
    }
}

/// <inheritdoc cref="a_daemon_that_leaves_the_coordinator_leaves_the_others" />
[Collection("sharded-tenancy")]
public class disabling_a_tenant_of_a_sharded_store_keeps_the_others(ShardedTenancyFixture fixture): IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync("sharded");

        foreach (var connectionString in fixture.ConnectionStrings.Values)
        {
            await using var database = new NpgsqlConnection(connectionString);
            await database.OpenAsync();
            await database.DropSchemaAsync("tenants");
            await ShardedTenancyFixture.cleanMartenObjectsInPublicSchema(database);
        }
    }

    public ValueTask DisposeAsync() => default;

    [Fact]
    public async Task every_other_tenant_stays_active()
    {
        var token = TestContext.Current.CancellationToken;
        var tenants = NamesThatRemoveLoses.Find();

        await using var store = DocumentStore.For(opts => opts.MultiTenantedWithShardedDatabases(x =>
        {
            x.ConnectionString = ConnectionSource.ConnectionString;
            x.SchemaName = "sharded";
            x.PartitionSchemaName = "tenants";
            foreach (var (name, connectionString) in fixture.ConnectionStrings) x.AddDatabase(name, connectionString);
        }));

        var source = (IDynamicTenantSource<string>)store.Options.Tenancy;
        foreach (var name in tenants.Names) await source.AddTenantAsync(name, token);

        foreach (var name in tenants.Removals)
        {
            await source.DisableTenantAsync(name);

            source.AllActiveByTenant().Select(x => x.TenantId)
                .ShouldBe(tenants.Names.Where(x => x != name), ignoreOrder: true, $"after {name} was disabled");

            await source.EnableTenantAsync(name);
            await store.Options.Tenancy.GetTenantAsync(name);
        }
    }
}

/// <summary>
///     The same as <see cref="disabling_a_tenant_of_a_sharded_store_keeps_the_others" />, when the tenant is disabled
///     by another node and this one only learns of it when it reads the assignments again.
/// </summary>
/// <inheritdoc cref="a_daemon_that_leaves_the_coordinator_leaves_the_others" />
[Collection("sharded-tenancy")]
public class a_tenant_disabled_by_another_node_leaves_the_others(ShardedTenancyFixture fixture): IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync("sharded");

        foreach (var connectionString in fixture.ConnectionStrings.Values)
        {
            await using var database = new NpgsqlConnection(connectionString);
            await database.OpenAsync();
            await database.DropSchemaAsync("tenants");
            await ShardedTenancyFixture.cleanMartenObjectsInPublicSchema(database);
        }
    }

    public ValueTask DisposeAsync() => default;

    private DocumentStore buildStore() => DocumentStore.For(opts => opts.MultiTenantedWithShardedDatabases(x =>
    {
        x.ConnectionString = ConnectionSource.ConnectionString;
        x.SchemaName = "sharded";
        x.PartitionSchemaName = "tenants";
        foreach (var (name, connectionString) in fixture.ConnectionStrings) x.AddDatabase(name, connectionString);
    }));

    [Fact]
    public async Task every_other_tenant_stays_active_on_this_node()
    {
        var token = TestContext.Current.CancellationToken;
        var tenants = NamesThatRemoveLoses.Find();

        await using var other = buildStore();
        var otherSource = (IDynamicTenantSource<string>)other.Options.Tenancy;
        foreach (var name in tenants.Names) await otherSource.AddTenantAsync(name, token);

        await using var store = buildStore();
        var tenancy = (ShardedTenancy)store.Options.Tenancy;
        var source = (IDynamicTenantSource<string>)tenancy;
        foreach (var name in tenants.Names) await tenancy.GetTenantAsync(name);

        foreach (var name in tenants.Removals)
        {
            await otherSource.DisableTenantAsync(name);

            // Reads the assignments again, and lets go of the tenant the other node disabled
            await tenancy.DescribeDatabasesAsync(token);

            source.AllActiveByTenant().Select(x => x.TenantId)
                .ShouldBe(tenants.Names.Where(x => x != name), ignoreOrder: true, $"after {name} was disabled");

            await otherSource.EnableTenantAsync(name);
            await tenancy.DescribeDatabasesAsync(token);
        }
    }
}

internal record NamesThatRemoveLoses(string[] Names, string[] Removals)
{
    /// <summary>
    ///     Names, and an order to remove and add them back in, with which ImHashMap.Remove() loses one that was not
    ///     removed. About 1 in 80 sets of 30 names has one. Once ImTools has fixed Remove() any set will do.
    /// </summary>
    public static NamesThatRemoveLoses Find()
    {
        var found = new NamesThatRemoveLoses([], []);
        for (var seed = 0; seed < 10_000; seed++)
        {
            var random = new Random(seed);
            var names = Enumerable.Range(0, 30).Select(x => $"n{seed}_{x}").ToArray();
            var order = names.OrderBy(_ => random.Next()).ToArray();
            found = new NamesThatRemoveLoses(names, order);

            var map = names.Aggregate(ImHashMap<string, string>.Empty, (x, name) => x.AddOrUpdate(name, name));
            for (var i = 0; i < order.Length; i++)
            {
                map = map.Remove(order[i]);
                if (names.Any(x => x != order[i] && !map.TryFind(x, out _)))
                {
                    return found with { Removals = order[..(i + 1)] };
                }

                map = map.AddOrUpdate(order[i], order[i]);
            }
        }

        return found with { Removals = found.Removals[..5] };
    }
}
