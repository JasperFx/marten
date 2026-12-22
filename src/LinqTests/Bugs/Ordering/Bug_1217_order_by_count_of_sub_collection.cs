using Xunit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Linq.Parsing;
using Marten.Schema;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public partial class ordering_regressions: IntegrationContext
{
    public ordering_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(Target),
        typeof(TargetRoot),
        typeof(Machine),
        typeof(ReorderedDoc),
        typeof(ComputedKeyDoc),
        typeof(OrderDoc),
        typeof(ClosedOrderingDoc),
        typeof(KeyParent),
        typeof(KeyCustomer),
        typeof(KeyOrder),
        typeof(Car),
        typeof(Bug6318Item),
    ];

    // Each folded class seeded its own documents before each of its own tests, and still does (#6365)
    protected override Task fixtureSetup()
    {
        var test = TestContext.Current.Test?.TestDisplayName ?? "";
        if (test.StartsWith("LinqTests.Bugs.Bug_5959_second_order_by_resets.")) return seed_5959();
        if (test.StartsWith("LinqTests.Bugs.Bug_5957_computed_ordering_keys.")) return seed_5957();
        if (test.StartsWith("LinqTests.Bugs.Bug_5955_order_by_after_projection.")) return seed_5955();
        if (test.StartsWith("LinqTests.Bugs.Bug_5950_ordering_by_a_closed_value.")) return seed_5950();
        if (test.StartsWith("LinqTests.Bugs.Bug_5968_computed_ordering_keys_over_children_and_joins.")) return seed_5968();
        if (test.StartsWith("LinqTests.Bugs.query_with_order_by.")) return seed_query_with_order_by();
        return Task.CompletedTask;
    }


    // This class used to own a schema of its own; on the shared store it starts from empty tables

    [Fact(DisplayName = "LinqTests.Bugs.Bug_1217_order_by_count_of_sub_collection.can_order_by_array_length")]
    public async Task can_order_by_array_length()
    {
        var targets = Target.GenerateRandomData(100).ToArray();
        await theStore.BulkInsertAsync(targets);

        Expression<Func<Target, int>> expression = x => x.Children.Length;
        var memberInfos = MemberFinder.Determine(expression.Body);
        memberInfos.Length.ShouldBe(2);

        (await theSession.Query<Target>().OrderBy(x => x.Children.Length).ToListAsync()).ShouldNotBeNull();
    }


    [Fact(DisplayName = "LinqTests.Bugs.Bug_1217_order_by_count_of_sub_collection.query_by_list_sub_collection_count")]
    public async Task query_by_list_sub_collection_count()
    {
        // Just a smoke test here
        var list = await theSession.Query<TargetRoot>().OrderBy(x => x.ChildsLevel1.Count()).ToListAsync();
        list.ShouldNotBeNull();
    }
}

public class TargetRoot
{
    public Guid Id { get; set; }
    public string Name { get; set; }

    public ICollection<ChildLevel1> ChildsLevel1 { get; set; }
}

public class ChildLevel1
{
    public Guid Id { get; set; }
    public string Name { get; set; }

    public ICollection<ChildLevel2> ChildsLevel2 { get; set; }
}

public class ChildLevel2
{
    public Guid Id { get; set; }
    public string Name { get; set; }
}

