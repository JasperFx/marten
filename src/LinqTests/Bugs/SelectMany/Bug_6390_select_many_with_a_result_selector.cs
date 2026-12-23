using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Linq;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

// marten#6390: SelectMany(collection, (x, c) => ...) pairs each parent with each element of its collection. Marten
// used to read the result selector as the collection and fail. Every shape is compared with LINQ to Objects over the
// documents Bug_5933 seeds, and counted, tested with Any() and, where the order is defined, asked for First().
public partial class select_many_regressions
{
    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.child_documents_to_an_anonymous_type")]
    public Task child_documents_to_an_anonymous_type() =>
        matches(q => q.OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Index, c.Name }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.child_documents_unordered")]
    public Task child_documents_unordered() =>
        matches(q => q.SelectMany(x => x.Children, (x, c) => new { x.Number, c.Name }), false);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.child_documents_to_a_dto")]
    public Task child_documents_to_a_dto() =>
        matches(q => q.OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new FlatDto(x.Number * 10 + c.Index, c.Name)), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.child_documents_to_a_scalar")]
    public Task child_documents_to_a_scalar() =>
        matches(q => q.OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => x.Number * 100 + c.Index), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.the_element_itself")]
    public Task the_element_itself() =>
        matches(q => q.OrderBy(x => x.Number).SelectMany(x => x.Children, (x, c) => c), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.a_member_of_the_parent_only")]
    public Task a_member_of_the_parent_only() =>
        matches(q => q.OrderBy(x => x.Number).SelectMany(x => x.Children, (x, c) => x.Number), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.int_values")]
    public Task int_values() =>
        matches(q => q.OrderBy(x => x.Number).SelectMany(x => x.Values, (x, v) => new { x.Number, V = v }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.int_values_to_a_scalar")]
    public Task int_values_to_a_scalar() =>
        matches(q => q.OrderBy(x => x.Number).SelectMany(x => x.Values, (x, v) => v - x.Number), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.string_values")]
    public Task string_values() =>
        matches(q => q.OrderBy(x => x.Number)
            .SelectMany(x => x.Names, (x, n) => new { x.Number, Upper = n.ToUpper(), n.Length }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.guid_values")]
    public Task guid_values() =>
        matches(q => q.OrderBy(x => x.Number).SelectMany(x => x.Keys, (x, k) => new { x.Id, Key = k }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.where_on_the_parents")]
    public Task where_on_the_parents() =>
        matches(q => q.Where(x => x.Number > 3).OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Name }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.paged_parents")]
    public Task paged_parents() =>
        matches(q => q.OrderBy(x => x.Number).Skip(2).Take(4)
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Index }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.skip_and_take_after")]
    public Task skip_and_take_after() =>
        matches(q => q.OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Index, c.Name }).Skip(1).Take(3), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.scalar_then_where_order_and_take")]
    public Task scalar_then_where_order_and_take() =>
        matches(q => q.SelectMany(x => x.Children, (x, c) => x.Number * 100 + c.Index)
            .Where(v => v > 300).OrderByDescending(v => v).Take(4), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.query_syntax")]
    public Task query_syntax() =>
        matches(q => from x in q.OrderBy(p => p.Number)
            from c in x.Children
            select new { x.Number, c.Name }, true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.nothing_to_flatten")]
    public Task nothing_to_flatten() =>
        matches(q => q.Where(x => x.Number == 4).OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Name }), true);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6390_select_many_with_a_result_selector.a_where_on_the_projected_object_is_refused")]
    public async Task a_where_on_the_projected_object_is_refused()
    {
        await using var session = theStore.QuerySession();

        await Should.ThrowAsync<BadLinqExpressionException>(() => session.Query<FlatParent>()
            .SelectMany(x => x.Children, (x, c) => new { x.Number, c.Name })
            .Where(r => r.Number > 3)
            .ToListAsync());
    }

    #region sample_select_many_with_a_result_selector

    public async Task select_many_with_a_result_selector(IQuerySession session)
    {
        // Each child beside a member of the document that holds it
        var children = await session.Query<FlatParent>()
            .OrderBy(x => x.Number)
            .SelectMany(x => x.Children, (x, c) => new { Parent = x.Number, c.Name })
            .ToListAsync();

        // The same in query syntax
        var names = await (
            from x in session.Query<FlatParent>()
            from n in x.Names
            select new { x.Id, Name = n }).ToListAsync();
    }

    #endregion
}
