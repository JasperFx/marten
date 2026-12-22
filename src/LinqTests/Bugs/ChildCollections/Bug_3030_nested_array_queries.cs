using Marten.Testing.Documents;
using Xunit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public partial class child_collection_regressions: IntegrationContext
{
    public child_collection_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(RootObject),
        typeof(Bug2563Target),
        typeof(SimpleRecord),
        typeof(Issue4282Target),
        typeof(User),
        typeof(MySpecialType),
        typeof(ObjectWithGuids),
        typeof(Something),
        typeof(IndexedArrayDoc),
        typeof(Purchase),
    ];

    // Each folded class seeded its own documents before each of its own tests, and still does (#6365)
    protected override Task fixtureSetup()
    {
        var test = TestContext.Current.Test?.TestDisplayName ?? "";
        if (test.StartsWith("LinqTests.Bugs.Bug_561_negation_of_query_on_contains.")) return seed_561();
        if (test.StartsWith("LinqTests.Bugs.Bug_5949_indexing_document_arrays.")) return seed_5949();
        return Task.CompletedTask;
    }


    // This class used to own a schema of its own; on the shared store it starts from empty tables

    public sealed record NestedObject2(List<Guid> MyPileOfGuids);
    public sealed record NestedObject1(List<NestedObject2> NestedObject2s);
    public sealed record RootObject(Guid Id, NestedObject1 NestedObject);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3030_nested_array_queries.Bug_nested_array_querying")]
    public async Task Bug_nested_array_querying()
    {
        var searchGuid = Guid.NewGuid();

        var entity = new RootObject(Guid.NewGuid(),
            new NestedObject1([new([searchGuid])]));

        theSession.Store(entity);
        await theSession.SaveChangesAsync();

        var result = await theSession.Query<RootObject>()
            .Where(x => x.NestedObject.NestedObject2s.Any(y => y.MyPileOfGuids.Contains(searchGuid)))
            .SingleOrDefaultAsync();

        result.ShouldNotBeNull();
    }
}
