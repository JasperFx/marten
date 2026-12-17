using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Core.MultiTenancy;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace MultiTenancyTests;

public class master_table_multi_tenancy_independent_auto_create
{
    [Fact]
    public async Task can_still_create_own_tables()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await conn.DropSchemaAsync("tenants", TestContext.Current.CancellationToken);

        var tenant1ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant1");
        var tenant2ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant2");
        var tenant3ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant3");
        var tenant4ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant4");

        await conn.CloseAsync();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                    {
                        opts.AutoCreateSchemaObjects = AutoCreate.None;

                        opts.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                        {
                            x.ConnectionString = ConnectionSource.ConnectionString;
                            x.SchemaName = "tenants";
                            x.ApplicationName = "Sample";

                            x.AutoCreate = AutoCreate.CreateOrUpdate;

                            x.SeedDatabases.Register("tenant1", tenant1ConnectionString);
                            x.SeedDatabases.Register("tenant2", tenant2ConnectionString);
                            x.SeedDatabases.Register("tenant3", tenant3ConnectionString);
                        });

                        opts.RegisterDocumentType<User>();
                        opts.RegisterDocumentType<Target>();
                    })

                    // All detected changes will be applied to all
                    // the configured tenant databases on startup
                    .ApplyAllDatabaseChangesOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.AddTenantDatabaseAsync("tenant4", tenant4ConnectionString);
    }
}


[Collection("multi-tenancy")]
public class master_table_multi_tenancy_seeding : IAsyncLifetime
{
    private IHost _host;
    private IDocumentStore theStore;
    private string tenant1ConnectionString;
    private string tenant2ConnectionString;
    private string tenant3ConnectionString;
    private string tenant4ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        await conn.DropSchemaAsync("tenants");


        tenant1ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant1");
        tenant2ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant2");
        tenant3ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant3");
        tenant4ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant4");

        _host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                    {
                        // This connection string is

                        opts.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                        {
                            x.ConnectionString = ConnectionSource.ConnectionString;
                            x.SchemaName = "tenants";
                            x.ApplicationName = "Sample";
                            x.SeedDatabases.Register("tenant1", tenant1ConnectionString);
                            x.SeedDatabases.Register("tenant2", tenant2ConnectionString);
                            x.SeedDatabases.Register("tenant3", tenant3ConnectionString);
                            x.SeedDatabases.Register("tenant4", tenant4ConnectionString);
                        });

                        opts.RegisterDocumentType<User>();
                        opts.RegisterDocumentType<Target>();
                    })

                    // All detected changes will be applied to all
                    // the configured tenant databases on startup
                    .ApplyAllDatabaseChangesOnStartup();
            }).StartAsync();


        theStore = _host.Services.GetRequiredService<IDocumentStore>();

        // #5733: no ClearAllTenantDatabaseRecordsAsync here. The "tenants" schema is dropped above, so
        // there is nothing stale to clear, and these tests are about the SEEDED tenants: clearing the
        // records used to leave them resolving only because the cache was never evicted. Clearing now
        // evicts (MasterTableTenancyBase), so it would leave nothing to test.
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        theStore.Dispose();
    }

    [Fact]
    public async Task add_application_name_to_connections()
    {
        await using var query3 = theStore.QuerySession("tenant3");
        var builder = new NpgsqlConnectionStringBuilder((await query3.GetConnectionAsync()).ConnectionString);
        builder.ApplicationName.ShouldBe("Sample");
    }

    [Fact]
    public async Task can_be_immediately_using_tenant_databases_that_were_seeded()
    {
        var targets3 = Target.GenerateRandomData(100).ToArray();
        var targets4 = Target.GenerateRandomData(50).ToArray();

        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(TestContext.Current.CancellationToken);

        await theStore.BulkInsertDocumentsAsync("tenant3", targets3, cancellation: TestContext.Current.CancellationToken);
        await theStore.BulkInsertDocumentsAsync("tenant4", targets4, cancellation: TestContext.Current.CancellationToken);

        await using (var query3 = theStore.QuerySession("tenant3"))
        {
            var ids = await query3.Query<Target>().Select(x => x.Id).ToListAsync(TestContext.Current.CancellationToken);

            ids.OrderBy(x => x).ShouldHaveTheSameElementsAs(targets3.OrderBy(x => x.Id).Select(x => x.Id).ToList());
        }

        await using (var query4 = theStore.QuerySession("tenant4"))
        {
            var ids = await query4.Query<Target>().Select(x => x.Id).ToListAsync(TestContext.Current.CancellationToken);

            ids.OrderBy(x => x).ShouldHaveTheSameElementsAs(targets4.OrderBy(x => x.Id).Select(x => x.Id).ToList());
        }
    }

}

[Collection("multi-tenancy")]
public class using_master_table_multi_tenancy : IAsyncLifetime
{
    private IHost _host;
    private IDocumentStore theStore;
    private string tenant1ConnectionString;
    private string tenant2ConnectionString;
    private string tenant3ConnectionString;
    private string tenant4ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        await conn.DropSchemaAsync("tenants");


        tenant1ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant1");
        tenant2ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant2");
        tenant3ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant3");
        tenant4ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant4");

        _host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                    {
                        // This connection string is

                        opts.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                        {
                            x.ConnectionString = ConnectionSource.ConnectionString;
                            x.SchemaName = "tenants";
                            x.ApplicationName = "Sample";

                        });

                        opts.RegisterDocumentType<User>();
                        opts.RegisterDocumentType<Target>();
                    })

                    // All detected changes will be applied to all
                    // the configured tenant databases on startup
                    .ApplyAllDatabaseChangesOnStartup();
            }).StartAsync();


        theStore = _host.Services.GetRequiredService<IDocumentStore>();

        await _host.ClearAllTenantDatabaseRecordsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        theStore.Dispose();
    }

    [Fact]
    public async Task run_describe()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await conn.DropSchemaAsync("tenants", TestContext.Current.CancellationToken);


        tenant1ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant1");
        tenant2ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant2");
        tenant3ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant3");
        tenant4ConnectionString = await TenantDatabases.CreateIfNotExistsAsync(conn, "tenant4");


        var result = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                    {
                        opts.AutoCreateSchemaObjects = AutoCreate.None;

                        opts.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                        {
                            x.ConnectionString = ConnectionSource.ConnectionString;
                            x.SchemaName = "tenants";
                            x.ApplicationName = "Sample";

                            x.AutoCreate = AutoCreate.CreateOrUpdate;

                            x.RegisterDatabase("tenant1", tenant1ConnectionString);
                            x.RegisterDatabase("tenant2", tenant2ConnectionString);
                            x.RegisterDatabase("tenant3", tenant3ConnectionString);
                        });

                        opts.RegisterDocumentType<User>();
                        opts.RegisterDocumentType<Target>();
                    })

                    // All detected changes will be applied to all
                    // the configured tenant databases on startup
                    .ApplyAllDatabaseChangesOnStartup();
            }).RunJasperFxCommands(["describe"]);

        result.ShouldBe(0);
    }

    [Fact]
    public async Task build_description()
    {
        await _host.AddTenantDatabaseAsync("tenant1", tenant1ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant2", tenant2ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant3", tenant3ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant4", tenant4ConnectionString);

        var description = await _host.DocumentStore().Options.Tenancy.DescribeDatabasesAsync(CancellationToken.None);

        description.Cardinality.ShouldBe(DatabaseCardinality.DynamicMultiple);

        description.MainDatabase.ShouldBeNull();

        description.Databases.Select(x => x.DatabaseName).OrderBy(x => x)
            .ShouldBe(["tenant1", "tenant2", "tenant3", "tenant4"]);

        description.Databases.Single(x => x.DatabaseName == "tenant1")
            .TenantIds.ShouldBe(["tenant1"]);

        description.Databases.Single(x => x.DatabaseName == "tenant2")
            .TenantIds.ShouldBe(["tenant2"]);

        description.Databases.Single(x => x.DatabaseName == "tenant3")
            .TenantIds.ShouldBe(["tenant3"]);

        description.Databases.Single(x => x.DatabaseName == "tenant4")
            .TenantIds.ShouldBe(["tenant4"]);

    }

    [Fact]
    public void default_tenant_usage_is_disabled()
    {
        theStore.Options.Advanced
            .DefaultTenantUsageEnabled.ShouldBeFalse();
    }

    [Fact]
    public async Task can_open_a_session_to_a_different_database()
    {
        await _host.AddTenantDatabaseAsync("tenant1", tenant1ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant2", tenant2ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant3", tenant3ConnectionString);
        await _host.AddTenantDatabaseAsync("tenant4", tenant4ConnectionString);

        await using var session =
            await theStore.LightweightSerializableSessionAsync(new SessionOptions { TenantId = "tenant1" }, TestContext.Current.CancellationToken);

        (await session.GetConnectionAsync()).Database.ShouldBe("tenant1");
    }

    [Fact]
    public async Task can_use_bulk_inserts()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant4", tenant4ConnectionString);

        var targets3 = Target.GenerateRandomData(100).ToArray();
        var targets4 = Target.GenerateRandomData(50).ToArray();

        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(TestContext.Current.CancellationToken);

        await theStore.BulkInsertDocumentsAsync("tenant3", targets3, cancellation: TestContext.Current.CancellationToken);
        await theStore.BulkInsertDocumentsAsync("tenant4", targets4, cancellation: TestContext.Current.CancellationToken);

        await using (var query3 = theStore.QuerySession("tenant3"))
        {
            var ids = await query3.Query<Target>().Select(x => x.Id).ToListAsync(TestContext.Current.CancellationToken);

            ids.OrderBy(x => x).ShouldHaveTheSameElementsAs(targets3.OrderBy(x => x.Id).Select(x => x.Id).ToList());
        }

        await using (var query4 = theStore.QuerySession("tenant4"))
        {
            var ids = await query4.Query<Target>().Select(x => x.Id).ToListAsync(TestContext.Current.CancellationToken);

            ids.OrderBy(x => x).ShouldHaveTheSameElementsAs(targets4.OrderBy(x => x.Id).Select(x => x.Id).ToList());
        }
    }

    [Fact]
    public async Task clean_crosses_the_tenanted_databases()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant4", tenant4ConnectionString);

        var targets3 = Target.GenerateRandomData(100).ToArray();
        var targets4 = Target.GenerateRandomData(50).ToArray();

        await theStore.BulkInsertDocumentsAsync("tenant3", targets3, cancellation: TestContext.Current.CancellationToken);
        await theStore.BulkInsertDocumentsAsync("tenant4", targets4, cancellation: TestContext.Current.CancellationToken);

        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(TestContext.Current.CancellationToken);

        await using (var query3 = theStore.QuerySession("tenant3"))
        {
            (await query3.Query<Target>().AnyAsync(TestContext.Current.CancellationToken)).ShouldBeFalse();
        }

        await using (var query4 = theStore.QuerySession("tenant4"))
        {
            (await query4.Query<Target>().AnyAsync(TestContext.Current.CancellationToken)).ShouldBeFalse();
        }
    }

    [Fact]
    public void can_start_up_without_error()
    {
        true.ShouldBe(true);
    }

    [Fact]
    public async Task smoke_test_add_tenants()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant4", tenant4ConnectionString);

        var databases = await tenancy.BuildDatabases();

        databases.Count.ShouldBe(5);
        databases.OfType<MasterTableTenancy.TenantLookupDatabase>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task delete_a_single_database()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant4", tenant4ConnectionString);

        await tenancy.DeleteDatabaseRecordAsync("tenant3");

        var databases = await tenancy.BuildDatabases();
        databases.OfType<MartenDatabase>().Select(x => x.Identifier).OrderBy(x => x)
            .ShouldHaveTheSameElementsAs("tenant1", "tenant2", "tenant4");
    }

    [Fact]
    public async Task clean_all_database_records()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant4", tenant4ConnectionString);

        await tenancy.ClearAllDatabaseRecordsAsync();

        var databases = await tenancy.BuildDatabases();

        databases.OfType<MartenDatabase>().Any().ShouldBeFalse();
    }

    [Fact]
    public async Task recording_a_cached_tenant_again_keeps_it_usable()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;
        var token = TestContext.Current.CancellationToken;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString, token);

        await using (var session = theStore.QuerySession("tenant1"))
        {
            await session.Query<Target>().CountAsync(token);
        }

        // The same record again: the tenant stays enabled and its connection string does not change.
        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString, token);

        await using var again = theStore.QuerySession("tenant1");
        await again.Query<Target>().CountAsync(token);
    }

    [Fact]
    public async Task a_tenant_disabled_and_enabled_again_is_usable()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;
        var token = TestContext.Current.CancellationToken;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString, token);

        await using (var session = theStore.QuerySession("tenant1"))
        {
            await session.Query<Target>().CountAsync(token);
        }

        // Disabling evicts the tenant's database; enabling it again builds a new one on the same
        // connection string (weasel#947).
        await tenancy.DisableTenantAsync("tenant1", token);
        await tenancy.EnableTenantAsync("tenant1", token);

        await using var again = theStore.QuerySession("tenant1");
        await again.Query<Target>().CountAsync(token);
    }

    [Fact]
    public async Task get_tenant_hit()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        var tenant = tenancy.GetTenant("tenant1");
        tenant.Database.CreateConnection().Database.ShouldBe("tenant1");
    }

    [Fact]
    public async Task get_tenant_async_hit()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        var tenant = await tenancy.GetTenantAsync("tenant1");
        tenant.Database.CreateConnection().Database.ShouldBe("tenant1");
    }

    [Fact]
    public async Task get_tenant_miss()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        Should.Throw<UnknownTenantIdException>(() =>
        {
            var tenant = tenancy.GetTenant("wrong");
        });
    }

    [Fact]
    public async Task get_tenant_async_miss()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("wrong");
        });
    }

    /// <summary>
    ///     #5479. A tenant that exists and was switched off used to be indistinguishable from one
    ///     that was never registered: the lookup filtered <c>disabled = false</c>, so the operator
    ///     who had just run <c>DisableTenantAsync</c> read "Unknown tenant id 'tenant1'" about a
    ///     tenant whose data is sitting right there.
    /// </summary>
    [Fact]
    public async Task a_disabled_tenant_is_reported_as_disabled_not_unknown()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        // Sanity: resolvable before the soft-delete.
        (await tenancy.GetTenantAsync("tenant1")).TenantId.ShouldBe("tenant1");

        await tenancy.DisableTenantAsync("tenant1");

        // Caught on the BASE type on purpose — that is the non-breaking half. DisabledTenantException
        // derives from UnknownTenantIdException (jasperfx#882), so every existing catch still fires.
        var ex = await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant1");
        });

        ex.ShouldBeOfType<DisabledTenantException>();
        ex.TenantId.ShouldBe("tenant1");
        ex.Message.ShouldContain("registered but disabled");
        ex.Message.ShouldNotContain("Unknown tenant id");
    }

    /// <summary>
    ///     #5479. A tenant that genuinely has no row must keep reporting the broader type, or the
    ///     new exception would be telling operators that every typo is a disabled tenant.
    /// </summary>
    [Fact]
    public async Task an_unregistered_tenant_is_still_plain_unknown()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        var ex = await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("never-registered");
        });

        ex.ShouldNotBeOfType<DisabledTenantException>();
    }

    /// <summary>
    ///     #5479. Re-enabling must go back to resolving, so the new throw cannot be a one-way door.
    /// </summary>
    [Fact]
    public async Task re_enabling_a_disabled_tenant_resolves_again()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        await tenancy.BuildDatabases();

        await tenancy.DisableTenantAsync("tenant2");
        await Should.ThrowAsync<DisabledTenantException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant2");
        });

        await tenancy.EnableTenantAsync("tenant2");

        (await tenancy.GetTenantAsync("tenant2")).TenantId.ShouldBe("tenant2");
    }

    [Fact]
    public async Task get_tenant_miss_dynamic_hit()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);

        var tenant = tenancy.GetTenant("tenant2");
        tenant.Database.CreateConnection().Database.ShouldBe("tenant2");

    }

    [Fact]
    public async Task get_tenant_async_dynamic_hit()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);

        var tenant = await tenancy.GetTenantAsync("tenant2");

        tenant.Database.CreateConnection().Database.ShouldBe("tenant2");

    }

    private static async Task runAgainstMasterTableAsync(string sql)
    {
        // Stands in for another node (or an operator) changing the control table behind this
        // instance's back, so nothing here goes through the tenancy's own eviction.
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    /// <summary>
    ///     #5733 (weasel#809): a refresh used to only add, so a tenant whose row another node deleted
    ///     went on resolving from this instance's cache until the process restarted.
    /// </summary>
    [Fact]
    public async Task a_tenant_deleted_elsewhere_is_evicted_by_the_next_refresh()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        (await tenancy.GetTenantAsync("tenant2")).TenantId.ShouldBe("tenant2");

        await runAgainstMasterTableAsync("delete from tenants.mt_tenant_databases where tenant_id = 'tenant2'");

        var databases = await tenancy.BuildDatabases();
        databases.OfType<MartenDatabase>().Select(x => x.Identifier).ShouldBe(["tenant1"]);

        var ex = await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant2");
        });
        ex.ShouldNotBeOfType<DisabledTenantException>();
    }

    /// <summary>
    ///     #5733 (weasel#809): the disabled twin. The refresh evicts it, and the next lookup reads the
    ///     row and refuses it as disabled rather than unknown (#5479).
    /// </summary>
    [Fact]
    public async Task a_tenant_disabled_elsewhere_is_evicted_by_the_next_refresh()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        (await tenancy.GetTenantAsync("tenant2")).TenantId.ShouldBe("tenant2");

        await runAgainstMasterTableAsync(
            "update tenants.mt_tenant_databases set disabled = true where tenant_id = 'tenant2'");

        await tenancy.BuildDatabases();

        await Should.ThrowAsync<DisabledTenantException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant2");
        });

        (await tenancy.GetTenantAsync("tenant1")).TenantId.ShouldBe("tenant1");
    }

    /// <summary>
    ///     #5733: deleting or clearing records evicts the cached tenants. Both used to touch only the
    ///     table, so a removed tenant kept resolving from the cache.
    /// </summary>
    [Fact]
    public async Task deleting_and_clearing_records_evict_the_cached_tenants()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
        (await tenancy.GetTenantAsync("tenant1")).TenantId.ShouldBe("tenant1");
        (await tenancy.GetTenantAsync("tenant2")).TenantId.ShouldBe("tenant2");

        await tenancy.DeleteDatabaseRecordAsync("tenant1");
        await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant1");
        });

        await tenancy.ClearAllDatabaseRecordsAsync();
        await Should.ThrowAsync<UnknownTenantIdException>(async () =>
        {
            await tenancy.GetTenantAsync("tenant2");
        });
    }

    [Fact]
    public async Task find_or_create_database_caches_what_it_resolves()
    {
        var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;

        await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
        await tenancy.BuildDatabases();

        // Written behind the tenancy's back, so the first lookup is a genuine miss. It used to build a
        // new MartenDatabase -- and a new data source -- on every call without caching either.
        await runAgainstMasterTableAsync(
            $"insert into tenants.mt_tenant_databases (tenant_id, connection_string) values ('tenant3', '{tenant3ConnectionString}')");

        var first = await tenancy.FindOrCreateDatabase("tenant3");
        var second = await tenancy.FindOrCreateDatabase("tenant3");

        second.ShouldBeSameAs(first);
        (await tenancy.TryFindDatabase("never-registered")).ShouldBeNull();
    }
}

public class master_table_tenancy_migration_logger
{
    [Fact]
    public void control_table_ddl_goes_to_the_stores_migration_logger()
    {
        // #6297 (weasel#942): the base class reports the control-table DDL it runs to MigrationLogger, which is
        // null unless the store sets it
        var options = new StoreOptions();
        var tenancy = new MasterTableTenancy(options, ConnectionSource.ConnectionString, "tenants");

        tenancy.MigrationLogger.ShouldBeSameAs(options);
    }
}
