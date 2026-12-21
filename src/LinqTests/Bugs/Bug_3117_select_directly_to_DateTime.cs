using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public class Bug_3117_select_directly_to_DateTime: IntegrationContext
{
    public Bug_3117_select_directly_to_DateTime(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];

    [Fact]
    public async Task select_max_date_time()
    {
        await theStore.BulkInsertDocumentsAsync(Target.GenerateRandomData(100));

        var time = await theSession.Query<Target>().MaxAsync(x => x.Date);
    }
}
