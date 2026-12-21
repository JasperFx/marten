using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_2383_contains_in_where_clause: IntegrationContext
{
    public Bug_2383_contains_in_where_clause(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Something)];

    [Fact]
    public async Task can_query_through()
    {
        theSession.Store(new Something { Id = "4", Message = "Does this work?" });
        await theSession.SaveChangesAsync();

        var ids = new string[1] { "4" };

        var results = await theSession.Query<Something>()
            .Where(s => ids.Contains(s.Id))
            .ToListAsync();

        results.Count.ShouldBe(1);
    }

    [Fact]
    public async Task can_query_through_deeper()
    {
        theSession.Store(new Something { Id = "4", Message = "Does this work?", Child = new SomeChild{Id = "3"}});
        await theSession.SaveChangesAsync();

        var ids = new string[1] { "3" };

        var results = await theSession.Query<Something>()
            .Where(s => ids.Contains(s.Child.Id))
            .ToListAsync();

        results.Count.ShouldBe(1);
    }
}

public class Something
{
    public string Id { get; set; }
    public string Message { get; set; }

    public SomeChild Child { get; set; }
}

public class SomeChild
{
    public string Id { get; set; }
}
