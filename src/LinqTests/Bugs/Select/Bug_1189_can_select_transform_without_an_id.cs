using Xunit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Services.Json;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public partial class select_regressions: IntegrationContext
{
    public select_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(Period5499),
        typeof(Target5011),
        typeof(Provider5461),
        typeof(Target),
        typeof(ComputedDoc),
        typeof(Target5031),
        typeof(DocWithInner),
        typeof(DocWithNested),
        typeof(ProjectionConstantDoc),
        typeof(Thing),
        typeof(Bug5328Doc),
        typeof(Order5223),
    ];

    // Each folded class seeded its own documents before each of its own tests, and still does (#6365)
    protected override Task fixtureSetup()
    {
        var test = TestContext.Current.Test?.TestDisplayName ?? "";
        if (test.StartsWith("LinqTests.Bugs.Bug_5942_computed_top_level_select.")) return seed_5942();
        return Task.CompletedTask;
    }


    public class TargetView
    {
        public Colors Color { get; set; }
        public int Number { get; set; }
    }


    [Fact(DisplayName = "LinqTests.Bugs.Bug_1189_can_select_transform_without_an_id.can_select")]
    public async Task can_select()
    {
        var targets = Target.GenerateRandomData(100).ToArray();
        await theStore.BulkInsertAsync(targets);

        // Was FirstOrDefault(); Marten 9.0 made data access async-only. This test was
        // invisible to the v2 runner (see the SerializerTypeTargetedFact notes), so it was
        // never updated when that change landed.
        var view = await theSession.Query<Target>()
            .Select(x => new TargetView { Color = x.Color, Number = x.Number })
            .FirstOrDefaultAsync();

        view.ShouldNotBeNull();
    }
}
