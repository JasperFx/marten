using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public class hashset_contains: IntegrationContext
{
    public hashset_contains(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(MySpecialType)];

    [Fact]
    public async Task Can_query_by_hashset_contains()
    {
        var value = Guid.NewGuid().ToString();
        theSession.Store(new MySpecialType(Guid.NewGuid(), value));
        await theSession.SaveChangesAsync();

        var hashset = new HashSet<string> { value };
        var items = await theSession
            .Query<MySpecialType>()
            .Where(x => hashset.Contains(x.Value))
            .ToListAsync();

        Assert.Single(items);
    }

    public record MySpecialType(Guid Id, string Value);
}
