using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug_3350_Select_with_deep_accessor: IntegrationContext
{
    public Bug_3350_Select_with_deep_accessor(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // This class used to own a schema of its own; on the shared store it starts from empty tables
    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(Target)];

    [Fact]
    public async Task get_the_deeply_nested_value_in_select()
    {
        await theStore.BulkInsertAsync(Target.GenerateRandomData(1000).ToArray());

        var views = await theSession.Query<Target>()
            .Where(x => x.Inner != null && x.Inner.String != null)
            .Select(x => new SelectedView { Number = x.Number, Text = x.Inner.String }).ToListAsync();

        views.ShouldNotBeEmpty();

        foreach (var view in views)
        {
            view.Text.ShouldNotBeNullOrEmpty();
        }

    }
}

public class SelectedView
{
    public string Text { get; set; }
    public int Number { get; set; }
}
