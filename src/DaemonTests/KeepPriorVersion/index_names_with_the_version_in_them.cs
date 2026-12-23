using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Schema;
using NpgsqlTypes;
using Shouldly;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: a large composite names its indexes by hand, with the constant that is the version in the name
/// </summary>
public class index_names_with_the_version_in_them: CompositeContext
{
    // What an application has in one place, and what it changes for a new version
    private static void configure(StoreOptions opts, int Version, bool keep, bool changed = false)
    {
        opts.Schema.For<OrderDetail>()
            .Index(x => x.Customer, c => c.Name = $"idx_details_{Version}_customer")
            .Index(x => x.Region!, c =>
            {
                c.Name = $"idx_details_{Version}_region_search";
                c.Casing = ComputedIndex.Casings.Lower;
            })
            .UniqueIndex($"udx_details_{Version}_customer_amount", x => x.Customer, x => x.Amount, x => x.Id)
            .IndexLastModified(c => c.Name = $"idx_details_{Version}_modified")
            .GinIndexJsonData(c => c.Name = $"idx_details_{Version}_gin")
            .NgramIndex(c => c.Name = $"idx_details_{Version}_by_ngram", x => x.By)
            .FullTextIndex(c => c.Name = $"idx_details_{Version}_text", x => x.Customer)
            .Duplicate(x => x.Amount, configure: c => c.Name = $"idx_details_{Version}_amount")
            .Index(x => x.OrderBy); // named by Marten

        if (changed)
        {
            opts.Schema.For<OrderDetail>()
                .Duplicate(x => x.LoadedOrderBy, configure: c => c.Name = $"idx_details_{Version}_loaded");
        }

        Orders(opts, "release " + Version, (uint)Version, p =>
        {
            if (keep) p.KeepPriorVersion((uint)Version - 1);
        });
    }

    private Task<string[]> definitions(string table) => List(
        $"select indexdef from pg_indexes where schemaname = '{SchemaName}' and tablename = '{table}' order by 1");

    [Fact]
    public async Task nothing_has_to_be_written_differently()
    {
        var order = Guid.NewGuid();
        StoreOptions(opts => configure(opts, 52, false));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await Place(order, "blue", 1);
        await CatchUp();

        var before = await definitions("mt_doc_orderdetail_52");
        before.Length.ShouldBe(10);
        var oids = await List($"select indexrelid from pg_index where indrelid = '{SchemaName}.mt_doc_orderdetail_52'::regclass order by 1");

        NextRelease(opts => configure(opts, 53, true, changed: true));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await CatchUp();

        // Not one of them was made again
        (await definitions("mt_doc_orderdetail_52")).ShouldBe(before);
        (await List($"select indexrelid from pg_index where indrelid = '{SchemaName}.mt_doc_orderdetail_52'::regclass order by 1"))
            .ShouldBe(oids);

        // The same ones on the new table, and the one that is new
        var after = (await definitions("mt_doc_orderdetail_53")).Select(x => x.Replace("53", "52")).ToArray();
        after.Except(before).ShouldHaveSingleItem().ShouldContain("idx_details_52_loaded");
        before.Except(after).ShouldBeEmpty();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        // Once the prior version is gone from the code, nothing about the new table changes
        var kept = await definitions("mt_doc_orderdetail_53");
        NextRelease(opts => configure(opts, 53, false, changed: true));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await definitions("mt_doc_orderdetail_53")).ShouldBe(kept);
    }

    [Fact]
    public async Task a_database_that_is_new_gets_both_with_different_names()
    {
        StoreOptions(opts => configure(opts, 53, true, changed: true));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await IndexesOf("mt_doc_orderdetail_52")).ShouldContain("idx_details_52_customer");
        (await IndexesOf("mt_doc_orderdetail_53")).ShouldContain("idx_details_53_customer");
    }

    /// <summary>
    ///     The table of the prior version has that name, now and after the prior version is gone from the code. So there
    ///     is no name Marten could make up for the new table that is still right by then.
    /// </summary>
    [Fact]
    public void a_name_without_the_version()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<OrderDetail>().Index(x => x.Customer, c => c.Name = "idx_details_customer");
            Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1));
        });

        Should.Throw<InvalidProjectionException>(() => theStore.Options.Storage.MappingFor(typeof(OrderDetail)))
            .Message.ShouldContain("idx_details_customer_2");
    }
}
