using Marten.Testing.Documents;
using Xunit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public partial class where_clause_regressions: IntegrationContext
{
    public where_clause_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(ObjectWithGuids),
        typeof(TrackWarrantDetails),
        typeof(DeletableAggregate),
        typeof(Bug3027Object),
        typeof(Target),
        typeof(Entity4),
        typeof(StaticProbeDoc),
        typeof(CapturedNullableDoc),
        typeof(Person),
        typeof(Person3150),
        typeof(TestDoc),
        typeof(Entity),
    ];

    // Each folded class seeded its own documents before each of its own tests, and still does (#6365)
    protected override Task fixtureSetup()
    {
        var test = TestContext.Current.Test?.TestDisplayName ?? "";
        if (test.StartsWith("LinqTests.Bugs.Bug_5943_static_members_inside_predicates.")) return seed_5943();
        if (test.StartsWith("LinqTests.Bugs.Bug_1703_Equality_Not_Symmetric.")) return seed_1703();
        return Task.CompletedTask;
    }


    // This class used to own a schema of its own; on the shared store it starts from empty tables

    public record NestedObject(Guid[] Guids, Guid[] MoreGuids, List<NestedObject> Obj);
    public record ObjectWithGuids(Guid Id, NestedObject NestedObject, string SomeText);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2934_multiple_nested_conditionals.broken_linq_condition_1")]
    public async Task broken_linq_condition_1()
    {
        var array = new[] { Guid.NewGuid() };

        await theSession.Query<ObjectWithGuids>().Where(x =>
                !array.Any()
                || x.NestedObject.Guids.Any(z => array.Contains(z))
                || x.NestedObject.MoreGuids.Any(z => array.Contains(z)))
            .ToListAsync();
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2934_multiple_nested_conditionals.Bug_3025_broken_linq_condition_2")]
    public async Task Bug_3025_broken_linq_condition_2()
    {
        var parameterIds = new[] { Guid.NewGuid() };
        var guid = Guid.NewGuid();

        await theSession.Query<ObjectWithGuids>().Where(x =>
                !parameterIds.Any()
                || x.NestedObject.Guids.Any(z => parameterIds.Contains(z))
                && guid == x.Id)
            .ToListAsync();
    }
}
