using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Schema;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public class Bug_2810_distinct_plus_include: IntegrationContext
{
    public Bug_2810_distinct_plus_include(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(MainTable)];

    [Fact]
    public async Task do_not_blow_up()
    {
        var exportId = 34;
        var includedTableDocuments = new List<IncludedTable>();
        var skip = 30;
        var take = 10;

        var results = await theSession.Query<MainTable>()
            .Include(x => x.IncludedTableId, includedTableDocuments)
            .Where(i => i.ExportId == exportId)
            .OrderBy(i => i.IncludedTableId)
            .Select(i => i.IncludedTableId)
            .Distinct()
            .Skip(skip)
            .Take(take)
            .ToListAsync();
    }
}

public class MainTable
{
    [Identity]
    public string Id { get; set; }
    public string IncludedTableId { get; set; }
    public int ExportId { get; set; }
}

public class IncludedTable
{
    public string Id { get; set; }
    public string OtherProperty { get; set; }
}
