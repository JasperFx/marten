#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Testing;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

public record RebuildStorageProbe6212(int Number);

/// <summary>
/// marten#6212 / jasperfx#1321: the plan and queue tables of a rebuild by identity ship in Marten 10 as storage only.
/// Nothing writes them yet; what matters now is that they are part of the event store's schema, created on a new
/// database, added by the migration of a 9.x one, and identical whatever the configuration.
/// </summary>
public partial class daemon_and_rebuild_regressions: OneOffConfigurationsContext
{
    private static readonly string[] Tables = ["mt_rebuild_plan", "mt_rebuild_queue"];

    private async Task<string> createEventStorageAsync_6212(System.Action<StoreOptions>? configure = null)
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType(typeof(RebuildStorageProbe6212));
            configure?.Invoke(opts);
        });

        await theStore.EnsureStorageExistsAsync(typeof(IEvent));
        return theStore.Events.DatabaseSchemaName;
    }

    private static async Task<List<(string Column, string Type, bool Nullable, string? Default)>> columnsAsync(
        string schema, string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var reader = await conn
            .CreateCommand(
                "select column_name, data_type, is_nullable = 'YES', column_default from information_schema.columns where table_schema = :schema and table_name = :table order by ordinal_position")
            .With("schema", schema, NpgsqlTypes.NpgsqlDbType.Varchar)
            .With("table", table, NpgsqlTypes.NpgsqlDbType.Varchar)
            .ExecuteReaderAsync(TestContext.Current.CancellationToken);

        var columns = new List<(string, string, bool, string?)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            columns.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return columns;
    }

    private static async Task<string[]> primaryKeyAsync(string schema, string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var reader = await conn.CreateCommand($"""
            select a.attname from pg_index i
            join pg_attribute a on a.attrelid = i.indrelid and a.attnum = any(i.indkey)
            where i.indrelid = '{schema}.{table}'::regclass and i.indisprimary
            order by array_position(i.indkey, a.attnum)
            """).ExecuteReaderAsync(TestContext.Current.CancellationToken);

        var names = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private static async Task<long> rowCountAsync(string schema, string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return (long)(await conn.CreateCommand($"select count(*) from {schema}.{table}")
            .ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6212_rebuild_by_identity_storage.a_new_database_creates_both_tables_with_their_keys")]
    public async Task a_new_database_creates_both_tables_with_their_keys()
    {
        var schema = await createEventStorageAsync_6212();

        var plan = await columnsAsync(schema, "mt_rebuild_plan");
        plan.Select(x => x.Column).ShouldBe(["shard_name", "tenant_id", "ceiling", "total", "completed", "failed",
            "status", "started_at", "last_page_at"]);
        plan.Single(x => x.Column == "ceiling").Type.ShouldBe("bigint");
        plan.Single(x => x.Column == "completed").Default.ShouldBe("0");
        plan.Single(x => x.Column == "last_page_at").Nullable.ShouldBeTrue();
        (await primaryKeyAsync(schema, "mt_rebuild_plan")).ShouldBe(["shard_name", "tenant_id"]);

        var queue = await columnsAsync(schema, "mt_rebuild_queue");
        queue.Select(x => x.Column).ShouldBe(["shard_name", "tenant_id", "ordinal", "stream_id", "status", "attempts",
            "last_error"]);
        queue.Single(x => x.Column == "ordinal").Type.ShouldBe("bigint");
        queue.Single(x => x.Column == "status").Default.ShouldNotBeNull().ShouldContain("pending");
        (await primaryKeyAsync(schema, "mt_rebuild_queue")).ShouldBe(["shard_name", "tenant_id", "ordinal"]);

        // Storage only: nothing writes them yet
        foreach (var table in Tables) (await rowCountAsync(schema, table)).ShouldBe(0);

        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6212_rebuild_by_identity_storage.a_nine_x_database_gains_both_tables_from_the_migration")]
    public async Task a_nine_x_database_gains_both_tables_from_the_migration()
    {
        var schema = await createEventStorageAsync_6212();

        // What a 9.x Marten left behind: the event store without the two tables
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.CreateCommand($"drop table {schema}.mt_rebuild_plan; drop table {schema}.mt_rebuild_queue")
                .ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Should.ThrowAsync<DatabaseValidationException>(() =>
            theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync());

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var tables = (await theStore.Storage.Database.SchemaTables()).Select(x => x.Name).ToArray();
        foreach (var table in Tables) tables.ShouldContain(table);
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6212_rebuild_by_identity_storage.the_tables_do_not_depend_on_configuration")]
    public async Task the_tables_do_not_depend_on_configuration()
    {
        // Guid streams, single tenancy
        var schema = await createEventStorageAsync_6212();
        var guidShape = await columnsAsync(schema, "mt_rebuild_queue");

        // String streams, conjoined tenancy, Marten 9 defaults
        schema = await createEventStorageAsync_6212(opts =>
        {
            opts.RestoreV9Defaults();
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        });

        (await columnsAsync(schema, "mt_rebuild_queue")).ShouldBe(guidShape);
        (await columnsAsync(schema, "mt_rebuild_queue")).Single(x => x.Column == "stream_id").Type
            .ShouldBe("character varying");
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6212_rebuild_by_identity_storage.complete_removal_drops_them")]
    public async Task complete_removal_drops_them()
    {
        await createEventStorageAsync_6212();

        await theStore.Advanced.Clean.CompletelyRemoveAllAsync();

        var tables = (await theStore.Storage.Database.SchemaTables()).Select(x => x.Name).ToArray();
        foreach (var table in Tables) tables.ShouldNotContain(table);
    }
}
