using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Acceptance;

public class nullable_types : IntegrationContext
{
    [Fact]
    public async Task query_against_nullable_bool_not_true()
    {
        var target1 = new Target { NullableBoolean = null };
        theSession.Store(target1);

        var target2 = new Target { NullableBoolean = true };
        theSession.Store(target2);

        var target3 = new Target { NullableBoolean = false };
        theSession.Store(target3);

        await theSession.SaveChangesAsync();


        var list = await theSession.Query<Target>().Where(x => x.NullableBoolean != true).ToListAsync();
        list.Count.ShouldBe(2);
        list.Any(x => x.Id == target1.Id).ShouldBeTrue();
        list.Any(x => x.Id == target3.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task query_against_nullable_bool_not_false()
    {
        var target1 = new Target { NullableBoolean = null };
        theSession.Store(target1);

        var target2 = new Target { NullableBoolean = true };
        theSession.Store(target2);

        var target3 = new Target { NullableBoolean = false };
        theSession.Store(target3);

        await theSession.SaveChangesAsync();


        var list = await theSession.Query<Target>().Where(x => x.NullableBoolean != false).ToListAsync();
        list.Count.ShouldBe(2);
        list.Any(x => x.Id == target1.Id).ShouldBeTrue();
        list.Any(x => x.Id == target2.Id).ShouldBeTrue();
    }

    // #5635: a list of nullable scalars is the one projection whose handler AND selector are both
    // closed over the non-nullable struct -- NullableSelector<int> feeding
    // ListQueryHandler<int?> -- and both now come from SelectClauseResolvers rather than from a
    // reflective MakeGenericType. Null has to survive the trip as null rather than as 0.
    [Fact]
    public async Task project_a_list_of_nullable_scalars()
    {
        theSession.Store(new Target { String = "nullable-projection", NullableNumber = 3 });
        theSession.Store(new Target { String = "nullable-projection", NullableNumber = null });
        theSession.Store(new Target { String = "nullable-projection", NullableNumber = 7 });

        await theSession.SaveChangesAsync();

        var numbers = await theSession.Query<Target>().Where(x => x.String == "nullable-projection")
            .OrderBy(x => x.NullableNumber).Select(x => x.NullableNumber).ToListAsync();

        // Postgres sorts NULL last by default
        numbers.ShouldBe(new int?[] { 3, 7, null });
    }

    protected override async Task fixtureSetup()
    {
        await theStore.Advanced.ResetAllData();
    }

    public nullable_types(DefaultStoreFixture fixture) : base(fixture)
    {
    }
}
