using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public class Bug_3003_negation_and_list_of_guids: IntegrationContext
{
    public Bug_3003_negation_and_list_of_guids(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(SimpleRecord)];

    public record SimpleRecord(Guid Id);

    [Fact]
    public async Task broken_linq_condition_2()
    {
        var filterA = new List<Guid>() { Guid.NewGuid()};

        await theSession.Query<SimpleRecord>().Where(x =>
                !filterA.Any() || filterA.Contains(x.Id))
            .ToListAsync();
    }
}
