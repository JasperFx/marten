#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Xunit;

namespace CoreTests.Bugs;

public class Bug6273Doc
{
    public Guid Id { get; set; }
}

/// <summary>
/// #6273. <c>QueueSqlCommand</c> enrolls an operation that reports <see cref="StorageFeatures" /> as its document type,
/// so every commit asked Weasel to ensure that feature's storage. With no extended schema objects there is none, and
/// an eager apply never marks the feature checked because <c>AllActiveFeatures</c> leaves it out. The first queued SQL
/// command of every process then ran a migration with zero objects behind the in-process migration lock, and when the
/// database stalled during it, every other thread committing at the same time timed out on that lock.
/// </summary>
public partial class operation_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "CoreTests.Bugs.Bug_6273_queued_sql_skips_the_runtime_storage_features_check.queued_sql_after_an_eager_apply_does_not_check_storage_features_at_runtime")]
    public async Task queued_sql_after_an_eager_apply_does_not_check_storage_features_at_runtime()
    {
        StoreOptions(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            opts.RegisterDocumentType<Bug6273Doc>();
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var checks = checkedFeatureTypes();
        checks.ContainsKey(typeof(Bug6273Doc)).ShouldBeTrue();
        checks.ContainsKey(typeof(StorageFeatures)).ShouldBeFalse();

        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Bug6273Doc { Id = Guid.NewGuid() });
            session.QueueSqlCommand("select 1");
            await session.SaveChangesAsync();
        }

        // Before the fix the commit ran a runtime check (a migration with zero objects, under the migration
        // lock) and recorded StorageFeatures as checked afterwards
        checks.ContainsKey(typeof(StorageFeatures)).ShouldBeFalse();
    }

    [Fact(DisplayName = "CoreTests.Bugs.Bug_6273_queued_sql_skips_the_runtime_storage_features_check.queued_sql_still_creates_extended_schema_objects_at_runtime")]
    public async Task queued_sql_still_creates_extended_schema_objects_at_runtime()
    {
        var tableName = new PostgresqlObjectName(SchemaName, "bug_6273_extended");

        StoreOptions(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;

            var table = new Table(tableName);
            table.AddColumn<string>("name").AsPrimaryKey();
            opts.Storage.ExtendedSchemaObjects.Add(table);
        });

        // No eager apply: the queued insert is the first thing to touch the table
        await using (var session = theStore.LightweightSession())
        {
            session.QueueSqlCommand($"insert into {tableName.QualifiedName} (name) values (?)", "one");
            await session.SaveChangesAsync();
        }

        checkedFeatureTypes().ContainsKey(typeof(StorageFeatures)).ShouldBeTrue();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select count(*) from {tableName.QualifiedName}", conn);
        Convert.ToInt32(await cmd.ExecuteScalarAsync()).ShouldBe(1);
    }

    /// <summary>
    /// Weasel's record of the feature types it has checked on this database. Nothing public exposes it, and it is
    /// exactly the state #6273 is about: after an eager apply it lacks StorageFeatures.
    /// </summary>
    private ConcurrentDictionary<Type, bool> checkedFeatureTypes()
    {
        var field = typeof(DatabaseBase<NpgsqlConnection>)
            .GetField("_checks", BindingFlags.Instance | BindingFlags.NonPublic);

        field.ShouldNotBeNull("Weasel's DatabaseBase no longer keeps its checks in _checks; update this test");

        return (ConcurrentDictionary<Type, bool>)field.GetValue(theStore.Storage.Database)!;
    }
}
