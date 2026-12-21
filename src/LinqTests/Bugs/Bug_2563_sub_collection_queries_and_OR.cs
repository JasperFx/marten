using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public class Bug_2563_sub_collection_queries_and_OR: IntegrationContext
{
    public Bug_2563_sub_collection_queries_and_OR(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Bug2563Target)];


    [Fact]
    public async Task get_distinct_number()
    {
        theStore.Options.Schema.For<Bug2563Target>()
            .Duplicate(x => x.UserIds);

        theSession.Store(new Bug2563Target {Id = 1, IsPublic = false, UserIds = [1, 2, 3, 4, 5, 6]});
        theSession.Store(new Bug2563Target {Id = 2, IsPublic = false, UserIds = [] });
        theSession.Store(new Bug2563Target {Id = 3, IsPublic = true, UserIds = [1, 2, 3]});
        theSession.Store(new Bug2563Target {Id = 4, IsPublic = true, UserIds = [1, 2, 6]});
        theSession.Store(new Bug2563Target {Id = 5, IsPublic = false, UserIds = [4, 5, 6]});
        theSession.Store(new Bug2563Target {Id = 6, IsPublic = true, UserIds = [10]});

        await theSession.SaveChangesAsync();
        var result1 = await theSession.Query<Bug2563Target>()
            .Where(x => x.IsPublic == false || x.UserIds.Contains(10))
            .ToListAsync();

        result1.Count.ShouldBeEquivalentTo(4);

        // This should pass without any error as the query will return results
        var result2 = await theSession.Query<Bug2563Target>().Where(x => x.IsPublic || x.UserIds.Contains(5)).ToListAsync();

        result2.ShouldContain(x => x.Id == 1);
        result2.ShouldContain(x => x.Id == 5);
    }

    public class Bug2563Target
    {
        public int Id { get; set; }

        public bool IsPublic { get; set; }

        public int[] UserIds { get; set; }
    }
}

