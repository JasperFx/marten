using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

public class KeyedItem
{
    public string Name { get; set; } = "";
    public List<string> Words { get; set; } = new();
    public List<KeyedChild> Kids { get; set; } = new();
}

public class KeyedChild
{
    public string Name { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<string, bool> Flags { get; set; } = new();
    public Dictionary<string, KeyedItem> Items { get; set; } = new();
}

public class KeyedDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<string, int> Numbers { get; set; } = new();
    public Dictionary<string, int?> Maybe { get; set; } = new();
    public Dictionary<string, DateTime> Dates { get; set; } = new();
    public Dictionary<string, bool> Flags { get; set; } = new();
    public Dictionary<string, object> Objects { get; set; } = new();
    public Dictionary<string, KeyedItem> Items { get; set; } = new();
    public Dictionary<string, List<string>> Lists { get; set; } = new();
    public Dictionary<string, Dictionary<string, string>> Nested { get; set; } = new();
    public List<KeyedChild> Children { get; set; } = new();
}

/// <summary>
///     What follows <c>x.Tags["k"]</c> used to be dropped, or read from the dictionary instead of the value, so these
///     returned the wrong documents without an error.
/// </summary>
public class dictionary_values_by_key_against_linq_to_objects: IntegrationContext
{
    private readonly Random _random = new(20261228);
    private static readonly Guid _someId = Guid.NewGuid();
    private static readonly HashSet<string> _someTexts = ["a", "b"];
    private KeyedDoc[] _docs = [];

    public dictionary_values_by_key_against_linq_to_objects(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(KeyedDoc)];

    private string text() => new[] { "a", "b", "A", "B", " a ", "ab", "Abc" }[_random.Next(7)];

    private KeyedItem item() => new()
    {
        Name = text(), Words = [text(), text()], Kids = [new() { Name = text(), Tags = { ["k"] = text() } }]
    };

    private async Task storeAsync()
    {
        // Every key a filter below reads exists, so that LINQ to Objects can run the same expression
        _docs = Enumerable.Range(0, 200).Select(_ => new KeyedDoc
        {
            Id = Guid.NewGuid(),
            Name = text(),
            Tags = { ["k"] = text(), ["k2"] = text(), ["a?b"] = text(), ["empty?"] = _random.Next(2) == 0 ? "" : " " },
            Numbers = { ["k"] = _random.Next(4) },
            Maybe = { ["k"] = _random.Next(3) == 0 ? null : _random.Next(3) },
            Dates = { ["k"] = new DateTime(2026, 12, 28) },
            Flags = { ["k"] = _random.Next(2) == 0, ["a?b"] = _random.Next(2) == 0 },
            Objects =
            {
                ["text"] = text(), ["number?"] = _random.Next(4), ["double"] = _random.Next(4) / 2.0,
                ["flag"] = _random.Next(2) == 0, ["guid"] = _random.Next(2) == 0 ? _someId : Guid.NewGuid(),
                ["date"] = new DateTime(2026, 12, _random.Next(1, 4))
            },
            Items = { ["k"] = item(), ["k2"] = item() },
            Lists = { ["k"] = [..Enumerable.Repeat("a", _random.Next(4))], ["a?b"] = [text(), text()] },
            Nested = { ["k"] = new() { ["j"] = text() } },
            Children =
            [
                new()
                {
                    Name = text(), Tags = { ["k"] = text() }, Flags = { ["k"] = _random.Next(2) == 0 },
                    Items = { ["k"] = item() }
                },
                new() { Name = text(), Tags = { ["k"] = text() }, Flags = { ["k"] = _random.Next(2) == 0 } }
            ]
        }).ToArray();
        theSession.Store(_docs);
        await theSession.SaveChangesAsync();
    }

    private async Task shouldMatchLinqToObjectsAsync(params Expression<Func<KeyedDoc, bool>>[] filters)
    {
        await storeAsync();

        var wrong = new List<string>();
        foreach (var filter in filters)
        {
            var expected = _docs.Where(filter.Compile()).Select(x => x.Id).ToHashSet();
            expected.Count.ShouldBeInRange(1, _docs.Length - 1, filter.ToString());

            try
            {
                var actual = await theSession.Query<KeyedDoc>().Where(filter).Select(x => x.Id).ToListAsync();
                if (!expected.SetEquals(actual))
                {
                    wrong.Add($"{filter}: {actual.Count} documents instead of {expected.Count}");
                }
            }
            catch (Exception e)
            {
                wrong.Add($"{filter}: {e.GetType().Name} {e.Message}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    [Fact]
    public Task a_changed_string() => shouldMatchLinqToObjectsAsync(
        x => x.Tags["k"].ToUpper() == "A",
        x => x.Tags["k"].ToLower() == "a",
        x => x.Tags["k"].ToUpperInvariant() == "A",
        x => x.Tags["k"].ToLowerInvariant() == "a",
        x => x.Tags["k"].Trim() == "a",
        x => x.Tags["k"].Trim().ToUpper() == "A",
        x => "A" == x.Tags["k"].ToUpper(),
        x => x.Tags["k"].ToUpper() != "A",
        x => !(x.Tags["k"].ToUpper() == "A"),
        x => x.Tags["k"].ToUpper() == x.Name,
        x => x.Tags["k"].ToUpper() == x.Tags["k2"].ToUpper(),
        x => x.Tags["k"].ToString() == "a",
        x => x.Tags["k"].Length == 2,
        x => x.Tags["k"].Length > 1);

    [Fact]
    public Task a_changed_string_in_a_method_call() => shouldMatchLinqToObjectsAsync(
        x => x.Tags["k"].ToUpper().StartsWith("A"),
        x => x.Tags["k"].ToUpper().Contains("B"),
        x => x.Tags["k"].ToUpper().IsOneOf("A", "B"),
        x => new[] { "A" }.Contains(x.Tags["k"].ToUpper()));

    [Fact]
    public Task a_value_in_a_list_of_values() => shouldMatchLinqToObjectsAsync(
        x => x.Tags["k"].IsOneOf("a", "b"),
        x => new[] { "a", "b" }.Contains(x.Tags["k"]),
        x => x.Numbers["k"].IsOneOf(1, 2));

    [Fact]
    public Task a_changed_string_behind_a_position_and_inside_any() => shouldMatchLinqToObjectsAsync(
        x => x.Children[0].Tags["k"].ToUpper() == "A",
        x => x.Children[1].Tags["k"].Trim() == "a",
        x => x.Children[0].Tags["k"].Length == 2,
        x => x.Children[0].Tags["k"].ToUpper().StartsWith("A"),
        x => x.Children.Any(c => c.Tags["k"].ToUpper() == "A"),
        x => x.Children.Any(c => c.Tags["k"].ToUpper() == "A" && c.Name == "a"),
        x => x.Children.Any(c => c.Tags["k"].ToUpper().StartsWith("A")),
        x => x.Children.Any(c => c.Tags["k"].Length == 2),
        x => x.Children.All(c => c.Tags["k"].ToUpper() == "A"));

    [Fact]
    public Task a_bool_as_the_condition() => shouldMatchLinqToObjectsAsync(
        x => x.Flags["k"],
        x => !x.Flags["k"],
        x => x.Flags["a?b"] && x.Name == "a",
        x => x.Flags["k"] == false,
        x => x.Children[0].Flags["k"],
        x => x.Children.Any(c => c.Flags["k"]),
        x => x.Children.Any(c => !c.Flags["k"]),
        x => x.Children.Any(c => c.Flags["k"] && c.Name == "a"),
        x => x.Children.All(c => c.Flags["k"]));

    [Fact]
    public Task an_object_compared_as_the_type_it_holds() => shouldMatchLinqToObjectsAsync(
        x => (string)x.Objects["text"] == "a",
        x => (string)x.Objects["text"] != "a",
        x => !((string)x.Objects["text"] == "a"),
        x => x.Objects["text"].ToString() == "a",
        x => (int)x.Objects["number?"] == 1,
        x => (int)x.Objects["number?"] > 1,
        x => !((int)x.Objects["number?"] == 1),
        x => (double)x.Objects["double"] == 1.0,
        x => (double)x.Objects["double"] < 1.5,
        x => (bool)x.Objects["flag"] == true,
        x => (Guid)x.Objects["guid"] == _someId,
        x => (DateTime)x.Objects["date"] == new DateTime(2026, 12, 2),
        x => (DateTime)x.Objects["date"] > new DateTime(2026, 12, 2));

    [Fact]
    public Task a_question_mark_in_the_key() => shouldMatchLinqToObjectsAsync(
        x => x.Tags["a?b"] == "a",
        x => x.Tags["a?b"].ToUpper() == "A",
        x => x.Tags["a?b"].StartsWith("a"),
        x => x.Tags["a?b"].IsOneOf("a", "b"),
        x => !x.Tags["a?b"].IsOneOf("a", "b"),
        x => _someTexts.Contains(x.Tags["a?b"]),
        x => string.IsNullOrEmpty(x.Tags["empty?"]),
        x => !string.IsNullOrEmpty(x.Tags["empty?"]),
        x => string.IsNullOrWhiteSpace(x.Tags["empty?"]) && x.Name == "a",
        x => x.Lists["a?b"].IsSubsetOf(new[] { "a", "b", "A" }),
        x => !x.Lists["a?b"].IsSubsetOf(new[] { "a", "b", "A" }),
        x => x.Lists["a?b"].IsSupersetOf(new[] { "a" }));

    [Fact]
    public Task a_nullable_value() => shouldMatchLinqToObjectsAsync(
        x => x.Maybe["k"].HasValue,
        x => !x.Maybe["k"].HasValue,
        x => x.Maybe["k"].HasValue && x.Maybe["k"].Value == 1);

    [Fact]
    public Task a_member_of_any_value() => shouldMatchLinqToObjectsAsync(
        x => x.Maybe.Values.Any(v => v == 1),
        x => x.Maybe.Values.Any(v => v != 1),
        x => x.Items.Values.Any(i => i.Name == "a"),
        x => x.Items.Values.Any(i => i.Name != "a"),
        x => x.Items.Values.Any(i => i.Name.StartsWith("a")),
        x => x.Items.Values.Any(i => i.Name == "a" && i.Words.Contains("b")),
        x => x.Items.Values.Any(i => !i.Words.Contains("a")),
        x => x.Items.Values.Any(i => i.Words.Any(w => w != "a" && w != "b")),
        x => x.Items.Values.Any(i => i.Kids.Any(k => k.Name == "a")),
        x => x.Items.Values.Any(i => i.Kids.Any(k => k.Tags.Values.Any(v => v == "a"))),
        x => x.Children.Any(c => c.Items.Values.Any(i => i.Words.Contains("a"))));

    [Fact]
    public async Task orders_by_the_changed_value()
    {
        await storeAsync();

        var lengths = await theSession.Query<KeyedDoc>().OrderBy(x => x.Tags["k"].Length)
            .Select(x => new { x.Tags["k"].Length }).ToListAsync();
        lengths.Select(x => x.Length).ShouldBe(_docs.Select(x => x.Tags["k"].Length).Order());

        // The database orders text by its own collation, so only equal texts can be told to be neighbours
        var upper = (await theSession.Query<KeyedDoc>().OrderBy(x => x.Tags["k"].ToUpper()).ToListAsync())
            .Select(x => x.Tags["k"].ToUpper()).ToArray();
        upper.Where((x, i) => i == 0 || upper[i - 1] != x).ShouldBeUnique();
    }

    [Fact]
    public async Task selects_the_value_alone()
    {
        await storeAsync();
        var docs = theSession.Query<KeyedDoc>();

        (await docs.Select(x => x.Tags["a?b"]).ToListAsync()).ShouldBe(_docs.Select(x => x.Tags["a?b"]), true);
        (await docs.Select(x => x.Numbers["k"]).ToListAsync()).ShouldBe(_docs.Select(x => x.Numbers["k"]), true);
        (await docs.Select(x => x.Flags["k"]).ToListAsync()).ShouldBe(_docs.Select(x => x.Flags["k"]), true);
        (await docs.Select(x => x.Dates["k"]).ToListAsync()).ShouldBe(_docs.Select(x => x.Dates["k"]), true);
        (await docs.Select(x => x.Maybe["k"]).ToListAsync()).ShouldBe(_docs.Select(x => x.Maybe["k"]), true);
        (await docs.Select(x => x.Lists["a?b"]).ToListAsync()).Select(x => string.Join(",", x))
            .ShouldBe(_docs.Select(x => string.Join(",", x.Lists["a?b"])), true);
        (await docs.Select(x => x.Items["k"]).ToListAsync()).Select(x => x.Name)
            .ShouldBe(_docs.Select(x => x.Items["k"].Name), true);
        (await docs.SumAsync(x => x.Maybe["k"])).ShouldBe(_docs.Sum(x => x.Maybe["k"]));
        (await docs.Select(x => x.Numbers["k"]).Distinct().ToListAsync())
            .ShouldBe(_docs.Select(x => x.Numbers["k"]).Distinct(), true);
        (await docs.Select(x => x.Children[0].Tags["k"]).ToListAsync())
            .ShouldBe(_docs.Select(x => x.Children[0].Tags["k"]), true);
    }

    // What has no SQL is read on the client
    [Fact]
    public async Task selects_into_a_new_object()
    {
        await storeAsync();

        var found = await theSession.Query<KeyedDoc>().Select(x => new
        {
            x.Id, Upper = x.Tags["k"].ToUpper(), x.Tags["k"].Length, x.Maybe["k"].HasValue
        }).ToListAsync();
        found.ShouldBe(_docs.Select(x => new
        {
            x.Id, Upper = x.Tags["k"].ToUpper(), x.Tags["k"].Length, x.Maybe["k"].HasValue
        }), ignoreOrder: true);

        var onTheClient = await theSession.Query<KeyedDoc>()
            .Select(x => new { x.Id, x.Lists["k"].Count, x.Items["k"].Name }).ToListAsync();
        onTheClient.ShouldBe(_docs.Select(x => new { x.Id, x.Lists["k"].Count, x.Items["k"].Name }), ignoreOrder: true);
    }

    [Fact]
    public async Task what_cannot_be_translated_is_refused()
    {
        foreach (var filter in new Expression<Func<KeyedDoc, bool>>[]
                 {
                     x => x.Tags["k"].Substring(1) == "b",
                     x => x.Tags["k"].Replace("a", "b") == "b",
                     x => x.Numbers["k"].ToString() == "2",
                     x => x.Maybe["k"].GetValueOrDefault() == 0,
                     x => x.Dates["k"].Year == 2026,
                     x => x.Items["k"].Name == "a",
                     x => x.Items["k"].Name.StartsWith("a"),
                     x => x.Lists["k"].Count == 2,
                     x => x.Lists["k"][0] == "a",
                     x => x.Lists["k"].IsEmpty(),
                     x => x.Lists["k"].Any(w => w == "a"),
                     x => x.Nested["k"].ContainsKey("j"),
                     x => x.Nested["k"]["j"] == "a"
                 })
        {
            await Should.ThrowAsync<BadLinqExpressionException>(() =>
                theSession.Query<KeyedDoc>().Where(filter).ToListAsync(), filter.ToString());
        }
    }
}
