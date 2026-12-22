using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Shouldly;
namespace LinqTests.Operators;

public class first_operator: IntegrationContext
{
    [Fact]
    public async Task first_correct_hit_with_more_than_one_match()
    {
        theSession.Store(new Target { Number = 1 });
        theSession.Store(new Target { Number = 2, Flag = true });
        theSession.Store(new Target { Number = 2 });
        theSession.Store(new Target { Number = 4 });
        await theSession.SaveChangesAsync();

        (await theSession.Query<Target>().Where(x => x.Number == 2).FirstAsync()).Flag
            .ShouldBeTrue();
    }

    [Fact]
    public async Task first_or_default_correct_hit_with_more_than_one_match()
    {
        theSession.Store(new Target { Number = 1 });
        theSession.Store(new Target { Number = 2, Flag = true });
        theSession.Store(new Target { Number = 2 });
        theSession.Store(new Target { Number = 4 });
        await theSession.SaveChangesAsync();

        (await theSession.Query<Target>().Where(x => x.Number == 2).FirstAsync()).Flag
            .ShouldBeTrue();
    }

    [Fact]
    public async Task first_correct_hit_with_more_than_one_match_async()
    {
        theSession.Store(new Target { Number = 1 });
        theSession.Store(new Target { Number = 2, Flag = true });
        theSession.Store(new Target { Number = 2 });
        theSession.Store(new Target { Number = 4 });
        await theSession.SaveChangesAsync();

        var target = await theSession.Query<Target>().Where(x => x.Number == 2).FirstAsync();
        target.Flag.ShouldBeTrue();
    }

    [Fact]
    public async Task first_or_default_correct_hit_with_more_than_one_match_async()
    {
        theSession.Store(new Target { Number = 1 });
        theSession.Store(new Target { Number = 2, Flag = true });
        theSession.Store(new Target { Number = 2 });
        theSession.Store(new Target { Number = 4 });
        await theSession.SaveChangesAsync();

        var target = await theSession.Query<Target>().Where(x => x.Number == 2).FirstOrDefaultAsync();
        target.Flag.ShouldBeTrue();
    }

    protected override async Task fixtureSetup()
    {
        await theStore.Advanced.ResetAllData();
    }

    public first_operator(DefaultStoreFixture fixture) : base(fixture)
    {
    }
}
