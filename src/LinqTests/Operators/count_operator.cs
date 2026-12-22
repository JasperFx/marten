using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Operators;

public class count_operator: IntegrationContext
{
    [Fact]
    public async Task count_matching_properties_within_type()
    {
        var t1 = new Target();
        t1.OtherGuid = t1.Id;
        var t2 = new Target();
        t2.OtherGuid = t2.Id;

        theSession.Store(t1);
        theSession.Store(t2);
        theSession.Store(new Target());
        theSession.Store(new Target());
        await theSession.SaveChangesAsync();
        (await theSession.Query<Target>().CountAsync(x => x.Id == x.OtherGuid)).ShouldBe(2);
    }

    [Fact]
    public async Task count_matching_properties_within_type_notequals()
    {
        var t1 = new Target();
        t1.OtherGuid = t1.Id;
        var t2 = new Target();
        t2.OtherGuid = t2.Id;

        theSession.Store(t1);
        theSession.Store(t2);
        theSession.Store(new Target());
        theSession.Store(new Target());
        await theSession.SaveChangesAsync();
        (await theSession.Query<Target>().CountAsync(x => x.Id != x.OtherGuid)).ShouldBe(2);
    }

    // Well, this is pretty much a redundant test (since we're testing the Linq translation) but covers #1067
    [Fact]
    public async Task count_matching_properties_within_type_async()
    {
        var t1 = new Target();
        t1.OtherGuid = t1.Id;
        var t2 = new Target();
        t2.OtherGuid = t2.Id;

        theSession.Store(t1);
        theSession.Store(t2);
        theSession.Store(new Target());
        theSession.Store(new Target());
        await theSession.SaveChangesAsync();
        var count = await theSession.Query<Target>().CountAsync(x => x.Id == x.OtherGuid);
        count.ShouldBe(2);
    }

    [Fact]
    #region sample_using_count
    public async Task count_with_a_where_clause()
    {
        // theSession is an IDocumentSession in this test
        theSession.Store(new Target { Number = 1 });
        theSession.Store(new Target { Number = 2 });
        theSession.Store(new Target { Number = 3 });
        theSession.Store(new Target { Number = 4 });
        theSession.Store(new Target { Number = 5 });
        theSession.Store(new Target { Number = 6 });
        await theSession.SaveChangesAsync();

        (await theSession.Query<Target>().CountAsync(x => x.Number > 3)).ShouldBe(3);
    }

    #endregion

    protected override async Task fixtureSetup()
    {
        await theStore.Advanced.ResetAllData();
    }

    public count_operator(DefaultStoreFixture fixture) : base(fixture)
    {
    }
}
