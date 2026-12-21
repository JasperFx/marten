using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public class Bug_2896_count_plus_HashSet: IntegrationContext
{
    public Bug_2896_count_plus_HashSet(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(User)];

    [Fact]
    public async Task try_to_query()
    {
        var guidList = new HashSet<Guid>() { Guid.NewGuid() };
        var count = await theSession
            .Query<User>()
            .Where(x=> guidList.Contains(x.Id))
            .CountAsync();
    }
}
