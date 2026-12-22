using System.Linq;
using System.Threading.Tasks;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Marten;
namespace LinqTests.Bugs;

public partial class where_clause_regressions: IntegrationContext
{
    [Fact(DisplayName = "LinqTests.Bugs.Bug_503_query_on_null_complex_object.should_not_blow_up_when_querying_for_null_object")]
    public async Task should_not_blow_up_when_querying_for_null_object()
    {
        await theStore.Advanced.ResetAllData();
        using (var sessionOne = theStore.LightweightSession())
        {
            sessionOne.Store(new Target { String = "Something", Inner = new Target(), AnotherString = "first" });
            sessionOne.Store(new Target { String = "Something", Inner = null, AnotherString = "second" });

            await sessionOne.SaveChangesAsync();
        }

        using (var querySession = theStore.QuerySession())
        {
            var targets = (await querySession.Query<Target>()
                .Where(x => x.String == "Something" && x.Inner != null)
                .ToListAsync());

            targets.Count.ShouldBe(1);
            targets.First().AnotherString.ShouldBe("first");
        }
    }

}
