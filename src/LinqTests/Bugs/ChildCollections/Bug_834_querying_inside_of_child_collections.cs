using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten.Testing.Harness;
using Shouldly;
using Marten;
namespace LinqTests.Bugs;

public partial class child_collection_regressions: IntegrationContext
{

    public class Contact {
        public List<string> Tags {get;set;}
        public Guid Id { get; set; }
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_834_querying_inside_of_child_collections.can_query_with_condition_within_any")]
    public async Task can_query_with_condition_within_any()
    {
        var c1 = new Contact{Tags = new List<string>{"AA", "B", "C"}};
        var c2 = new Contact{Tags = new List<string>{"B", "AC", "D"}};
        var c3 = new Contact{Tags = new List<string>{"H", "I", "J"}};

        await theStore.BulkInsertAsync(new Contact[]{c1, c2, c3});

        (await theSession.Query<Contact>().Where(x => x.Tags.Any(t => t.StartsWith("A"))).AnyAsync())
            .ShouldBeTrue();

        (await theSession.Query<Contact>()
            .CountAsync(x => x.Tags.Any(t => t.StartsWith("A")))).ShouldBe(2);
    }
}
