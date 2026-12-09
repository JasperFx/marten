using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.CommandLine;
using JasperFx.Resources;
using Marten;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Spectre.Console;
using Weasel.Core.Migrations;
using Xunit;

namespace MultiTenancyTests;

/// <summary>
///     #6229: <c>MultiTenantedWithSingleServer()</c> creates its databases on discovery, so every Weasel <c>db-*</c>
///     command and every <c>resources</c> command created the configured tenant databases, the read-only ones included.
///     Now only <c>db-apply</c>, <c>resources setup</c>, <c>AddResourceSetupOnStartup()</c> and runtime use create them.
/// </summary>
[Collection("multi-tenancy")]
public class single_server_command_line_database_creation: IAsyncLifetime
{
    private const string Shared = "t6229_ss_shared";
    private const string Solo = "t6229_ss_solo";
    private const string Existing = "t6229_ss_existing";

    public async ValueTask InitializeAsync()
    {
        await dropDatabaseIfExistsAsync(Shared);
        await dropDatabaseIfExistsAsync(Solo);
        await dropDatabaseIfExistsAsync(Existing);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await dropDatabaseIfExistsAsync(Shared);
        await dropDatabaseIfExistsAsync(Solo);
        await dropDatabaseIfExistsAsync(Existing);
    }

    // One database, so that db-patch and db-dump need no --database
    private static IHostBuilder soloHost(bool resourceSetupOnStartup = false)
    {
        return Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddMarten(opts =>
            {
                opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString, t => t.WithTenants(Solo));
                opts.DatabaseSchemaName = "bug_6229";
                opts.RegisterDocumentType<Target>();
                opts.DisableNpgsqlLogging = true;
            });

            if (resourceSetupOnStartup)
            {
                services.AddResourceSetupOnStartup();
            }
        });
    }

    private static IHostBuilder twoDatabaseHost()
    {
        return Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddMarten(opts =>
            {
                opts.MultiTenantedWithSingleServer(ConnectionSource.ConnectionString, t =>
                {
                    t.WithTenants("acme", "globex").InDatabaseNamed(Shared);
                    t.WithTenants(Existing);
                });
                opts.DatabaseSchemaName = "bug_6229";
                opts.RegisterDocumentType<Target>();
                opts.DisableNpgsqlLogging = true;
            });
        });
    }

    [Theory]
    [InlineData("db-list")]
    [InlineData("db-assert")]
    [InlineData("db-dump", "t6229_ss_dump.sql")]
    [InlineData("db-patch", "t6229_ss_patch.sql")]
    [InlineData("resources", "check")]
    [InlineData("resources", "statistics")]
    public async Task the_read_only_commands_never_create_a_tenant_database(params string[] args)
    {
        await soloHost().RunJasperFxCommands(args);

        (await databaseExistsAsync(Solo)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_list_names_the_missing_databases_and_lists_the_existing_one()
    {
        await createDatabaseAsync(Existing);

        var (exitCode, output) = await runCapturingConsoleAsync(twoDatabaseHost(), "db-list");

        exitCode.ShouldBe(0);
        output.ShouldContain($"Database '{Shared}' for tenants 'acme', 'globex' does not exist");
        output.ShouldNotContain($"Database '{Existing}' for tenant");
        output.ShouldContain(Existing);
        (await databaseExistsAsync(Shared)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_assert_fails_naming_the_missing_database()
    {
        var (exitCode, output) = await runCapturingConsoleAsync(soloHost(), "db-assert");

        exitCode.ShouldNotBe(0);
        output.ShouldContain($"Database '{Solo}' does not exist. db-assert, db-patch and the other read-only commands never create a database");
        (await databaseExistsAsync(Solo)).ShouldBeFalse();
    }

    [Fact]
    public async Task db_patch_fails_naming_the_missing_database_and_writes_no_patch()
    {
        var patch = Path.Combine(AppContext.BaseDirectory, "t6229_ss_missing_patch.sql");
        if (File.Exists(patch)) File.Delete(patch);

        var (exitCode, output) = await runCapturingConsoleAsync(soloHost(), "db-patch", patch);

        exitCode.ShouldNotBe(0);
        output.ShouldContain($"Database '{Solo}' does not exist. db-assert, db-patch and the other read-only commands never create a database");
        File.Exists(patch).ShouldBeFalse();
        (await databaseExistsAsync(Solo)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("db-apply")]
    [InlineData("resources", "setup")]
    public async Task the_mutating_commands_create_the_tenant_database(params string[] args)
    {
        var exitCode = await soloHost().RunJasperFxCommands(args);

        exitCode.ShouldBe(0);
        (await databaseExistsAsync(Solo)).ShouldBeTrue();
        (await tableExistsAsync(Solo, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task db_apply_creates_every_configured_database()
    {
        var exitCode = await twoDatabaseHost().RunJasperFxCommands(["db-apply"]);

        exitCode.ShouldBe(0);
        (await tableExistsAsync(Shared, "mt_doc_target")).ShouldBeTrue();
        (await tableExistsAsync(Existing, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task resource_setup_on_startup_creates_the_tenant_database()
    {
        using var host = await soloHost(resourceSetupOnStartup: true).StartAsync(TestContext.Current.CancellationToken);

        (await tableExistsAsync(Solo, "mt_doc_target")).ShouldBeTrue();
    }

    [Fact]
    public async Task a_session_still_creates_its_database_after_read_only_discovery()
    {
        using var host = soloHost().Build();

        // What the read-only commands do first: discover the databases without creating any
        var databases = await host.Services.GetServices<IDatabaseSource>().Single().BuildDatabases();
        databases.Single().ShouldBeOfType<MartenDatabase>().Identifier.ShouldBe(Solo);
        (await databaseExistsAsync(Solo)).ShouldBeFalse();

        // Runtime use creates it on first use, as it always has
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession(Solo))
        {
            session.Store(Target.Random());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await databaseExistsAsync(Solo)).ShouldBeTrue();

        // and the database the discovery built is the one the store now uses
        var tenant = await store.Options.Tenancy.GetTenantAsync(Solo);
        tenant.Database.ShouldBeSameAs(databases.Single());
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
        var connectionString =
            new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Database = database }.ConnectionString;
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select exists(select 1 from information_schema.tables where table_name = @name)";
        cmd.Parameters.AddWithValue("name", table);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task createDatabaseAsync(string database)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"create database {database}";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task dropDatabaseIfExistsAsync(string database)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop database if exists {database} with (force)";
        await cmd.ExecuteNonQueryAsync();
    }
}
