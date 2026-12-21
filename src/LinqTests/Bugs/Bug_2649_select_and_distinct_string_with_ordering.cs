using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_2649_select_and_distinct_string_with_ordering: IntegrationContext
{
    public Bug_2649_select_and_distinct_string_with_ordering(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];

    [Fact]
    public async Task can_query_with_this_combination()
    {
        await theStore.BulkInsertAsync(Target.GenerateRandomData(100).ToArray());

        var ex = await Should.ThrowAsync<BadLinqExpressionException>(async () =>
        {
            var query = await theSession.Query<Target>()
                .OrderBy(x=> x.String, StringComparer.InvariantCultureIgnoreCase)
                .Select(x => x.String)
                .Distinct()
                .ToListAsync();
        });


    }
}
