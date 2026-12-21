using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public class Bug_3116_more_expression_to_constant_issues: IntegrationContext
{
    public Bug_3116_more_expression_to_constant_issues(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];

    [Fact]
    public async Task query_works()
    {
        int from = 0;
        const int batchSize = 100;

        await theStore.BulkInsertDocumentsAsync(Target.GenerateRandomData(100));

        await theSession.Query<Target>()
            .Where(
                e => e.String == "something"
                     && e.Number >= from
                     && e.Number < from + batchSize)
            .OrderBy(r => r.Number)
            .ToListAsync();
    }
}
