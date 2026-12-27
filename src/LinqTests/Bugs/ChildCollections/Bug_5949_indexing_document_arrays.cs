using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class IndexedArrayDoc
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public bool[] Flags { get; set; } = [];
}

// #5949: indexing an array (or a List<T>) on the document translated in a Where() comparison with a single index
// only. Since jasperfx#1523 the indexing cases (Where, OrderBy and Select over every array, list, jagged and child
// shape, an index past the end, and where its missing values sort) are LinqChildCollectionCompliance facts, checked
// against LINQ to Objects. What stays here: a bool[] on the document, which could not be resolved at all before #5949,
// queried with Contains() and Any(), which are not indexing.
public partial class child_collection_regressions: IntegrationContext
{
    private static readonly IndexedArrayDoc[] Docs = Enumerable.Range(1, 6).Select(i => new IndexedArrayDoc
    {
        Id = Guid.NewGuid(), Number = i, Flags = [i % 2 == 0, i > 3]
    }).ToArray();

    private async Task seed_5949()
    {
        theSession.Store(Docs);
        await theSession.SaveChangesAsync();
    }

    public static IEnumerable<object[]> PredicateNames() => IndexedPredicates.All().Keys.Select(x => new object[] { x });

    [Theory(DisplayName = "LinqTests.Bugs.Bug_5949_indexing_document_arrays.where_matches_linq_to_objects")]
    [MemberData(nameof(PredicateNames))]
    public async Task where_matches_linq_to_objects(string name)
    {
        var predicate = IndexedPredicates.All()[name];
        var expected = Docs.AsQueryable().Where(predicate).Select(x => x.Number).OrderBy(x => x).ToList();

        // Every predicate selects something and leaves something out
        expected.ShouldNotBeEmpty(name);
        expected.Count.ShouldBeLessThan(Docs.Length, name);

        await using var session = theStore.QuerySession();
        var actual = await session.Query<IndexedArrayDoc>().Where(predicate).Select(x => x.Number).ToListAsync();

        actual.OrderBy(x => x).ToList().ShouldBe(expected, name);
    }
}

internal static class IndexedPredicates
{
    public static Dictionary<string, Expression<Func<IndexedArrayDoc, bool>>> All() => new()
    {
        ["bool_collection_contains"] = x => x.Flags.Contains(true) && x.Number < 4,
        ["bool_collection_any"] = x => x.Flags.Any(f => f) && x.Number > 2
    };
}
