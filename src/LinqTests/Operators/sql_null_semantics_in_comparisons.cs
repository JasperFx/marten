using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Operators;

public class NullSemanticsDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; }
    public int? Rank { get; set; }
}

// GH-6391: Marten keeps SQL null semantics for comparisons in Where(). A null member compared with a value is
// unknown in SQL, so it matches neither == nor != (or any negated comparison) against that value.
public class sql_null_semantics_in_comparisons: OneOffConfigurationsContext
{
    private async Task storeDocumentsAsync()
    {
        theSession.Store(new NullSemanticsDoc { Name = "a", Rank = 1 });
        theSession.Store(new NullSemanticsDoc { Name = "b", Rank = 2 });
        theSession.Store(new NullSemanticsDoc { Name = null, Rank = null });
        await theSession.SaveChangesAsync();
    }

    #region sample_linq_comparisons_follow_sql_null_semantics
    [Fact]
    public async Task not_equals_does_not_match_a_null_member()
    {
        await storeDocumentsAsync();

        // The document whose Name is null is not returned: in SQL, null != 'a' is unknown, not true
        var names = await theSession.Query<NullSemanticsDoc>()
            .Where(x => x.Name != "a")
            .Select(x => x.Name)
            .ToListAsync();

        names.ShouldBe(["b"]);

        // Ask for the null members explicitly to include them
        var withNulls = await theSession.Query<NullSemanticsDoc>()
            .Where(x => x.Name == null || x.Name != "a")
            .Select(x => x.Name)
            .ToListAsync();

        withNulls.OrderBy(x => x).ShouldBe([null, "b"]);
    }
    #endregion

    [Fact]
    public async Task negated_comparison_on_a_nullable_number_does_not_match_a_null_member()
    {
        await storeDocumentsAsync();

        var ranks = await theSession.Query<NullSemanticsDoc>()
            .Where(x => !(x.Rank > 1))
            .Select(x => x.Rank)
            .ToListAsync();

        ranks.ShouldBe([1]);

        var withNulls = await theSession.Query<NullSemanticsDoc>()
            .Where(x => x.Rank == null || !(x.Rank > 1))
            .Select(x => x.Rank)
            .ToListAsync();

        withNulls.OrderBy(x => x).ShouldBe([null, 1]);
    }
}
