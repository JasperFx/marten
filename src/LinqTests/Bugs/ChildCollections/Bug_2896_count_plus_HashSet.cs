using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public partial class child_collection_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2896_count_plus_HashSet.try_to_query")]
    public async Task try_to_query()
    {
        var guidList = new HashSet<Guid>() { Guid.NewGuid() };
        var count = await theSession
            .Query<User>()
            .Where(x=> guidList.Contains(x.Id))
            .CountAsync();
    }
}
