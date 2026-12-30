using System;
using System.IO;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// The HStore tag index has <c>fastupdate</c> off, so that tag reads never scan a list of pending entries. A store
/// that already has the index gets the option changed in place, because rebuilding it blocks writes to mt_events.
/// </summary>
public class hstore_tag_index_fastupdate: OneOffConfigurationsContext
{
    private const string Index = EventGraph.HStoreTagIndexName;

    private DocumentStore storeFor(bool partitioned = false, bool concurrent = false, bool ignored = false,
        AutoCreate autoCreate = AutoCreate.All)
    {
        return StoreOptions(opts =>
        {
            opts.AutoCreateSchemaObjects = autoCreate;

            // A concurrent index waits for every open transaction in the database (#5308)
            opts.CommandTimeout = 300;

            opts.Events.AddEventType<StudentEnrolled>();
            opts.Events.DcbStorageMode = DcbStorageMode.HStore;
            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.UseArchivedStreamPartitioning = partitioned;
            opts.Events.BuildHStoreTagIndexConcurrently = concurrent;
            if (ignored) opts.Events.IgnoreIndex(Index);
        }, cleanAll: false);
    }

    private async Task<T> query<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)await cmd.ExecuteScalarAsync();
    }

    private Task execute(string sql) => query<object>(sql + "; select null");

    private async Task startOver()
    {
        await execute($"drop schema if exists {SchemaName} cascade");
        SchemaName.ShouldNotBe("public");
    }

    // The tag index, and its partitions' indexes, that hold entries: "name:options"
    private Task<string[]> storedIndexes() => query<string[]>(
        $"""
         select array_agg(c.relname || ':' || coalesce(array_to_string(c.reloptions, ','), '') order by c.relname)
         from pg_index i join pg_class c on c.oid = i.indexrelid
         where c.relkind = 'i' and c.relnamespace = '{SchemaName}'::regnamespace and pg_get_indexdef(c.oid) like '%gin (tags)%'
         """);

    // Changes when an index is rebuilt
    private Task<string[]> indexFiles() => query<string[]>(
        $"""
         select array_agg(c.relfilenode::text order by c.relname) from pg_index i join pg_class c on c.oid = i.indexrelid
         where c.relkind = 'i' and c.relnamespace = '{SchemaName}'::regnamespace and pg_get_indexdef(c.oid) like '%gin (tags)%'
         """);

    // What an older Marten created, with entries in its pending list
    private async Task replaceWithTheOldIndex()
    {
        await execute($"drop index {SchemaName}.{Index}");
        await execute($"create index {Index} on {SchemaName}.mt_events using gin (tags)");
        await appendTagged();
    }

    private async Task<Guid> appendTagged()
    {
        var student = new StudentId(Guid.NewGuid());
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(),
            session.Events.BuildEvent(new StudentEnrolled("Alice", "Math")).WithTag(student));
        await session.SaveChangesAsync();
        return student.Value;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task a_new_index_has_it_off(bool partitioned, bool concurrent)
    {
        storeFor(partitioned, concurrent);
        await startOver();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var indexes = await storedIndexes();
        indexes.Length.ShouldBe(partitioned ? 2 : 1);
        indexes.ShouldAllBe(x => x.EndsWith(":fastupdate=off"));

        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_existing_index_is_changed_and_not_rebuilt(bool partitioned)
    {
        storeFor(partitioned);
        await startOver();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await replaceWithTheOldIndex();

        (await storedIndexes()).ShouldAllBe(x => x.EndsWith(":"));
        var files = await indexFiles();

        // As an upgraded application does it
        storeFor(partitioned, autoCreate: AutoCreate.CreateOrUpdate);
        var migration = await theStore.Storage.Database.CreateMigrationAsync();
        var script = new StringWriter();
        migration.WriteAllUpdates(script, theStore.Options.Advanced.Migrator, AutoCreate.CreateOrUpdate);
        script.ToString().ShouldContain("fastupdate = off");
        script.ToString().ShouldNotContain("drop index", Case.Insensitive);
        script.ToString().ShouldNotContain("create index", Case.Insensitive);

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await storedIndexes()).ShouldAllBe(x => x.EndsWith(":fastupdate=off"));
        (await indexFiles()).ShouldBe(files);

        // The entries that were pending went into the index
        foreach (var index in await storedIndexes())
        {
            (await query<long>($"select gin_clean_pending_list('{SchemaName}.{index.Split(':')[0]}'::regclass)")).ShouldBe(0);
        }

        // A partitioned parent index keeps its old options for good, and that must not count as drift
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        await appendTagged();
    }

    [Fact]
    public async Task an_index_left_to_the_operator_is_left_alone()
    {
        storeFor();
        await startOver();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await replaceWithTheOldIndex();

        storeFor(ignored: true);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        (await storedIndexes()).ShouldAllBe(x => x.EndsWith(":"));
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task turning_on_archived_partitioning_with_the_old_index()
    {
        storeFor();
        await startOver();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await replaceWithTheOldIndex();

        // The option is changed and mt_events is rebuilt in one migration
        storeFor(partitioned: true);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var indexes = await storedIndexes();
        indexes.Length.ShouldBe(2);
        indexes.ShouldAllBe(x => x.EndsWith(":fastupdate=off"));
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
