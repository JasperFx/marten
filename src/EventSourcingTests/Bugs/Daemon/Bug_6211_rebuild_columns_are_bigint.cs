using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

public record ProgressionProbe6211(int Number);

/// <summary>
/// #6211: mt_event_progression's rebuild_threshold and assigned_node were created as integer through 9.x,
/// while ShardState.RebuildThreshold is a long sequence. 10.0 creates them as bigint, and an existing 9.x
/// database has to be detected as out of date and widened in place by the ordinary schema migration.
/// UseOptimizedProjectionRebuilds is obsolete and a no-op: the three columns are read on every store.
/// </summary>
public partial class daemon_and_rebuild_regressions: OneOffConfigurationsContext
{
    private async Task<string> createEventStorageAsync()
    {
        StoreOptions(opts =>
        {
            // Registering an event type puts the event tables into the schema migration at all
            opts.Events.AddEventType(typeof(ProgressionProbe6211));
        });

        await theStore.EnsureStorageExistsAsync(typeof(IEvent));
        return theStore.Events.DatabaseSchemaName;
    }

    private static async Task<string> columnTypeAsync(string schema, string column)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var type = await conn
            .CreateCommand(
                "select data_type from information_schema.columns where table_schema = :schema and table_name = 'mt_event_progression' and column_name = :column")
            .With("schema", schema, NpgsqlTypes.NpgsqlDbType.Varchar)
            .With("column", column, NpgsqlTypes.NpgsqlDbType.Varchar)
            .ExecuteScalarAsync(TestContext.Current.CancellationToken);

        return (string)type!;
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// What a 9.x Marten left behind: the same table with both columns as integer
    /// </summary>
    private static Task downgradeToTheNineXShapeAsync(string schema)
    {
        return executeAsync(
            $"alter table {schema}.mt_event_progression alter column rebuild_threshold type integer, alter column assigned_node type integer");
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6211_rebuild_columns_are_bigint.a_new_database_creates_both_columns_as_bigint")]
    public async Task a_new_database_creates_both_columns_as_bigint()
    {
        var schema = await createEventStorageAsync();

        (await columnTypeAsync(schema, "rebuild_threshold")).ShouldBe("bigint");
        (await columnTypeAsync(schema, "assigned_node")).ShouldBe("bigint");
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6211_rebuild_columns_are_bigint.a_nine_x_database_is_detected_and_widened_by_the_migration")]
    public async Task a_nine_x_database_is_detected_and_widened_by_the_migration()
    {
        var schema = await createEventStorageAsync();
        await downgradeToTheNineXShapeAsync(schema);

        (await columnTypeAsync(schema, "rebuild_threshold")).ShouldBe("integer");

        // A progression row written while the columns were still integer must survive the widening
        await executeAsync(
            $"insert into {schema}.mt_event_progression (name, last_seq_id, mode, rebuild_threshold, assigned_node) values ('Probe6211:All', 42, 'rebuilding', 2147483647, 3)");

        // The 9.x shape is out of date as far as 10.0 is concerned
        await Should.ThrowAsync<DatabaseValidationException>(() =>
            theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync());

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await columnTypeAsync(schema, "rebuild_threshold")).ShouldBe("bigint");
        (await columnTypeAsync(schema, "assigned_node")).ShouldBe("bigint");
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        var state = (await theStore.Storage.Database.AllProjectionProgress(TestContext.Current.CancellationToken))
            .Single(x => x.ShardName == "Probe6211:All");
        state.Sequence.ShouldBe(42);
        state.Mode.ShouldBe(ShardMode.rebuilding);
        state.RebuildThreshold.ShouldBe(int.MaxValue);
        state.AssignedNodeNumber.ShouldBe(3);
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6211_rebuild_columns_are_bigint.an_unmigrated_nine_x_database_still_reads_the_columns")]
    public async Task an_unmigrated_nine_x_database_still_reads_the_columns()
    {
        // A 10.0 process reading progression before anyone has applied the migration
        var schema = await createEventStorageAsync();
        await downgradeToTheNineXShapeAsync(schema);

        await executeAsync(
            $"insert into {schema}.mt_event_progression (name, last_seq_id, mode, rebuild_threshold, assigned_node) values ('Probe6211:All', 7, 'continuous', 11, 2)");

        var state = (await theStore.Storage.Database.AllProjectionProgress(TestContext.Current.CancellationToken))
            .Single(x => x.ShardName == "Probe6211:All");
        state.Mode.ShouldBe(ShardMode.continuous);
        state.RebuildThreshold.ShouldBe(11);
        state.AssignedNodeNumber.ShouldBe(2);
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6211_rebuild_columns_are_bigint.a_threshold_past_two_to_the_31_is_stored_and_read")]
    public async Task a_threshold_past_two_to_the_31_is_stored_and_read()
    {
        var schema = await createEventStorageAsync();

        await executeAsync(
            $"insert into {schema}.mt_event_progression (name, last_seq_id, mode, rebuild_threshold, assigned_node) values ('Probe6211:All', 3000000001, 'rebuilding', 3000000000, 1)");

        var state = (await theStore.Storage.Database.AllProjectionProgress(TestContext.Current.CancellationToken))
            .Single(x => x.ShardName == "Probe6211:All");
        state.RebuildThreshold.ShouldBe(3000000000L);
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6211_rebuild_columns_are_bigint.the_columns_are_read_without_the_obsolete_flag")]
    public async Task the_columns_are_read_without_the_obsolete_flag()
    {
        // UseOptimizedProjectionRebuilds is a no-op: a store that never set it still reads mode
        var schema = await createEventStorageAsync();

        await executeAsync(
            $"insert into {schema}.mt_event_progression (name, last_seq_id, mode) values ('Probe6211:All', 1, 'continuous')");

        var state = (await theStore.Storage.Database.AllProjectionProgress(TestContext.Current.CancellationToken))
            .Single(x => x.ShardName == "Probe6211:All");
        state.Mode.ShouldBe(ShardMode.continuous);
    }
}
