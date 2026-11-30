#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Documents;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace CoreTests;

public class IndexedParcel
{
    public Guid Id { get; set; }
    public string State { get; set; } = "";
    public string Carrier { get; set; } = "";
    public int Weight { get; set; }
}

/// <summary>
/// marten#6208 / jasperfx#1319: what only PostgreSQL can say about <c>DescribeIndexUsageAsync</c>. The cross-store
/// shape (flags, order, unknown type, sub-classes) is <c>DocumentIndexUsageCompliance</c>; here are the numbers: a
/// scan through an index is counted, an index of a partitioned table is reported once with its partitions summed,
/// and the statistics window.
/// </summary>
public class document_store_diagnostics_index_usage_tests: OneOffConfigurationsContext
{
    private static readonly string ParcelType = typeof(IndexedParcel).FullNameInCode();

    private IDocumentStoreDiagnostics Diagnostics => theStore;

    /// <summary>
    /// PostgreSQL's statistics trail the work: each connection flushes its counts at most once a second, and on
    /// going idle (up to ten seconds later), so a fact about a count waits for it.
    /// </summary>
    private async Task<IndexUsage> IndexEventuallyAsync(string member, Func<IndexUsage, bool> counted)
    {
        IndexUsage index = null!;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            var report = (await Diagnostics.DescribeIndexUsageAsync(ParcelType))!;
            index = report.Indexes.Single(x => x.Definition.Contains(member));
            if (counted(index)) break;
            await Task.Delay(250);
        }

        return index;
    }

    private async Task SeedAsync(int count)
    {
        await theStore.BulkInsertDocumentsAsync(Enumerable.Range(0, count).Select(i => new IndexedParcel
        {
            Id = Guid.NewGuid(), State = i % 1000 == 0 ? "MO" : "TX", Carrier = $"c{i % 7}", Weight = i
        }));
    }

    [Fact]
    public async Task a_read_through_an_index_is_counted()
    {
        StoreOptions(opts => opts.Schema.For<IndexedParcel>().Index(x => x.State));
        await SeedAsync(5000);

        await using (var conn = theStore.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync();
            await using var analyze = conn.CreateCommand();
            analyze.CommandText = $"analyze {theStore.StorageFeatures.MappingFor(typeof(IndexedParcel)).TableName.QualifiedName}";
            await analyze.ExecuteNonQueryAsync();
        }

        // Five rows in 5,000: the state index is the plan
        await using (var query = theStore.QuerySession())
        {
            for (var i = 0; i < 3; i++)
            {
                (await query.Query<IndexedParcel>().Where(x => x.State == "MO").ToListAsync()).Count.ShouldBe(5);
            }
        }

        var state = await IndexEventuallyAsync("State", x => x.Scans > 0 && x.WritesSinceWindowStart >= 5000);

        state.Scans.ShouldNotBeNull().ShouldBeGreaterThan(0);
        state.IsUnique.ShouldBeFalse();
        state.SizeBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        state.WritesSinceWindowStart.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(5000);
    }

    [Fact]
    public async Task the_report_says_which_postgresql_and_what_the_counters_cover()
    {
        StoreOptions(opts => opts.Schema.For<IndexedParcel>().UniqueIndex(x => x.Weight));
        await SeedAsync(10);

        var report = (await Diagnostics.DescribeIndexUsageAsync("IndexedParcel"))!;

        report.DocumentTypeName.ShouldBe("IndexedParcel");
        report.Engine.ShouldStartWith("PostgreSQL ");
        report.Note.ShouldNotBeNull().ShouldContain("read replica");

        var primaryKey = report.Indexes.Single(x => x.IsPrimaryKey);
        primaryKey.IsUnique.ShouldBeTrue();
        report.Indexes.Single(x => !x.IsPrimaryKey).IsUnique.ShouldBeTrue();
    }

    [Fact]
    public async Task an_index_of_a_partitioned_table_is_reported_once()
    {
        StoreOptions(opts =>
        {
            opts.Policies.AllDocumentsAreMultiTenantedWithPartitioning(x => x.ByList()
                .AddPartition("red", "red")
                .AddPartition("blue", "blue"));
            opts.Schema.For<IndexedParcel>().Index(x => x.Carrier);
        });

        await using (var red = theStore.LightweightSession("red"))
        {
            red.Store(new IndexedParcel { Id = Guid.NewGuid(), Carrier = "ups" });
            await red.SaveChangesAsync();
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            blue.Store(new IndexedParcel { Id = Guid.NewGuid(), Carrier = "fedex" });
            await blue.SaveChangesAsync();
        }

        var report = (await Diagnostics.DescribeIndexUsageAsync(ParcelType))!;

        // The parent table's indexes, once each, not one per partition
        var names = report.Indexes.Select(x => x.Name).ToList();
        names.ShouldBe(names.Distinct().ToList());
        names.ShouldAllBe(x => !x.Contains("_red") && !x.Contains("_blue"));

        var carrier = await IndexEventuallyAsync("Carrier", x => x.WritesSinceWindowStart >= 2);
        carrier.SizeBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        carrier.WritesSinceWindowStart.ShouldBe(2);
    }

    [Fact]
    public async Task a_type_whose_table_does_not_exist_yet_reports_no_indexes_and_says_why()
    {
        StoreOptions(opts => opts.Schema.For<IndexedParcel>().Index(x => x.State));

        var report = (await Diagnostics.DescribeIndexUsageAsync(ParcelType))!;

        report.Indexes.ShouldBeEmpty();
        report.Note.ShouldNotBeNull().ShouldContain("does not exist");
    }
}
