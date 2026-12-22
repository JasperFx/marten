using System;
using System.Linq;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using System.Threading.Tasks;
using Marten;

namespace DocumentDbTests.Bugs;

public partial class querying_shared_store_regressions: IntegrationContext
{

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1454_comparison_between_data_offset_in_child_collection.can_query_against_DateTime")]
    public async Task can_query_against_DateTime()
    {
        (await theSession.Query<Target>().SelectMany(x => x.Children)
            .Where(x => x.Date == DateTime.Today.AddDays(-3))
            .ToListAsync()).ShouldNotBeNull();
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1454_comparison_between_data_offset_in_child_collection.can_query_against_DateTimeOffset")]
    public async Task can_query_against_DateTimeOffset()
    {
        (await theSession.Query<Target>().SelectMany(x => x.Children)
            .Where(x => x.DateOffset == DateTimeOffset.UtcNow)
            .ToListAsync()).ShouldNotBeNull();
    }
}
