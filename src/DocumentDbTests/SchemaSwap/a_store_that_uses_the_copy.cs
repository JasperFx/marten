using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Events.Daemon.Switchover;
using Marten.Schema;
using Npgsql;
using Shouldly;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public class SwapSubDoc: SwapDoc
{
    public string Extra { get; set; }
}

/// <summary>
///     marten#6519: the agents of a copy run the projection's code with a store whose sessions go to other tables for the
///     projection's own documents, and to the live ones for everything else.
/// </summary>
public class a_store_that_uses_the_copy: SchemaSwapContext
{
    private readonly Guid _id = Guid.NewGuid();

    private static SwitchoverTable[] tables(DocumentStore store)
        => [SwitchoverTable.For(store.Options.Storage.MappingFor(typeof(SwapDoc))), SwitchoverTable.For(store.Options.Storage.MappingFor(typeof(SwapItem)))];

    // The live store with a document of each type, and the store of the copy, whose tables are empty
    private async Task<(DocumentStore Live, DocumentStore Copy)> buildAsync(Action<StoreOptions> configure = null, string tenant = JasperFx.StorageConstants.DefaultTenantId)
    {
        var live = StoreWithDocumentsIn(Live, opts =>
        {
            opts.Schema.For<SwapDoc>().AddSubClass<SwapSubDoc>().Index(x => x.Number, x => x.IsConcurrent = true).Duplicate(x => x.Name).GinIndexJsonData();
            opts.Schema.For<SwapOrder>().ForeignKey<SwapItem>(x => x.ItemId);
            configure?.Invoke(opts);
        });
        await live.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await storeAsync(live, tenant, "live");

        DocumentMapping[] mappings = [live.Options.Storage.MappingFor(typeof(SwapDoc)), live.Options.Storage.MappingFor(typeof(SwapItem))];
        var copy = new CopyTables(mappings, TablePlace.Shadow, live.Options.Providers);
        var builder = new CopyTableBuilder(live.Options, tables(live));
        await ExecuteAsync("begin; " + builder.CreationScript(copy.Mappings) + " commit;");
        await using var conn = await OpenAsync();
        await builder.AddMissingPartitionsAsync(conn, TablePlace.Shadow, default);
        return (live, live.UsingCopyTables(copy));
    }

    private async Task storeAsync(DocumentStore store, string tenant, string source)
    {
        await using var session = store.LightweightSession(tenant);
        session.Store<SwapDoc>(new SwapSubDoc { Id = _id, Source = source, Name = source, Number = 1, Extra = source });
        session.Store(new SwapItem { Id = _id, Source = source });
        await session.SaveChangesAsync();
    }

    private static void partitioned(StoreOptions opts)
    {
        opts.Schema.For<SwapDoc>().MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue"));
        opts.Schema.For<SwapItem>().MultiTenantedWithPartitioning(x => x.ByHash("one", "two"));
        opts.Schema.For<SwapOrder>().MultiTenanted();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_tables_of_the_copy_are_what_the_live_ones_are(bool withPartitions)
    {
        var (live, _) = await buildAsync(withPartitions ? partitioned : null, withPartitions ? "red" : JasperFx.StorageConstants.DefaultTenantId);
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, "set search_path = ''");

        var findings = new SwitchFindings();
        await new SwitchChecks(tables(live), new SwitchoverSettings(), Live).CopyAsync(conn, null, TablePlace.Shadow, findings, default);
        findings.Problems.ShouldBeEmpty();
        findings.Notices.ShouldBeEmpty();
        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Shadow}'::regnamespace and relkind in ('r', 'p')")).ShouldBe(withPartitions ? 7 : 2);
        await live.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task every_way_to_read_and_write_goes_to_the_copy()
    {
        var (live, copy) = await buildAsync();

        // The live store has planned the same queries before
        foreach (var (store, source) in new[] { (live, "live"), (copy, "copy") })
        {
            if (store == copy)
            {
                await using var empty = copy.QuerySession();
                (await empty.LoadAsync<SwapDoc>(_id)).ShouldBeNull();
                (await empty.Query<SwapItem>().CountAsync()).ShouldBe(0);
                await storeAsync(copy, JasperFx.StorageConstants.DefaultTenantId, "copy");
            }

            foreach (var session in new IQuerySession[] { store.QuerySession(), store.LightweightSession(), store.IdentitySession(), store.DirtyTrackedSession() })
            {
                await using var _ = session;
                (await session.LoadAsync<SwapDoc>(_id)).Source.ShouldBe(source);
                (await session.LoadAsync<SwapSubDoc>(_id)).Extra.ShouldBe(source);
                (await session.LoadManyAsync<SwapItem>(_id)).Single().Source.ShouldBe(source);
                (await session.Query<SwapDoc>().Where(x => x.Name == source).SingleAsync()).Source.ShouldBe(source);
                (await session.Query<SwapSubDoc>().SingleAsync()).Source.ShouldBe(source);
                (await session.QueryAsync(new SwapDocById { Id = _id })).Source.ShouldBe(source);
                (await ((IDocumentStore)session.DocumentStore).QuerySession().LoadAsync<SwapItem>(_id)).Source.ShouldBe(source);

                var batch = session.CreateBatchQuery();
                var loaded = batch.Load<SwapDoc>(_id);
                var compiled = batch.Query(new SwapDocById { Id = _id });
                await batch.Execute();
                (await loaded).Source.ShouldBe(source);
                (await compiled).Source.ShouldBe(source);
            }
        }

        await using (var session = copy.LightweightSession())
        {
            session.DeleteWhere<SwapItem>(x => x.Source == "copy");
            session.Delete<SwapDoc>(_id);
            await session.SaveChangesAsync();
        }

        (await ScalarAsync<long>($"select count(*) from {Shadow}.mt_doc_swapdoc")).ShouldBe(0);
        (await ScalarAsync<long>($"select count(*) from {Shadow}.mt_doc_swapitem")).ShouldBe(0);
        await using var untouched = live.QuerySession();
        (await untouched.LoadAsync<SwapDoc>(_id)).Source.ShouldBe("live");
        (await untouched.LoadAsync<SwapItem>(_id)).Source.ShouldBe("live");
    }

    [Fact]
    public async Task a_document_of_another_projection_is_the_live_one()
    {
        var (live, copy) = await buildAsync();
        await using var session = copy.LightweightSession();
        session.Store(new SwapOrder { Id = _id, ItemId = _id });
        await session.SaveChangesAsync();
        await using var query = live.QuerySession();
        (await query.LoadAsync<SwapOrder>(_id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task the_session_of_another_tenant_uses_the_copy_as_well()
    {
        var (_, copy) = await buildAsync(partitioned, "red");
        await using var session = copy.LightweightSession("blue");
        ((IDocumentOperations)session.ForTenant("red")).Store(new SwapItem { Id = _id, Source = "copy" });
        await session.SaveChangesAsync();
        (await session.ForTenant("red").LoadAsync<SwapItem>(_id)).Source.ShouldBe("copy");
        (await ScalarAsync<string>($"select data ->> 'Source' from {Live}.mt_doc_swapitem")).ShouldBe("live");
    }

    [Fact]
    public async Task sql_that_names_a_live_table_is_refused_before_it_runs()
    {
        var (_, copy) = await buildAsync();
        foreach (var name in new[] { $"{Live}.mt_doc_swapdoc", $"\"{Live}\".\"mt_doc_swapdoc\"", "mt_doc_swapdoc" })
        {
            await using var session = copy.LightweightSession();
            (await Should.ThrowAsync<InvalidOperationException>(() => session.QueryAsync<SwapDoc>($"select data from {name}"))).Message.ShouldContain(Shadow);
            session.QueueSqlCommand($"delete from {name}");
            await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync());
        }

        await using var allowed = copy.LightweightSession();
        (await allowed.QueryAsync<long>($"select count(*) from {Shadow}.mt_doc_swapdoc where mt_doc_swapdoc.id is not null")).Single().ShouldBe(0);
        (await ScalarAsync<long>($"select count(*) from {Live}.mt_doc_swapdoc")).ShouldBe(1);
    }

    [Fact]
    public async Task a_partition_that_is_added_to_the_live_table_later_is_added_to_the_copy()
    {
        var (live, _) = await buildAsync(partitioned, "red");
        await ExecuteAsync($"create table {Live}.mt_doc_swapdoc_white partition of {Live}.mt_doc_swapdoc for values in ('white') with (fillfactor=70)");
        var builder = new CopyTableBuilder(live.Options, tables(live));

        var added = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var conn = await OpenAsync();
            return await builder.AddMissingPartitionsAsync(conn, TablePlace.Shadow, default);
        }));
        added.Sum().ShouldBe(1);
        (await ScalarAsync<string>($"select array_to_string(reloptions, ',') from pg_class where oid = '{Shadow}.mt_doc_swapdoc_white'::regclass")).ShouldBe("fillfactor=70");
    }

    // Keys between the two tables, each to the row with the same id
    private static Task addKeysAsync(string schema, string keys) => ExecuteAsync(string.Join(" ", (keys switch
    {
        "none" => Array.Empty<(string, string)>(),
        "doc to item" => [("mt_doc_swapdoc", "mt_doc_swapitem")],
        "item to doc" => [("mt_doc_swapitem", "mt_doc_swapdoc")],
        "circle" => [("mt_doc_swapdoc", "mt_doc_swapitem"), ("mt_doc_swapitem", "mt_doc_swapdoc")],
        "itself" => [("mt_doc_swapdoc", "mt_doc_swapdoc")],
        _ => throw new ArgumentOutOfRangeException(nameof(keys))
    }).Select(x => $"alter table {schema}.{x.Item1} add foreign key (tenant_id, id) references {schema}.{x.Item2} (tenant_id, id);").Append("select 1")));

    [Theory]
    [InlineData("none")]
    [InlineData("doc to item")]
    [InlineData("item to doc")]
    [InlineData("circle")]
    [InlineData("itself")]
    public async Task dropping_the_copy_goes_by_what_is_attached_to_it_and_can_be_repeated(string keys)
    {
        var (live, _) = await buildAsync(partitioned, "red");
        await addKeysAsync(Live, keys);

        // As right after a switch, with nothing followed yet: the live table's partitions are in the shadow schema. The key
        // of a table outside the switch no longer refers to the old one
        var outside = await ScalarAsync<string>($"select conname::text from pg_constraint where conrelid = '{Live}.mt_doc_swaporder'::regclass and contype = 'f' and conparentid = 0");
        await ExecuteAsync($"alter table {Live}.mt_doc_swaporder drop constraint {outside}");
        foreach (var table in new[] { "mt_doc_swapdoc", "mt_doc_swapitem" })
        {
            await ExecuteAsync($"begin; alter table {Live}.{table} set schema {Retired}; alter table {Shadow}.{table} set schema {Live}; commit");
        }

        await using var conn = await OpenAsync();
        var builder = new CopyTableBuilder(live.Options, tables(live));
        await builder.DropAsync(conn, TablePlace.Retired, new SwitchoverSettings(), default);
        await builder.DropAsync(conn, TablePlace.Retired, new SwitchoverSettings(), default);
        await builder.DropAsync(conn, TablePlace.Shadow, new SwitchoverSettings(), default);

        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Retired}'::regnamespace")).ShouldBe(0);
        (await ScalarAsync<long>($"select count(*) from pg_inherits where inhparent in ('{Live}.mt_doc_swapdoc'::regclass, '{Live}.mt_doc_swapitem'::regclass)")).ShouldBe(5);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => builder.DropAsync(conn, TablePlace.Live, new SwitchoverSettings(), default));
    }

    [Theory]
    [InlineData("none", 0)]
    [InlineData("doc to item", 1)]
    [InlineData("item to doc", 1)]
    [InlineData("circle", 2)]
    [InlineData("itself", 1)]
    public async Task the_copy_loses_the_partitions_that_live_has_not_and_keeps_its_foreign_keys(string keys, int howMany)
    {
        var (live, copy) = await buildAsync(opts =>
        {
            opts.Schema.For<SwapDoc>().MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue"));
            opts.Schema.For<SwapItem>().MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue"));
            opts.Schema.For<SwapOrder>().MultiTenanted();
        }, "red");
        foreach (var tenant in new[] { "red", "blue" }) await storeAsync(copy, tenant, "copy");
        await addKeysAsync(Shadow, keys);
        foreach (var table in new[] { "mt_doc_swapdoc", "mt_doc_swapitem" })
        {
            await ExecuteAsync($"alter table {Live}.{table} detach partition {Live}.{table}_red; drop table {Live}.{table}_red");
        }

        await using var conn = await OpenAsync();
        var builder = new CopyTableBuilder(live.Options, tables(live));
        for (var i = 0; i < 2; i++) await builder.DropPartitionsThatLiveHasNotAsync(conn, TablePlace.Shadow, new SwitchoverSettings(), default);

        (await ListAsync($"select distinct relname::text from pg_class where relnamespace = '{Shadow}'::regnamespace and relname like '%\\_red' order by 1")).ShouldBeEmpty();
        (await ScalarAsync<long>($"select count(*) from pg_constraint where connamespace = '{Shadow}'::regnamespace and contype = 'f' and conparentid = 0")).ShouldBe(howMany);
        foreach (var table in new[] { "mt_doc_swapdoc", "mt_doc_swapitem" })
        {
            (await ListAsync($"select tenant_id::text from {Shadow}.{table}")).ShouldBe(["blue"]);
        }
    }
}
