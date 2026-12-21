using System.Linq;
using System.Threading.Tasks;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using Marten;

namespace DocumentDbTests.Bugs;

public partial class bulk_insert_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_621_bulk_insert_with_optimistic_concurrency.can_do_a_bulk_insert")]
    public async Task can_do_a_bulk_insert()
    {
        var targets = Target.GenerateRandomData(1000).ToArray();

        StoreOptions(_ =>
        {
            _.Schema.For<Target>().UseOptimisticConcurrency(true);
        });

        // Shared "bugs" schema; see #5070.
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        await theStore.BulkInsertAsync(targets);

        using (var query = theStore.QuerySession())
        {
            (await query.Query<Target>().CountAsync()).ShouldBe(1000);
        }
    }

}
