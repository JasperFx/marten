using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Schema;
using Npgsql;
using Shouldly;
using Weasel.Postgresql.Tables.Partitioning;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>Question 3 of marten#6519: a partitioned document table is a tree of tables, and each one moves by itself.</summary>
public class partitioned_documents_across_a_swap: SchemaSwapContext
{
    public enum Shape { TenantList, TenantHash, MemberRange, MartenManaged }

    private void configure(StoreOptions opts, Shape shape)
    {
        var doc = opts.Schema.For<SwapDoc>().Index(x => x.Name);
        switch (shape)
        {
            case Shape.TenantList:
                doc.MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue"));
                break;
            case Shape.TenantHash:
                doc.MultiTenantedWithPartitioning(x => x.ByHash("h0", "h1", "h2"));
                break;
            case Shape.MemberRange:
                doc.MultiTenanted().PartitionOn(x => x.Number,
                    x => x.ByRange().AddRange("low", 0, 10).AddRange("high", 10, 20));
                break;
            case Shape.MartenManaged:
                doc.MultiTenanted();
                opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement(Live);
                break;
        }
    }

    private async Task<DocumentStore> buildAsync(Shape shape)
    {
        DocumentStore live = null;
        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            var store = StoreWithDocumentsIn(schema, opts => configure(opts, shape));
            live ??= store;
            if (shape == Shape.MartenManaged)
            {
                await store.Advanced.AddMartenManagedTenantsAsync(default, "red", "blue");
            }

            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            foreach (var tenant in new[] { "red", "blue" })
            {
                await using var session = store.LightweightSession(tenant);
                session.Store(new SwapDoc { Id = idFor(tenant), Source = source, Name = tenant, Number = 5 });
                await session.SaveChangesAsync();
            }
        }

        return live;
    }

    private static Guid idFor(string tenant) =>
        tenant == "red" ? new Guid("00000000-0000-0000-0000-000000000001") : new Guid("00000000-0000-0000-0000-000000000002");

    // Tables and indexes of the document in one schema
    private static Task<System.Collections.Generic.List<string>> relationsIn(string schema) =>
        ListAsync($"select c.relname::text from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{schema}' and c.relname like '%swapdoc%' and c.relkind in ('r', 'p', 'i', 'I') order by 1");

    [Theory]
    [InlineData(Shape.TenantList)]
    [InlineData(Shape.TenantHash)]
    [InlineData(Shape.MemberRange)]
    [InlineData(Shape.MartenManaged)]
    public async Task set_schema_on_the_parent_leaves_the_partitions_and_their_indexes_behind(Shape shape)
    {
        await buildAsync(shape);
        var partitions = await ListAsync($"select relid::text from pg_partition_tree('{Live}.{DocTable}') where level > 0");
        partitions.Count.ShouldBeGreaterThan(1);

        await ExecuteAsync($"alter table {Live}.{DocTable} set schema {Retired}");

        (await relationsIn(Retired)).ShouldContain(DocTable);
        var leftBehind = await ListAsync($"select relid::text from pg_partition_tree('{Retired}.{DocTable}') where level > 0");

        // Still attached to the parent, still in the live schema, and so are their indexes
        leftBehind.ShouldBe(partitions);
        leftBehind.ShouldAllBe(x => x.StartsWith(Live + "."));
        (await ScalarAsync<long>(
            $"select count(*) from pg_index i join pg_class c on c.oid = i.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Live}' and i.indrelid in (select relid from pg_partition_tree('{Retired}.{DocTable}') where level > 0)"))
            .ShouldBeGreaterThanOrEqualTo(partitions.Count);
    }

    [Fact]
    public async Task swapping_only_the_parents_raises_no_error_and_leaves_the_live_rows_in_the_shadow_schema()
    {
        var store = await buildAsync(Shape.TenantList);
        await ExecuteAsync(
            $"begin; alter table {Live}.{DocTable} set schema {Retired}; alter table {Shadow}.{DocTable} set schema {Live}; commit;");

        await using (var session = store.QuerySession("red"))
        {
            (await session.LoadAsync<SwapDoc>(idFor("red"))).Source.ShouldBe("shadow");
        }

        // Which means that cleaning up the "empty" shadow schema deletes live documents
        await ExecuteAsync($"drop schema {Shadow} cascade");
        (await ScalarAsync<long>($"select count(*) from {Live}.{DocTable}")).ShouldBe(0);
    }

    [Theory]
    [InlineData(Shape.TenantList)]
    [InlineData(Shape.TenantHash)]
    [InlineData(Shape.MemberRange)]
    [InlineData(Shape.MartenManaged)]
    public async Task moving_every_member_of_the_tree_in_one_transaction_swaps_the_document(Shape shape)
    {
        var store = await buildAsync(shape);
        var before = await relationsIn(Live);
        (await relationsIn(Shadow)).ShouldBe(before);

        await SwapAsync();

        // Tables, partitions (default ones too), and indexes: the names the code expects, and nothing left over
        (await relationsIn(Live)).ShouldBe(before);
        (await relationsIn(Retired)).ShouldBe(before);
        (await relationsIn(Shadow)).ShouldBeEmpty();
        before.ShouldContain(x => x.StartsWith(DocTable + "_"));

        foreach (var tenant in new[] { "red", "blue" })
        {
            await using var session = store.LightweightSession(tenant);
            var doc = await session.LoadAsync<SwapDoc>(idFor(tenant));
            doc.Source.ShouldBe("shadow");
            doc.Source = "written after the swap";
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        (await ScalarAsync<long>($"select count(*) from {Live}.{DocTable} where data ->> 'Source' = 'written after the swap'")).ShouldBe(2);
        (await ScalarAsync<long>($"select count(*) from {Retired}.{DocTable} where data ->> 'Source' = 'live'")).ShouldBe(2);

        // A store that has no memory of the old tables sees no drift
        var fresh = StoreWithDocumentsIn(Live, opts => configure(opts, shape));
        await fresh.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task a_default_partition_moves_with_the_others()
    {
        await buildAsync(Shape.TenantList);
        await using (var session = StoreWithDocumentsIn(Shadow, opts => configure(opts, Shape.TenantList)).LightweightSession("green"))
        {
            session.Store(new SwapDoc { Id = Guid.NewGuid(), Source = "shadow" });
            await session.SaveChangesAsync();
        }

        await SwapAsync();

        (await ListAsync($"select tableoid::regclass::text from {Live}.{DocTable} where tenant_id = 'green'"))
            .ShouldBe([$"{Live}.{DocTable}_default"]);
    }

    [Fact]
    public async Task a_tenant_added_while_the_copy_is_built_has_no_partition_after_the_swap()
    {
        var store = await buildAsync(Shape.MartenManaged);

        // The application only knows the live table
        await store.Advanced.AddMartenManagedTenantsAsync(default, "green");
        await using (var session = store.LightweightSession("green"))
        {
            session.Store(new SwapDoc { Id = Guid.NewGuid(), Source = "live" });
            await session.SaveChangesAsync();
        }

        await SwapAsync();

        await using var after = store.LightweightSession("green");
        after.Store(new SwapDoc { Id = Guid.NewGuid(), Source = "after" });
        var ex = await Should.ThrowAsync<Exception>(() => after.SaveChangesAsync());
        (ex as PostgresException ?? ex.InnerException as PostgresException).ShouldNotBeNull().SqlState.ShouldBe("23514");
    }
}
