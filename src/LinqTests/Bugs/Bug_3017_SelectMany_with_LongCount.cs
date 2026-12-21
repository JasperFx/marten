using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_3017_SelectMany_with_LongCount: IntegrationContext
{
    public Bug_3017_SelectMany_with_LongCount(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];

    [Fact]
    public async Task can_use_select_many_with_long_count()
    {
        var targets = Target.GenerateRandomData(1000).ToArray();

        await theStore.BulkInsertDocumentsAsync(targets);

        var expected = targets.SelectMany(x => x.Children).LongCount();

        var actual = await theSession.Query<Target>().SelectMany(x => x.Children)
            .LongCountAsync();

        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task can_use_select_many_with_integer_count()
    {
        var targets = Target.GenerateRandomData(1000).ToArray();

        await theStore.BulkInsertDocumentsAsync(targets);

        var expected = targets.SelectMany(x => x.Children).Count();

        var actual = await theSession.Query<Target>().SelectMany(x => x.Children)
            .CountAsync();

        actual.ShouldBe(expected);
    }
}
