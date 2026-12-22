using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public partial class child_collection_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables

    public record SimpleRecord(Guid Id);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3003_negation_and_list_of_guids.broken_linq_condition_2")]
    public async Task broken_linq_condition_2()
    {
        var filterA = new List<Guid>() { Guid.NewGuid()};

        await theSession.Query<SimpleRecord>().Where(x =>
                !filterA.Any() || filterA.Contains(x.Id))
            .ToListAsync();
    }
}
