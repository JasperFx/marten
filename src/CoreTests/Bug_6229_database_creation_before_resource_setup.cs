using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.CommandLine;
using JasperFx.Resources;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Spectre.Console;
using Weasel.Core.Migrations;
using Xunit;

namespace CoreTests;

/// <summary>
///     #6229: <c>CreateDatabasesForTenants()</c> only ran in <c>MartenActivator.StartAsync()</c>. JasperFx's
///     <c>AddResourceSetupOnStartup()</c> starts ahead of it, and <c>resources setup</c> / <c>db-apply</c> never start
///     it at all, so each of them failed on the missing database with 3D000 instead of creating it.
/// </summary>
public class Bug_6229_database_creation_before_resource_setup: IAsyncLifetime
{
    private readonly List<string> _databases = [];

    private string newDatabase()
    {
        var name = "marten_6229_" + Guid.NewGuid().ToString("N")[..10];
        _databases.Add(name);
        return name;
    }

    private static string connectionStringFor(string database)
        => new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = database }.ConnectionString;

    private static async Task<bool> databaseExistsAsync(string database)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select exists(select 1 from pg_database where datname = @name)";
        cmd.Parameters.AddWithValue("name", database);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<bool> tableExistsAsync(string database, string table)
    {
        await using var conn = new NpgsqlConnection(connectionStringFor(database));
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select exists(select 1 from information_schema.tables where table_name = @name)";
        cmd.Parameters.AddWithValue("name", table);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task createDatabaseWithMarkerTableAsync(string database)
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var create = conn.CreateCommand();
            create.CommandText = $"create database {database}";
            await create.ExecuteNonQueryAsync();
        }

        await using (var conn = new NpgsqlConnection(connectionStringFor(database)))
        {
            await conn.OpenAsync();
            await using var marker = conn.CreateCommand();
            marker.CommandText = "create table marker_6229 (id integer)";
            await marker.ExecuteNonQueryAsync();
        }

        NpgsqlConnection.ClearAllPools();
    }

    private static IHostBuilder hostFor(string database, bool resourceSetupOnStartup, bool dropExisting = false)
    {
        return Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddMarten(opts =>
                {
                    opts.Connection(connectionStringFor(database));
                    opts.DatabaseSchemaName = "bug_6229";
                    opts.RegisterDocumentType<Target>();
                    opts.CreateDatabasesForTenants(c =>
                    {
                        c.MaintenanceDatabase(ConnectionSource.AdminConnectionString);
                        var tenant = c.ForTenant().CheckAgainstPgDatabase();
                        if (dropExisting) tenant.DropExisting(killConnections: true);
                    });
                })
                .ApplyAllDatabaseChangesOnStartup();

            if (resourceSetupOnStartup)
            {
                services.AddResourceSetupOnStartup();
            }
        });
    }

    [Fact]
    public async Task resource_setup_on_startup_runs_after_the_databases_are_created()
    {
        var database = newDatabase();

        using var host = await hostFor(database, resourceSetupOnStartup: true).StartAsync();

        (await databaseExistsAsync(database)).ShouldBeTrue();
        (await tableExistsAsync(database, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task resource_setup_on_startup_creates_every_tenant_database()
    {
        var tenant1 = newDatabase();
        var tenant2 = newDatabase();

        using var host = await Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddMarten(opts =>
                {
                    opts.MultiTenantedDatabases(t =>
                    {
                        t.AddSingleTenantDatabase(connectionStringFor(tenant1), "tenant1");
                        t.AddSingleTenantDatabase(connectionStringFor(tenant2), "tenant2");
                    });
                    opts.DatabaseSchemaName = "bug_6229";
                    opts.RegisterDocumentType<Target>();
                    opts.CreateDatabasesForTenants(c =>
                    {
                        c.MaintenanceDatabase(ConnectionSource.AdminConnectionString);
                        c.ForTenant("tenant1").CheckAgainstPgDatabase();
                        c.ForTenant("tenant2").CheckAgainstPgDatabase();
                    });
                })
                .ApplyAllDatabaseChangesOnStartup();

            services.AddResourceSetupOnStartup();
        }).StartAsync();

        (await tableExistsAsync(tenant1, "mt_doc_target")).ShouldBeTrue();
        (await tableExistsAsync(tenant2, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task resources_setup_creates_the_database_without_starting_the_host()
    {
        var database = newDatabase();

        using var host = hostFor(database, resourceSetupOnStartup: false).Build();

        // What `dotnet run -- resources setup` does
        await host.SetupResources();

        (await databaseExistsAsync(database)).ShouldBeTrue();
        (await tableExistsAsync(database, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task db_apply_creates_the_database_without_starting_the_host()
    {
        var database = newDatabase();

        using var host = hostFor(database, resourceSetupOnStartup: false).Build();

        // What Weasel's `db-apply` does: every IDatabaseSource's databases, then apply each
        foreach (var source in host.Services.GetServices<IDatabaseSource>())
        {
            foreach (var db in await source.BuildDatabases())
            {
                await db.ApplyAllConfiguredChangesToDatabaseAsync();
            }
        }

        (await databaseExistsAsync(database)).ShouldBeTrue();
        (await tableExistsAsync(database, "mt_doc_target")).ShouldBeTrue();
    }

    // #6229 follow-up: the command line creates a missing database, but must never drop one, even with DropExisting()
    // configured. Before, `dotnet run -- db-list` terminated every session on the database, dropped it and created it
    // again. Each of these runs the real command, as `dotnet run -- <args>` would.
    [Theory]
    [InlineData("db-list")]
    [InlineData("db-assert")]
    [InlineData("db-apply")]
    [InlineData("db-dump", "bug_6229_dump.sql")]
    [InlineData("db-patch", "bug_6229_patch.sql")]
    [InlineData("resources", "setup")]
    public async Task the_command_line_never_drops_an_existing_database(params string[] args)
    {
        var database = newDatabase();
        await createDatabaseWithMarkerTableAsync(database);

        // db-assert fails on the schema it finds missing, which is beside the point here
        await hostFor(database, resourceSetupOnStartup: false, dropExisting: true).RunJasperFxCommands(args);

        (await tableExistsAsync(database, "marker_6229")).ShouldBeTrue();
    }

    // #6229 follow-up: a check, a listing or a patch never creates a database, with CreateDatabasesForTenants()
    // configured or not. Each runs the real command, as `dotnet run -- <args>` would.
    [Theory]
    [InlineData("db-list")]
    [InlineData("db-assert")]
    [InlineData("db-dump", "bug_6229_read_only_dump.sql")]
    [InlineData("db-patch", "bug_6229_read_only_patch.sql")]
    [InlineData("resources", "check")]
    [InlineData("resources", "statistics")]
    public async Task the_read_only_commands_never_create_a_missing_database(params string[] args)
    {
        var database = newDatabase();

        await hostFor(database, resourceSetupOnStartup: false).RunJasperFxCommands(args);

        (await databaseExistsAsync(database)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_list_names_the_missing_database()
    {
        var database = newDatabase();

        var (exitCode, output) = await runCapturingConsoleAsync(hostFor(database, resourceSetupOnStartup: false), "db-list");

        exitCode.ShouldBe(0);
        output.ShouldContain($"Database '{database}' for the default tenant does not exist");
        (await databaseExistsAsync(database)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_list_names_each_missing_tenant_database()
    {
        var tenant1 = newDatabase();
        var tenant2 = newDatabase();
        await createDatabaseWithMarkerTableAsync(tenant2);

        var (exitCode, output) = await runCapturingConsoleAsync(Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddMarten(opts =>
            {
                opts.MultiTenantedDatabases(t =>
                {
                    t.AddSingleTenantDatabase(connectionStringFor(tenant1), "tenant1");
                    t.AddSingleTenantDatabase(connectionStringFor(tenant2), "tenant2");
                });
                opts.DatabaseSchemaName = "bug_6229";
                opts.RegisterDocumentType<Target>();
                opts.CreateDatabasesForTenants(c =>
                {
                    c.MaintenanceDatabase(ConnectionSource.AdminConnectionString);
                    c.ForTenant("tenant1").CheckAgainstPgDatabase();
                    c.ForTenant("tenant2");
                });
            });
        }), "db-list");

        exitCode.ShouldBe(0);
        output.ShouldContain($"Database '{tenant1}' for tenant 'tenant1' does not exist");
        output.ShouldNotContain($"Database '{tenant2}' for tenant 'tenant2' does not exist");
        (await databaseExistsAsync(tenant1)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_assert_fails_naming_the_missing_database()
    {
        var database = newDatabase();

        var (exitCode, output) = await runCapturingConsoleAsync(hostFor(database, resourceSetupOnStartup: false), "db-assert");

        exitCode.ShouldNotBe(0);
        output.ShouldContain($"Database '{database}' does not exist. db-assert, db-patch and the other read-only commands never create a database");
        (await databaseExistsAsync(database)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_patch_fails_naming_the_missing_database_and_writes_no_patch()
    {
        var database = newDatabase();
        var patch = Path.Combine(AppContext.BaseDirectory, $"bug_6229_{database}.sql");

        var (exitCode, output) =
            await runCapturingConsoleAsync(hostFor(database, resourceSetupOnStartup: false), "db-patch", patch);

        exitCode.ShouldNotBe(0);
        output.ShouldContain($"Database '{database}' does not exist. db-assert, db-patch and the other read-only commands never create a database");
        File.Exists(patch).ShouldBeFalse();
        (await databaseExistsAsync(database)).ShouldBeFalse();
    }

    [Fact]
    public async Task asserting_a_missing_database_names_it_and_creates_nothing()
    {
        var database = newDatabase();

        using var host = hostFor(database, resourceSetupOnStartup: false).Build();

        // What Weasel's db-assert does: every IDatabaseSource's databases, then assert each
        var databases = await host.Services.GetServices<IDatabaseSource>().Single().BuildDatabases();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            databases.Single().AssertDatabaseMatchesConfigurationAsync());

        ex.Message.ShouldContain($"Database '{database}' does not exist");
        (await databaseExistsAsync(database)).ShouldBeFalse();
    }

    // The commands that change the database still create a missing one
    [Theory]
    [InlineData("db-apply")]
    [InlineData("resources", "setup")]
    public async Task the_mutating_commands_create_a_missing_database(params string[] args)
    {
        var database = newDatabase();

        var exitCode = await hostFor(database, resourceSetupOnStartup: false).RunJasperFxCommands(args);

        exitCode.ShouldBe(0);
        (await databaseExistsAsync(database)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task starting_the_host_creates_a_missing_database(bool resourceSetupOnStartup)
    {
        var database = newDatabase();

        using var host = await hostFor(database, resourceSetupOnStartup).StartAsync();

        (await databaseExistsAsync(database)).ShouldBeTrue();
        (await tableExistsAsync(database, "mt_doc_target")).ShouldBeTrue();
    }

    private static async Task<(int ExitCode, string Output)> runCapturingConsoleAsync(IHostBuilder builder,
        params string[] args)
    {
        var original = AnsiConsole.Console;
        var writer = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer), ColorSystem = ColorSystemSupport.NoColors, Interactive = InteractionSupport.No
        });

        // Wide enough that a message is never wrapped across lines
        AnsiConsole.Console.Profile.Width = 1000;

        try
        {
            var exitCode = await builder.RunJasperFxCommands(args);
            return (exitCode, writer.ToString());
        }
        finally
        {
            AnsiConsole.Console = original;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task starting_the_host_still_drops_the_existing_database(bool resourceSetupOnStartup)
    {
        var database = newDatabase();
        await createDatabaseWithMarkerTableAsync(database);

        using var host = await hostFor(database, resourceSetupOnStartup, dropExisting: true).StartAsync();

        (await tableExistsAsync(database, "marker_6229")).ShouldBeFalse();
        (await tableExistsAsync(database, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public void the_database_source_is_still_the_tenancy_without_database_creation()
    {
        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(ConnectionSource.ConnectionString))
            .Build();

        var store = (DocumentStore)host.Services.GetRequiredService<IDocumentStore>();
        host.Services.GetServices<IDatabaseSource>().Single().ShouldBeSameAs(store.Tenancy);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();
        foreach (var database in _databases)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"drop database if exists {database} with (force)";
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
