using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;

namespace LinqTests.Bugs;

public partial class enum_regressions: OneOffConfigurationsContext
{
    public record MyDoc(string Id, Colors[] Colors);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2946_querying_on_value_collection_of_enums_serialized_as_string.try_to_query_on_contains_as_string")]
    public async Task try_to_query_on_contains_as_string()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(EnumStorage.AsString));

        var doc1 = new MyDoc("one", [Colors.Blue, Colors.Green]);
        var doc2 = new MyDoc("two", [Colors.Blue, Colors.Red]);
        var doc3 = new MyDoc("three", [Colors.Orange, Colors.Yellow]);

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        var results = await theSession.Query<MyDoc>()
            .Where(x => x.Colors.Contains(Colors.Blue))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync();

        results.ShouldBe(new string[]{"one", "two"});
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2946_querying_on_value_collection_of_enums_serialized_as_string.try_to_query_on_contains_as_int")]
    public async Task try_to_query_on_contains_as_int()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(EnumStorage.AsInteger));

        var doc1 = new MyDoc("one", [Colors.Blue, Colors.Green]);
        var doc2 = new MyDoc("two", [Colors.Blue, Colors.Red]);
        var doc3 = new MyDoc("three", [Colors.Orange, Colors.Yellow]);

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        var results = await theSession.Query<MyDoc>()
            .Where(x => x.Colors.Contains(Colors.Blue))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync();

        results.ShouldBe(new string[]{"one", "two"});
    }
}
