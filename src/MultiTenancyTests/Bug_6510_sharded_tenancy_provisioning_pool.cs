#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace MultiTenancyTests;

public class Bug6510Doc
{
    public Guid Id { get; set; }
}

/// <summary>
///     #6510: many first writes for new tenants arriving at once on a sharded store.
/// </summary>
/// <remarks>
///     Sharded tenancy provisions a tenant the first time it sees it. Assigning it waits for the registry's advisory lock
///     on a control database connection, and creating its partitions waits for the shard's provisioning lock on a shard
///     connection and then does the DDL on another one. When every provisioner opens its connection first and then waits
///     for the lock, the waiters hold the pool while the one holding the lock needs another connection to finish, so more
///     new tenants than <c>Maximum Pool Size</c> at once run the pool dry and fail with a pool timeout. The pools are
///     kept tiny here, and have names of their own, so that the shape is certain rather than a matter of load.
/// </remarks>
public class Bug_6510_sharded_tenancy_provisioning_pool: IAsyncLifetime
{
    private const int MaxPoolSize = 3;
    private const int NewTenants = 12;

    private readonly string _database = "m6510_" + Guid.NewGuid().ToString("N")[..10];
    private readonly string _controlSchema = "m6510_ctl_" + Guid.NewGuid().ToString("N")[..10];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync(Token);
        await new DatabaseSpecification().BuildDatabase(conn, _database);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($"drop schema if exists {_controlSchema} cascade").ExecuteNonQueryAsync();
        }

        await using (var admin = new NpgsqlConnection(ConnectionSource.AdminConnectionString))
        {
            await admin.OpenAsync();
            await admin.CreateCommand($"drop database if exists {_database} with (force)").ExecuteNonQueryAsync();
        }
    }

    // A pool of its own: the application name keeps every other pool in the process out of it
    private static string tinyPool(string connectionString, string name) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = MaxPoolSize,
            ApplicationName = $"{name}_{Guid.NewGuid():N}",
            // Long enough for a fair turn, short enough that an exhausted pool fails the test quickly
            Timeout = 10
        }.ConnectionString;

    [Fact]
    public async Task more_concurrent_new_tenants_than_the_pool_holds_all_save()
    {
        var shard = tinyPool(
            new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = _database }
                .ConnectionString, "m6510_shard");

        await using var store = DocumentStore.For(opts =>
        {
            opts.MultiTenantedWithShardedDatabases(x =>
            {
                x.ConnectionString = tinyPool(ConnectionSource.ConnectionString, "m6510_control");
                x.SchemaName = _controlSchema;
                x.PartitionSchemaName = "tenants";
                x.AddDatabase(_database, shard);
            });

            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.DisableNpgsqlLogging = true;
            opts.RegisterDocumentType<Bug6510Doc>();
        });

        var tenants = Enumerable.Range(0, NewTenants).Select(i => $"m6510_tenant_{i:00}").ToArray();
        var ids = tenants.ToDictionary(t => t, _ => Guid.NewGuid());

        using var go = new Barrier(NewTenants);
        var saves = tenants.Select(tenant => Task.Run(async () =>
        {
            go.SignalAndWait(Token);

            await using var session = store.LightweightSession(tenant);
            session.Store(new Bug6510Doc { Id = ids[tenant] });
            await session.SaveChangesAsync(Token);
        }, Token)).ToArray();

        // Every save, not just the first failure, so a red run shows how many the pool turned away
        var failures = new List<Exception>();
        foreach (var save in saves)
        {
            try
            {
                await save;
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        failures.ShouldBeEmpty(
            $"{failures.Count} of {NewTenants} failed: " +
            string.Join(Environment.NewLine, failures.Select(x => x.GetType().Name + ": " + x.Message).Distinct()));

        foreach (var tenant in tenants)
        {
            await using var query = store.QuerySession(tenant);
            (await query.LoadAsync<Bug6510Doc>(ids[tenant], Token)).ShouldNotBeNull();
        }
    }
}
