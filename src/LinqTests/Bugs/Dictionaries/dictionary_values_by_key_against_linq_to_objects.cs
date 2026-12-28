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
            Tags = { ["k"] = text(), ["k2"] = text() },
            Numbers = { ["k"] = _random.Next(4) },
            Maybe = { ["k"] = _random.Next(3) == 0 ? null : _random.Next(3) },
            Dates = { ["k"] = new DateTime(2026, 12, 28) },
            Items = { ["k"] = item(), ["k2"] = item() },
            Lists = { ["k"] = [..Enumerable.Repeat("a", _random.Next(4))] },
            Nested = { ["k"] = new() { ["j"] = text() } },
            Children =
            [
                new() { Name = text(), Tags = { ["k"] = text() }, Items = { ["k"] = item() } },
                new() { Name = text(), Tags = { ["k"] = text() } }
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
