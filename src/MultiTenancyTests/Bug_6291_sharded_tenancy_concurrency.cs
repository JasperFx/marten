#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core.MultiTenancy;
using Weasel.Postgresql;
using Weasel.Postgresql.Connections;
using Weasel.Postgresql.Migrations;
using Weasel.Postgresql.Tables;

namespace MultiTenancyTests;

/// <summary>
/// Three shard databases with unique names, shared by the tests in <see cref="Bug_6291_sharded_tenancy_concurrency"/>
/// and dropped when the class is done. Each test isolates itself further with its own control schema.
/// </summary>
public class Bug6291ShardFixture: IAsyncLifetime
{
    private readonly string _prefix = "m6291_" + Guid.NewGuid().ToString("N")[..10];

    public string[] Shards => [_prefix + "_a", _prefix + "_b", _prefix + "_c"];

    public Dictionary<string, string> ConnectionStrings { get; } = new(StringComparer.Ordinal);

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();

        foreach (var name in Shards)
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
            ConnectionStrings[name] =
                new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = name }.ConnectionString;
        }
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();

        foreach (var name in Shards)
        {
            await conn.CreateCommand($"drop database if exists {name} with (force)").ExecuteNonQueryAsync();
        }
    }
}

public class Bug6291Doc
{
    public Guid Id { get; set; }
}

/// <summary>
/// #6291: <see cref="ShardedTenancy"/> changed its caches from request threads without synchronization. A burst of
/// first tenant resolutions seeded the pool once per caller and built several <see cref="MartenDatabase"/>s for one
/// shard; the loser of a concurrent shard load was disposed along with the data source it shared with the winner;
/// and a disable or removal racing a resolution could leave the tenant cached.
/// </summary>
public class Bug_6291_sharded_tenancy_concurrency: IClassFixture<Bug6291ShardFixture>, IAsyncLifetime
{
    private readonly Bug6291ShardFixture _fixture;
    private readonly string _controlSchema = "m6291_ctl_" + Guid.NewGuid().ToString("N")[..10];
    private readonly List<DocumentStore> _stores = new();

    public Bug_6291_sharded_tenancy_concurrency(Bug6291ShardFixture fixture)
    {
        _fixture = fixture;
    }

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand($"drop schema if exists {_controlSchema} cascade").ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Builds a new data source on every call, unlike Marten's default factory, which caches one per connection
    /// string. With this one, every extra MartenDatabase built for a shard shows up as an extra data source.
    /// </summary>
    private class RecordingDataSourceFactory: INpgsqlDataSourceFactory
    {
        public ConcurrentQueue<(string Database, NpgsqlDataSource DataSource)> Created { get; } = new();

        public NpgsqlDataSource Create(string connectionString)
        {
            var dataSource = NpgsqlDataSource.Create(connectionString);
            Created.Enqueue((new NpgsqlConnectionStringBuilder(connectionString).Database!, dataSource));
            return dataSource;
        }
    }

    private DocumentStore buildStore(bool seedPool, INpgsqlDataSourceFactory? dataSourceFactory = null)
    {
        var store = DocumentStore.For(opts =>
        {
            opts.MultiTenantedWithShardedDatabases(x =>
            {
                x.ConnectionString = ConnectionSource.ConnectionString;
                x.SchemaName = _controlSchema;
                x.PartitionSchemaName = "tenants";

                if (seedPool)
                {
                    foreach (var (dbName, connStr) in _fixture.ConnectionStrings)
                    {
                        x.AddDatabase(dbName, connStr);
                    }
                }
            });

            if (dataSourceFactory != null)
            {
                opts.DataSourceFactory(dataSourceFactory);
            }

            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.DisableNpgsqlLogging = true;
            opts.RegisterDocumentType<Bug6291Doc>();
        });

        _stores.Add(store);
        return store;
    }

    // Each store keeps a connection pool per shard, and every racing resolution holds connections while it waits
    // on an advisory lock. CI's Postgres has the stock 100 connections, shared by two test workers, so the bursts
    // here stay small and a test's earlier attempts give their pools back before the next one starts.
    private async Task disposeAsync(DocumentStore store)
    {
        _stores.Remove(store);
        await store.DisposeAsync();
    }

    /// <summary>
    /// Runs every action at once, on threads released together by a barrier, and rethrows the first failure.
    /// </summary>
    private static void allAtOnce(IReadOnlyList<Func<Task>> actions)
    {
        using var start = new Barrier(actions.Count);
        var failures = new ConcurrentQueue<Exception>();

        var threads = actions.Select(action => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                action().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();

        if (failures.TryDequeue(out var failure))
        {
            throw new AggregateException(failure);
        }
    }

    private async Task<Dictionary<string, string>> activeAssignmentsAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand(
            $"select tenant_id, database_id from {_controlSchema}.{TenantAssignmentTable.TableName} where {MartenTenantAssignmentTable.DisabledColumn} = false");
        await using var reader = await cmd.ExecuteReaderAsync();

        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            assignments[reader.GetString(0)] = reader.GetString(1);
        }

        return assignments;
    }

    [Fact]
    public async Task concurrent_first_resolutions_build_one_database_per_shard()
    {
        var tenantIds = Enumerable.Range(0, 10).Select(i => $"burst_{i:00}").ToArray();

        // The duplicate needs two seedings to overlap, which one store does about one time in five; twenty do nearly
        // always.
        // Later attempts find the tenants assigned already, and still seed on their first resolutions.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var factory = new RecordingDataSourceFactory();
            var store = buildStore(seedPool: true, factory);
            var tenancy = (ShardedTenancy)store.Options.Tenancy;

            // Every one of them is this store's first tenant resolution, so every one of them seeds the pool
            allAtOnce(tenantIds.Select(tenantId => (Func<Task>)(async () => await tenancy.GetTenantAsync(tenantId)))
                .ToArray());

            // One data source per shard: a second one means a second MartenDatabase was built for that shard
            foreach (var shard in _fixture.Shards)
            {
                factory.Created.Count(x => x.Database == shard).ShouldBe(1, $"data sources built for {shard}");
            }

            // Every tenant resolves to the one instance the store keeps for its shard
            var resolved = new List<IMartenDatabase>();
            foreach (var tenantId in tenantIds)
            {
                resolved.Add((await tenancy.GetTenantAsync(tenantId)).Database);
            }

            foreach (var group in resolved.GroupBy(x => x.Identifier))
            {
                var kept = await tenancy.FindOrCreateDatabase(group.Key);
                group.ShouldAllBe(x => ReferenceEquals(x, kept));
            }

            // And the descriptor reports each tenant exactly once, on one descriptor per shard
            var usage = await tenancy.DescribeDatabasesAsync(CancellationToken.None);
            usage.Databases.Select(x => x.DatabaseName).OrderBy(x => x)
                .ShouldBe(_fixture.Shards.OrderBy(x => x).ToArray());
            usage.Databases.SelectMany(x => x.TenantIds).OrderBy(x => x)
                .ShouldBe(tenantIds.OrderBy(x => x).ToArray());

            await disposeAsync(store);
        }
    }

    [Fact]
    public async Task concurrent_first_resolutions_on_a_store_that_has_not_loaded_the_pool_leave_every_shard_usable()
    {
        // Store 1 assigns the tenants. Store 2 is not given the pool, so each first resolution loads its tenant's
        // shard. That used to build one MartenDatabase per caller and dispose the losers, and with Marten's default
        // data source factory a loser's data source is the winner's.
        var admin = buildStore(seedPool: true);
        var tenantIds = Enumerable.Range(0, 8).Select(i => $"cold_{i:00}").ToArray();
        foreach (var tenantId in tenantIds)
        {
            await admin.Advanced.AddTenantToShardAsync(tenantId, CancellationToken.None);
        }

        // Two loads of one shard have to overlap, which one cold store does about a third of the time
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var store = buildStore(seedPool: false);
            var tenancy = (ShardedTenancy)store.Options.Tenancy;

            allAtOnce(tenantIds.Select(tenantId => (Func<Task>)(async () => await tenancy.GetTenantAsync(tenantId)))
                .ToArray());

            foreach (var tenantId in tenantIds)
            {
                await using var session = store.QuerySession(tenantId);
                (await session.Query<Bug6291Doc>().CountAsync()).ShouldBe(0);
            }

            await disposeAsync(store);
        }
    }

    [Fact]
    public async Task disable_or_remove_concurrent_with_resolution_never_resurrects_a_tenant()
    {
        var store = buildStore(seedPool: true);
        var tenancy = (ShardedTenancy)store.Options.Tenancy;

        // Warm up the store: schema checks and seeding are done before the first round
        await tenancy.BuildDatabases();

        for (var round = 0; round < 50; round++)
        {
            // Assigns the round's tenants, so that the store under test has not resolved any of them yet. A new one
            // each round, disposed straight away, so its pools are not held through the race.
            var admin = buildStore(seedPool: true);
            var tenantIds = Enumerable.Range(0, 4).Select(i => $"r{round:00}_{i}").ToArray();
            foreach (var tenantId in tenantIds)
            {
                await admin.Advanced.AddTenantToShardAsync(tenantId, CancellationToken.None);
            }

            await disposeAsync(admin);

            var disabled = tenantIds.Where((_, i) => i % 2 == 0).ToArray();
            var removed = tenantIds.Where((_, i) => i % 2 == 1).ToArray();

            var actions = new List<Func<Task>>();
            foreach (var tenantId in tenantIds)
            {
                // Resolutions race the disable or removal of the same tenant, so they may legitimately throw
                actions.Add(async () =>
                {
                    try
                    {
                        await tenancy.GetTenantAsync(tenantId);
                    }
                    catch (UnknownTenantIdException)
                    {
                    }
                });
            }

            foreach (var tenantId in disabled) actions.Add(() => tenancy.DisableTenantAsync(tenantId));
            foreach (var tenantId in removed) actions.Add(() => tenancy.RemoveTenantAsync(tenantId, CancellationToken.None).AsTask());

            // The descriptor re-reads and re-caches every active assignment
            actions.Add(async () => await tenancy.DescribeDatabasesAsync(CancellationToken.None));
            actions.Add(async () => await tenancy.DescribeDatabasesAsync(CancellationToken.None));

            allAtOnce(actions);

            // Whatever the order, nothing this store caches may be missing from the active assignments
            var active = await activeAssignmentsAsync();

            foreach (var cached in ((ITenantedSource<string>)tenancy).AllActiveByTenant())
            {
                active.ShouldContainKey(cached.TenantId, $"round {round}: {cached.TenantId} is cached but not active");
            }

            foreach (var shard in _fixture.Shards)
            {
                var database = (MartenDatabase)await tenancy.FindOrCreateDatabase(shard);
                string[] tenantIdsOnShard;
                lock (database.TenantIds)
                {
                    tenantIdsOnShard = database.TenantIds.ToArray();
                }

                foreach (var tenantId in tenantIdsOnShard)
                {
                    active.ShouldContainKey(tenantId, $"round {round}: {tenantId} is in {shard}'s TenantIds but not active");
                }
            }

            // A disabled tenant has to stay refused
            foreach (var tenantId in disabled)
            {
                await Should.ThrowAsync<DisabledTenantException>(async () => await tenancy.GetTenantAsync(tenantId));
            }
        }
    }
}
