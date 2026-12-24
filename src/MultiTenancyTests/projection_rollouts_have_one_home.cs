using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace MultiTenancyTests;

/// <summary>
///     #6420: the rollout state of a projection version is stored once for a whole store, in a database that every node
///     finds by itself. Per tenancy: that a release lands in one database only, that a store which knows more databases
///     finds it, and that the table is part of what the migrations of that database create.
/// </summary>
[Collection("multi-tenancy")]
public class projection_rollouts_have_one_home: IAsyncLifetime
{
    private const string Schema = "rollout_home";
    private const string MasterSchema = "rollout_home_master";
    private static readonly string[] Tenants = ["rollout_home_c", "rollout_home_a", "rollout_home_b"];

    private readonly Dictionary<string, string> _connections = new();
    private readonly string _maintenance =
        new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = "postgres" }.ConnectionString;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(Token);
            foreach (var tenant in Tenants)
            {
                _connections[tenant] = await TenantDatabases.CreateIfNotExistsAsync(conn, tenant);
            }

            await conn.DropSchemaAsync(MasterSchema, Token);
        }

        await dropAsync();
    }

    public async ValueTask DisposeAsync() => await dropAsync();

    private async Task dropAsync()
    {
        foreach (var connection in _connections.Values.Append(ConnectionSource.ConnectionString).Append(_maintenance))
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync(CancellationToken.None);
            await conn.DropSchemaAsync(Schema, CancellationToken.None);
        }
    }

    // The store as it is deployed with the first databases, or with one more
    private async Task<DocumentStore> storeAsync(string tenancy, int databases)
    {
        var tenants = Tenants.Take(databases).ToArray();
        var store = DocumentStore.For(opts =>
        {
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.Projections.Snapshot<HomeTally>(SnapshotLifecycle.Async, x => x.StartWhenReleased());

            switch (tenancy)
            {
                case "static":
                    opts.MultiTenantedDatabases(x =>
                    {
                        foreach (var tenant in tenants) x.AddSingleTenantDatabase(_connections[tenant], tenant);
                    });
                    break;
                case "static without a default":
                    opts.MultiTenantedDatabases(x =>
                    {
                        foreach (var tenant in tenants)
                        {
                            x.AddMultipleTenantDatabase(_connections[tenant], tenant).ForTenants(tenant + "1", tenant + "2");
                        }
                    });
                    break;
                case "master table":
                    opts.MultiTenantedDatabasesWithMasterDatabaseTable(ConnectionSource.ConnectionString, MasterSchema);
                    break;
                case "sharded":
                    opts.MultiTenantedWithShardedDatabases(x =>
                    {
                        x.ConnectionString = ConnectionSource.ConnectionString;
                        x.SchemaName = MasterSchema;
                        x.UseSmallestDatabaseAssignment();
                        foreach (var tenant in tenants) x.AddDatabase(tenant, _connections[tenant]);
                    });
                    break;
                case "single server":
                    opts.MultiTenantedWithSingleServer(_maintenance, x => x.WithTenants(tenants));
                    break;
            }
        });

        if (store.Tenancy is MasterTableTenancy master)
        {
            foreach (var tenant in tenants) await master.AddDatabaseRecordAsync(tenant, _connections[tenant]);
        }

        return store;
    }

    private async Task<Dictionary<string, long>> storedAsync()
    {
        var stored = new Dictionary<string, long>();
        foreach (var connection in _connections.Values.Append(ConnectionSource.ConnectionString).Append(_maintenance))
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync(Token);
            if ((await conn.ExistingTablesAsync("mt_event_projection_rollouts", [Schema], ct: Token)).Count == 0) continue;

            var count = (long)(await conn
                .CreateCommand($"select count(*) from {Schema}.mt_event_projection_rollouts")
                .ExecuteScalarAsync(Token))!;
            if (count > 0) stored[conn.Database] = count;
        }

        return stored;
    }

    public static TheoryData<string, string> Tenancies() => new()
    {
        { "static", "rollout_home_c" },
        { "static without a default", "rollout_home_c" },
        { "master table", new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString).Database! },
        { "sharded", new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString).Database! },
        { "single server", "postgres" }
    };

    [Theory]
    [MemberData(nameof(Tenancies))]
    public async Task a_release_is_stored_in_one_database_and_found_after_a_database_was_added(string tenancy, string home)
    {
        await using (var store = await storeAsync(tenancy, 2))
        {
            (await store.Advanced.ProjectionRollouts.AllAsync(Token)).ShouldHaveSingleItem()
                .State.ShouldBe(ProjectionRolloutState.Held);

            (await store.Advanced.ProjectionRollouts.ReleaseAsync(nameof(HomeTally), token: Token)).ShouldBeTrue();
        }

        (await storedAsync()).ShouldBe(new Dictionary<string, long> { [home] = 1 });

        await using var grown = await storeAsync(tenancy, 3);
        await grown.Advanced.ProjectionRollouts.RefreshAsync(Token);
        grown.Advanced.ProjectionRollouts.IsHeld(new(nameof(HomeTally))).ShouldBeFalse();
        (await grown.Advanced.ProjectionRollouts.ReleaseAsync(nameof(HomeTally), token: Token)).ShouldBeFalse();
        (await storedAsync()).ShouldBe(new Dictionary<string, long> { [home] = 1 });

        await grown.Advanced.Clean.CompletelyRemoveAllAsync(Token);
        (await storedAsync()).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Tenancies))]
    public async Task the_table_is_there_after_a_migration_and_does_not_drift(string tenancy, string home)
    {
        await using var store = await storeAsync(tenancy, 2);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var database = await new ProjectionRolloutStorage(store.Options).FindHomeAsync();
        await using (var conn = database.CreateConnection())
        {
            await conn.OpenAsync(Token);
            conn.Database.ShouldBe(home);
            (await conn.ExistingTablesAsync("mt_event_projection_rollouts", [Schema], ct: Token)).Count.ShouldBe(1);
        }

        foreach (var each in (await store.Tenancy.BuildDatabases()).OfType<PostgresqlDatabase>())
        {
            await each.AssertDatabaseMatchesConfigurationAsync(Token);
        }
    }

    [Fact]
    public async Task nothing_is_put_in_the_maintenance_database_of_a_store_that_does_not_use_it()
    {
        await using var store = DocumentStore.For(opts =>
        {
            opts.DatabaseSchemaName = Schema;
            opts.MultiTenantedWithSingleServer(_maintenance, x => x.WithTenants(Tenants));
            opts.Projections.Snapshot<HomeTally>(SnapshotLifecycle.Async);
        });

        (await store.Tenancy.BuildDatabases()).ShouldAllBe(x => x is MartenDatabase);
        ((ITenancyWithMasterDatabase)store.Tenancy).TenantDatabase.BuildFeatureSchemas().ShouldBeEmpty();
    }
}

public record HomeCounted;

public partial class HomeTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
    public void Apply(HomeCounted _) => Count++;
}
