using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

// Two gaps left after #4677 / the post-SelectMany follow-up, both hit by the same real query: a
// werkvoorraad screen that filters its rows on a value that lives on the *joined* document, and then
// serves that same filtered set twice -- once as an ordered table, once as counts grouped by category.
//
//   1. .SelectMany(..., (x, _) => x.Outer) -- projecting the OUTER document out of the join -- cannot
//      be ordered. AnonProjectionExpander only expands an anonymous projection or the inner identity
//      ((x, c) => c), so CompileGroupJoin throws BadLinqExpressionException for this shape even though
//      the ordering is a plain member of the outer CTE.
//
//   2. .GroupBy(...).Select(g => new {...}) after the join is not compiled at all: BuildTopStatement
//      dispatches GroupBy before the join is reached, so the join never renders a GROUP BY and the
//      query falls through to "Marten does not know how to use result type ...".
public partial class grouping_regressions: OneOffConfigurationsContext
{
    public class Parent_groupjoin_groupjoin
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Category { get; set; } = "";
        public decimal Score { get; set; }
    }


    private readonly Guid P3_groupjoin_groupjoin = Guid.NewGuid(); // no children

    private async Task seedAsync_groupjoin_groupjoin()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<Parent_groupjoin_groupjoin>();
            opts.Schema.For<Child>();
        });

        await using var session = theStore.LightweightSession();
        session.Store(
            new Parent_groupjoin_groupjoin { Id = P1, Name = "a", Category = "x", Score = 1.5m },
            new Parent_groupjoin_groupjoin { Id = P2, Name = "b", Category = "x", Score = 2.5m },
            new Parent_groupjoin_groupjoin { Id = P3_groupjoin_groupjoin, Name = "c", Category = "y", Score = 3.5m });
        session.Store(
            new Child { Id = Guid.NewGuid(), ParentId = P1, Amount = 10 },
            new Child { Id = Guid.NewGuid(), ParentId = P1, Amount = 10 },
            new Child { Id = Guid.NewGuid(), ParentId = P2, Amount = 20 });
        await session.SaveChangesAsync();
    }

    // ---- 1. Ordering an outer projection --------------------------------------------

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_outer_projection_and_grouping.outer_projection_returns_the_joined_outer_rows")]
    public async Task outer_projection_returns_the_joined_outer_rows()
    {
        await seedAsync_groupjoin_groupjoin();
        await using var q = theStore.QuerySession();

        var parents = await q.Query<Parent_groupjoin_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, _) => x.p)
            .ToListAsync();

        // One row per matched child: P1 twice, P2 once, P3 not at all.
        parents.Select(x => x.Name).OrderBy(x => x).ShouldBe(["a", "a", "b"]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_outer_projection_and_grouping.outer_projection_can_be_ordered_after_the_selectmany")]
    public async Task outer_projection_can_be_ordered_after_the_selectmany()
    {
        await seedAsync_groupjoin_groupjoin();
        await using var q = theStore.QuerySession();

        var parents = await q.Query<Parent_groupjoin_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, _) => x.p)
            .OrderByDescending(p => p.Score)
            .ToListAsync();

        parents.Select(x => x.Name).ShouldBe(["b", "a", "a"]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_outer_projection_and_grouping.outer_projection_can_be_filtered_after_the_selectmany")]
    public async Task outer_projection_can_be_filtered_after_the_selectmany()
    {
        await seedAsync_groupjoin_groupjoin();
        await using var q = theStore.QuerySession();

        var parents = await q.Query<Parent_groupjoin_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, _) => x.p)
            .Where(p => p.Score > 2m)
            .ToListAsync();

        parents.ShouldHaveSingleItem().Name.ShouldBe("b");
    }

    // ---- 2. Grouping over the join ---------------------------------------------------
    //
    // Skipped, not deleted: these two pin the shape a GROUP BY over a join has to answer, and they
    // are what the follow-up work turns green. SelectorStatement already renders GROUP BY generically
    // after SelectClause.Apply, so the join statement is the right place for it; what is missing is
    // that CompileGroupJoin never sweeps GroupByData off the Inner chain, and GroupBySelectParser
    // resolves every member as d.<locator> through its IQueryableMemberCollection where a join needs
    // <cte alias>.<locator>. See the PR description for the sketch.

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_outer_projection_and_grouping.group_by_over_the_join_counts_and_sums_the_joined_rows")]
    public async Task group_by_over_the_join_counts_and_sums_the_joined_rows()
    {
        await seedAsync_groupjoin_groupjoin();
        await using var q = theStore.QuerySession();

        var grouped = await q.Query<Parent_groupjoin_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => new { x.p.Name, x.p.Category, c.Amount })
            .GroupBy(z => z.Name)
            .Select(g => new { Name = g.Key, Rows = g.Count(), Total = g.Sum(z => z.Amount) })
            .ToListAsync();

        grouped.Count.ShouldBe(2);
        var a = grouped.Single(x => x.Name == "a");
        a.Rows.ShouldBe(2);
        a.Total.ShouldBe(20);
        var b = grouped.Single(x => x.Name == "b");
        b.Rows.ShouldBe(1);
        b.Total.ShouldBe(20);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_outer_projection_and_grouping.group_by_over_the_join_respects_a_filter_on_the_inner_side")]
    public async Task group_by_over_the_join_respects_a_filter_on_the_inner_side()
    {
        await seedAsync_groupjoin_groupjoin();
        await using var q = theStore.QuerySession();

        var grouped = await q.Query<Parent_groupjoin_groupjoin>()
            .GroupJoin(q.Query<Child>().Where(c => c.Amount > 15), p => p.Id, c => c.ParentId,
                (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => new { x.p.Category, c.Amount })
            .GroupBy(z => z.Category)
            .Select(g => new { Category = g.Key, Rows = g.Count() })
            .ToListAsync();

        grouped.ShouldHaveSingleItem();
        grouped[0].Category.ShouldBe("x");
        grouped[0].Rows.ShouldBe(1);
    }
}
