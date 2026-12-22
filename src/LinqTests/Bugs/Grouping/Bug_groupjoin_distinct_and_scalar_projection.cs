using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

// GroupJoin + SelectMany had two distinct/projection gaps:
//   1. Distinct() was silently dropped over the join projection (JoinSelectClause was neither
//      IScalarSelectClause nor ICountClause, so neither distinct branch matched). Distinct().Count()
//      returned the full joined row count, and Distinct().ToList() returned non-distinct rows.
//   2. A bare scalar result selector ((x, t) => x.l.Id) built an empty NewObject and threw
//      "Sequence contains no elements" at materialization.
// Fix: JoinSelectClause implements IScalarSelectClause (renders DISTINCT(<projection>)); IsDistinct
// is transferred from the SelectMany usage in CompileGroupJoin; and a scalar result selector is
// rendered as to_jsonb(<scalar>) so the existing SerializationSelector + distinct machinery apply.
public partial class grouping_regressions: OneOffConfigurationsContext
{
    public enum Color { Red, Green, Blue }
    public class Parent_groupjoin
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Score { get; set; }
        public Color Tone { get; set; }
        public DateOnly Day { get; set; }
    }
    public class AmountRow { public int Amount { get; set; } }

    private readonly Guid P3_groupjoin = Guid.NewGuid(); // no children — only seen via left join

    private async Task seedAsync_groupjoin()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<Parent_groupjoin>();
            opts.Schema.For<Child>();
        });

        await using var session = theStore.LightweightSession();
        session.Store(
            new Parent_groupjoin { Id = P1, Name = "a", Score = 1.5m, Tone = Color.Red, Day = new DateOnly(2026, 1, 1) },
            new Parent_groupjoin { Id = P2, Name = "b", Score = 2.5m, Tone = Color.Blue, Day = new DateOnly(2026, 2, 2) },
            new Parent_groupjoin { Id = P3_groupjoin, Name = "c", Score = 3.5m, Tone = Color.Green, Day = new DateOnly(2026, 3, 3) });
        // P1 has two children (amount 10, 10), P2 has one (amount 20). Joined rows for inner join = 3,
        // distinct parents = 2, distinct amounts = {10, 20} = 2.
        session.Store(
            new Child { Id = Guid.NewGuid(), ParentId = P1, Amount = 10 },
            new Child { Id = Guid.NewGuid(), ParentId = P1, Amount = 10 },
            new Child { Id = Guid.NewGuid(), ParentId = P2, Amount = 20 });
        await session.SaveChangesAsync();
    }

    private static IQueryable<AmountRow> InnerJoinObject(IQuerySession q) =>
        q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => new AmountRow { Amount = c.Amount });

    private static IQueryable<Guid> InnerJoinScalar(IQuerySession q) =>
        q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Id);

    // ---- object projection ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.object_projection_count_without_distinct_is_unaffected")]
    public async Task object_projection_count_without_distinct_is_unaffected()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinObject(q).CountAsync()).ShouldBe(3);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.object_projection_distinct_tolist_dedupes")]
    public async Task object_projection_distinct_tolist_dedupes()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var rows = await InnerJoinObject(q).Distinct().ToListAsync();
        rows.Select(r => r.Amount).OrderBy(a => a).ShouldBe(new[] { 10, 20 });
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.object_projection_distinct_count")]
    public async Task object_projection_distinct_count()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinObject(q).Distinct().CountAsync()).ShouldBe(2);
    }

    // ---- scalar projection ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_tolist_without_distinct")]
    public async Task scalar_projection_tolist_without_distinct()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var rows = await InnerJoinScalar(q).ToListAsync();
        rows.Count.ShouldBe(3);
        rows.ShouldAllBe(id => id == P1 || id == P2);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_distinct_tolist_values")]
    public async Task scalar_projection_distinct_tolist_values()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var rows = await InnerJoinScalar(q).Distinct().ToListAsync();
        rows.OrderBy(x => x).ShouldBe(new[] { P1, P2 }.OrderBy(x => x));
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_distinct_count")]
    public async Task scalar_projection_distinct_count()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinScalar(q).Distinct().CountAsync()).ShouldBe(2);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_distinct_long_count")]
    public async Task scalar_projection_distinct_long_count()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinScalar(q).Distinct().LongCountAsync()).ShouldBe(2L);
    }

    // ---- left join (DefaultIfEmpty) + scalar distinct: P3 has no children but still appears ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.left_join_scalar_distinct_count_includes_childless_outer")]
    public async Task left_join_scalar_distinct_count_includes_childless_outer()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var distinctParents = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children.DefaultIfEmpty(), (x, c) => x.p.Id)
            .Distinct()
            .CountAsync();

        distinctParents.ShouldBe(3);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.left_join_nullable_inner_scalar_yields_null_for_childless_outer")]
    public async Task left_join_nullable_inner_scalar_yields_null_for_childless_outer()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        // P3 has no children, so the left join yields a null inner row; projecting an inner
        // member must materialize as null (the "data" column is null), not throw.
        var amounts = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children.DefaultIfEmpty(), (x, c) => (int?)c.Amount)
            .Distinct()
            .ToListAsync();

        // P1 children amount 10, 10; P2 amount 20; P3 -> null. Distinct = { 10, 20, null }.
        amounts.OrderBy(a => a.HasValue).ThenBy(a => a).ShouldBe(new int?[] { null, 10, 20 });
    }

    // ---- dedup correctness: DISTINCT must dedupe by the FULL projected value, not over-merge ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.object_projection_distinct_keeps_rows_differing_in_one_field")]
    public async Task object_projection_distinct_keeps_rows_differing_in_one_field()
    {
        StoreOptions(opts => { opts.Schema.For<Parent_groupjoin>(); opts.Schema.For<Child>(); });
        var p = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Parent_groupjoin { Id = p, Name = "a" });
            // same parent (Name "a") but DIFFERENT amounts -> {a,10} and {a,20} must NOT merge
            session.Store(
                new Child { Id = Guid.NewGuid(), ParentId = p, Amount = 10 },
                new Child { Id = Guid.NewGuid(), ParentId = p, Amount = 20 });
            await session.SaveChangesAsync();
        }

        await using var q = theStore.QuerySession();
        var rows = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), x => x.Id, c => c.ParentId, (x, children) => new { x, children })
            .SelectMany(z => z.children, (z, c) => new { z.x.Name, c.Amount })
            .Distinct()
            .ToListAsync();

        rows.Count.ShouldBe(2);
        rows.Select(r => r.Amount).OrderBy(a => a).ShouldBe(new[] { 10, 20 });
    }

    // ---- scalar projection across types (round-trip via to_jsonb), distinct over an inner join ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_string_distinct_values")]
    public async Task scalar_projection_string_distinct_values()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var names = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Name)
            .Distinct().ToListAsync();
        names.OrderBy(n => n).ShouldBe(new[] { "a", "b" });
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_decimal_distinct_values")]
    public async Task scalar_projection_decimal_distinct_values()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var scores = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Score)
            .Distinct().ToListAsync();
        scores.OrderBy(s => s).ShouldBe(new[] { 1.5m, 2.5m });
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_enum_distinct_values")]
    public async Task scalar_projection_enum_distinct_values()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var tones = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Tone)
            .Distinct().ToListAsync();
        tones.OrderBy(t => t).ShouldBe(new[] { Color.Red, Color.Blue }.OrderBy(t => t));
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_dateonly_distinct_values")]
    public async Task scalar_projection_dateonly_distinct_values()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        var days = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Day)
            .Distinct().ToListAsync();
        days.OrderBy(d => d).ShouldBe(new[] { new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 2) });
    }

    // ---- a non-member-access scalar body is not translatable: fail with a clear error ----

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_projection_of_computed_expression_throws_clear_error")]
    public async Task scalar_projection_of_computed_expression_throws_clear_error()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        await Should.ThrowAsync<BadLinqExpressionException>(async () =>
            await q.Query<Parent_groupjoin>()
                .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
                .SelectMany(x => x.children, (x, c) => c.Amount + 1)
                .ToListAsync());
    }

    // ---- aggregates over a bare scalar projection (Sum / Min / Max / Average) ----
    // Inner-join rows from seedAsync: P1->10, P1->10, P2->20.

    private static IQueryable<int> InnerJoinAmount(IQuerySession q) =>
        q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => c.Amount);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_sum_over_inner_join")]
    public async Task scalar_sum_over_inner_join()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinAmount(q).SumAsync(z => z)).ShouldBe(40);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_min_and_max_over_inner_join")]
    public async Task scalar_min_and_max_over_inner_join()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinAmount(q).MinAsync(z => z)).ShouldBe(10);
        (await InnerJoinAmount(q).MaxAsync(z => z)).ShouldBe(20);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_average_over_inner_join_returns_double")]
    public async Task scalar_average_over_inner_join_returns_double()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        (await InnerJoinAmount(q).AverageAsync(z => z)).ShouldBe(40d / 3d, 0.0001);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_decimal_sum_over_inner_join")]
    public async Task scalar_decimal_sum_over_inner_join()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        // p.Score over the joined rows: 1.5 (P1) + 1.5 (P1) + 2.5 (P2) = 5.5
        var sum = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => x.p.Score)
            .SumAsync(z => z);
        sum.ShouldBe(5.5m);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.scalar_sum_over_left_join_ignores_null_inner")]
    public async Task scalar_sum_over_left_join_ignores_null_inner()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        // left join adds P3 (null inner); SUM ignores the null data row => still 40
        var sum = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children.DefaultIfEmpty(), (x, c) => c.Amount)
            .SumAsync(z => z);
        sum.ShouldBe(40);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_groupjoin_distinct_and_scalar_projection.nullable_scalar_sum_over_inner_join")]
    public async Task nullable_scalar_sum_over_inner_join()
    {
        await seedAsync_groupjoin();
        await using var q = theStore.QuerySession();
        // (int?)c.Amount over inner-join rows 10, 10, 20 -> 40
        var sum = await q.Query<Parent_groupjoin>()
            .GroupJoin(q.Query<Child>(), p => p.Id, c => c.ParentId, (p, children) => new { p, children })
            .SelectMany(x => x.children, (x, c) => (int?)c.Amount)
            .SumAsync(z => z);
        sum.ShouldBe(40);
    }
}
