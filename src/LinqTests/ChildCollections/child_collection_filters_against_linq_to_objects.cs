using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Schema;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.ChildCollections;

public class PositionedChild
{
    public string Name { get; set; } = "";
    public List<string> Words { get; set; } = new();
    public List<int> Numbers { get; set; } = new();
    public DateTimeOffset Date { get; set; }
    public List<PositionedChild> Kids { get; set; } = new();
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<string, string> KeyedWords { get; set; } = new();
    public Dictionary<string, int> KeyedNumbers { get; set; } = new();
    public Dictionary<string, List<string>> KeyedLists { get; set; } = new();
    public PositionedBox Box { get; set; } = new();
}

public class PositionedBox
{
    public List<string>? Words { get; set; } = new();
}

public class PositionedDoc
{
    public Guid Id { get; set; }
    [DuplicateField] public List<string> DuplicatedWords { get; set; } = new();
    public List<string> Words { get; set; } = new();
    public List<PositionedChild> Children { get; set; } = new();
}

public class PositionedDocsByWord: ICompiledListQuery<PositionedDoc>
{
    public string Word { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children[1].Words.Contains(Word));
}

public class PositionedDocsWithoutWord: ICompiledListQuery<PositionedDoc>
{
    public string Word { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children.Any(c => !c.Words.Contains(Word)));
}

public class PositionedDocsWithOtherWord: ICompiledListQuery<PositionedDoc>
{
    public string Word { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Words.Any(w => w != Word));
}

public class PositionedDocsByDuplicatedWord: ICompiledListQuery<PositionedDoc>
{
    public string Word { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.DuplicatedWords.Any(w => w == Word));
}

public class PositionedDocsByOtherTagAndValue: ICompiledListQuery<PositionedDoc>
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children[0].Tags.Keys.Any(k => k != Key) && x.Children[0].Tags.Values.Any(v => v == Value));
}

public class PositionedDocsByDate: ICompiledListQuery<PositionedDoc>
{
    public DateTimeOffset Date { get; set; }

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children.All(c => c.Date >= Date));
}

public class PositionedDocsByUpperCaseName: ICompiledListQuery<PositionedDoc>
{
    public string Text { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children.Any(c => c.Name.ToUpper().Contains(Text)));
}

public class PositionedDocsByUpperCaseWords: ICompiledListQuery<PositionedDoc>
{
    public string Text { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children[0].Words.All(w => w.ToUpper() != Text));
}

public class PositionedDocsByKid: ICompiledListQuery<PositionedDoc>
{
    public string Kid { get; set; } = "";

    public Expression<Func<IMartenQueryable<PositionedDoc>, IEnumerable<PositionedDoc>>> QueryIs() =>
        q => q.Where(x => x.Children.Any(c => c.Kids[0].Name == Kid));
}

/// <summary>
///     Runs each filter in the database and in memory over the same documents: these shapes used to return the
///     wrong documents without an error.
/// </summary>
public class child_collection_filters_against_linq_to_objects: IntegrationContext
{
    private static readonly DateTimeOffset _day = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);

    // Everything that ends a name or a literal early: a quote, a double quote, a backslash, a space and a line break
    private static readonly string _key = "it's a \"b\\c\"\n[*]";

    private readonly Random _random = new(20261228);
    private PositionedDoc[] _docs = [];

    public child_collection_filters_against_linq_to_objects(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(PositionedDoc)];

    // Every position a filter below reads exists, so that LINQ to Objects can run the same expression
    private PositionedChild child(int depth) => new()
    {
        Name = letter(),
        Words = [letter(), letter()],
        Numbers = [_random.Next(5), _random.Next(5)],
        Date = _day.AddDays(_random.Next(-1, 2)),
        Tags = { [letter()] = letter(), [letter()] = letter() },
        KeyedWords = { [_key] = letter() },
        KeyedNumbers = { [_key] = _random.Next(5) },
        KeyedLists = { [_key] = [letter(), letter()] },
        Box = { Words = [..Enumerable.Repeat("a", _random.Next(2))] },
        Kids = depth == 0 ? [] : [child(depth - 1), child(depth - 1)]
    };

    private string letter() => ((char)('a' + _random.Next(5))).ToString();

    private async Task storeAsync()
    {
        _docs = Enumerable.Range(0, 200)
            .Select(_ => new PositionedDoc
            {
                Id = Guid.NewGuid(),
                Children = [child(2), child(2)],
                DuplicatedWords = [letter(), new string('b', _random.Next(4))],
                Words = [letter(), letter()]
            }).ToArray();
        theSession.Store(_docs);
        await theSession.SaveChangesAsync();
    }

    private async Task shouldMatchLinqToObjectsAsync(params Expression<Func<PositionedDoc, bool>>[] filters)
    {
        await storeAsync();

        var wrong = new List<string>();
        foreach (var filter in filters)
        {
            var expected = _docs.Where(filter.Compile()).Select(x => x.Id).ToHashSet();
            expected.Count.ShouldBeInRange(1, _docs.Length - 1, filter.ToString());

            try
            {
                var actual = await theSession.Query<PositionedDoc>().Where(filter).Select(x => x.Id).ToListAsync();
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

    // Containment matches an element wherever it is in its array, so it cannot say the position
    [Fact]
    public Task a_collection_behind_a_position() => shouldMatchLinqToObjectsAsync(
        x => x.Children[1].Words.Contains("a"),
        x => !x.Children[1].Words.Contains("a"),
        x => x.Children[1].Words.Any(w => w == "a"),
        x => x.Children.ElementAt(1).Words.Contains("a"),
        x => x.Children[1].Numbers.Contains(3),
        x => x.Children[1].Kids[0].Words.Contains("a"),
        x => x.Children[1].Kids.Any(k => k.Words.Contains("a")),
        x => x.Children[1].Kids.Any(k => k.Name == "a" && k.Words.Contains("b")),
        x => x.Children[1].Tags.Contains(new KeyValuePair<string, string>("a", "b")),
        x => x.Children[0].Words.Contains("a") && x.Children[1].Words.Contains("b"));

    [Fact]
    public Task a_position_inside_any() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => c.Kids[0].Name == "a"),
        x => !x.Children.Any(c => c.Kids[0].Name == "a"),
        x => x.Children.Any(c => c.Words[0] == "a"),
        x => x.Children.Any(c => c.Numbers[1] == 3),
        x => x.Children.Any(c => c.Name == "a" && c.Kids[0].Name == "b"),
        x => x.Children.Any(c => c.Name == "a" || c.Words[1] == "b"),
        x => x.Children.Any(c => c.Kids[0].Words.Contains("a")),
        x => x.Children.Any(c => c.Name == "a" && c.Kids[0].Words.Contains("b")),
        x => x.Children.Any(c => c.Name == "a" || c.Kids[0].Words.Contains("b")),
        x => x.Children.Any(c => c.Kids[0].Kids.Any(k => k.Name == "a")),
        x => x.Children.Any(c => c.Kids.Any(k => k.Kids[1].Name == "a")),
        x => x.Children.Any(c => c.Kids.Any(k => k.Kids[1].Words.Contains("a"))),
        x => x.Children[1].Kids.Any(k => k.Kids[0].Words.Contains("a")),
        x => x.Children.Count(c => c.Kids[0].Name == "a") == 1,
        x => x.Children.All(c => c.Kids[0].Name != "a"));

    [Fact]
    public Task a_negated_contains_inside_any() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => !c.Words.Contains("a")),
        x => !x.Children.Any(c => !c.Words.Contains("a")),
        x => x.Children.Any(c => c.Name == "a" && !c.Words.Contains("b")),
        x => x.Children.Any(c => c.Name == "a" || !c.Words.Contains("b")),
        x => x.Children.Any(c => !c.Kids[0].Words.Contains("a")),
        x => x.Children.Any(c => c.Kids.Any(k => k.Name == "a" && !k.Words.Contains("b"))),
        x => x.Children.Any(c => !c.Words.Any(w => w == "a")),
        x => x.Children.Any(c => !c.Kids.Any(k => k.Name == "a")));

    // Negated containment says that no element equals the value, not that one differs from it
    [Fact]
    public Task an_element_that_differs() => shouldMatchLinqToObjectsAsync(
        x => x.Words.Any(w => w != "a"),
        x => !x.Words.Any(w => w != "a"),
        x => x.Words.Any(w => w != "a") && x.Words.Any(w => w == "a"),
        x => x.Words.Any(w => w != "a" || w == "b"),
        x => x.Words.Any(w => !(w == "a")),
        x => x.Words.Any(w => w.Equals("a")),
        x => x.Words.Any(w => !w.Equals("a")),
        x => x.Children[0].Words.Any(w => w != "a"),
        x => x.Children[0].Numbers.Any(n => n != 3),
        x => x.Children.Any(c => !c.Words.Any(w => w != "a")),
        x => x.Children.Any(c => c.Name == "a" && c.Words.Any(w => w != "b")),
        x => !x.Children.All(c => c.Words.Any(w => w != "a")),
        x => x.DuplicatedWords.Any(w => w == "a"),
        x => x.DuplicatedWords.Any(w => w != "b"),
        x => !x.DuplicatedWords.Any(w => w != "b"),
        x => x.DuplicatedWords.Any(w => w.Equals("a")));

    // The JSON has no list called Keys or Values
    [Fact]
    public Task a_key_or_a_value_of_a_dictionary() => shouldMatchLinqToObjectsAsync(
        x => x.Children[0].Tags.Keys.Any(k => k == "a"),
        x => x.Children[0].Tags.Keys.Any(k => k != "a"),
        x => !x.Children[0].Tags.Keys.Any(k => k == "a"),
        x => !x.Children[0].Tags.Keys.Any(k => k != "a"),
        x => x.Children[0].Tags.Keys.Any(k => k.Equals("a")),
        x => x.Children[0].Tags.Keys.Any(k => k == "a" || k.StartsWith("b")),
        x => x.Children.Any(c => c.Tags.Keys.Any(k => k == "a")),
        x => x.Children.Any(c => !c.Tags.Keys.Any(k => k != "a")),
        x => x.Children.Any(c => c.Name == "a" && c.Tags.Keys.Any(k => k.StartsWith("b"))),
        x => x.Children[0].Tags.Values.Any(v => v == "a"),
        x => x.Children[0].Tags.Values.Any(v => v != "a"),
        x => !x.Children[0].Tags.Values.Any(v => v == "a"),
        x => !x.Children[0].Tags.Values.Any(v => v != "a"),
        x => x.Children[0].Tags.Values.Any(v => !v.Equals("a")),
        x => x.Children.Any(c => c.Tags.Values.Any(v => v == "a")),
        x => x.Children.Any(c => !c.Tags.Values.Any(v => v != "a")),
        x => x.Children.Any(c => c.Name == "a" && c.Tags.Values.Any(v => v.StartsWith("b"))));

    // The jsonpath ended in an empty name instead of the key, which PostgreSQL refused as a syntax error
    [Fact]
    public Task a_dictionary_value_by_key_inside_any_and_all() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => c.KeyedWords[_key] == "a"),
        x => x.Children.Any(c => c.KeyedWords[_key] != "a"),
        x => !x.Children.Any(c => c.KeyedWords[_key] != "a"),
        x => x.Children.All(c => c.KeyedWords[_key] != "a"),
        x => x.Children.Any(c => c.KeyedWords[_key].StartsWith("a")),
        x => x.Children.Any(c => c.KeyedWords[_key].EndsWith("a")),
        x => x.Children.All(c => !c.KeyedWords[_key].Contains("a")),
        x => x.Children.Any(c => c.KeyedWords[_key] == "a" || c.Name == "b"),
        x => x.Children.Any(c => c.KeyedWords[_key] != "a" && c.Name == "b"),
        x => x.Children.Any(c => c.Kids[0].KeyedWords[_key] != "a" && c.Name == "b"),
        x => x.Children.Any(c => c.Kids.Any(k => k.KeyedWords[_key] != "a" && k.Name == "b")),
        x => x.Children.Count(c => c.KeyedWords[_key] == "a") == 1,
        x => x.Children.Any(c => c.KeyedNumbers[_key] > 3),
        x => x.Children.All(c => c.KeyedNumbers[_key] != 3),
        x => x.Children[0].KeyedLists[_key].IsSubsetOf(new[] { "a", "b", "c" }),
        x => x.Children[0].KeyedLists[_key].IsSupersetOf(new[] { "a" }));

    // The path to the inner collection used to lose everything between the two collections
    [Fact]
    public Task an_empty_collection_inside_any_and_all() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => c.Box.Words!.Any()),
        x => x.Children.Any(c => !c.Box.Words!.Any()),
        x => x.Children.Any(c => c.Box.Words!.IsEmpty()),
        x => !x.Children.Any(c => c.Box.Words!.Any()),
        x => x.Children.Any(c => c.Kids[0].Box.Words!.Any()),
        x => x.Children.Any(c => !c.Kids[0].Box.Words!.Any()),
        x => x.Children.Any(c => c.Kids.Any(k => k.Box.Words!.Any() && k.Name == "a")),
        x => !x.Children.Any(c => c.Kids.Any(k => !k.Box.Words!.Any())),
        x => x.Children.Any(c => !c.Kids.Any(k => k.Box.Words!.Any())),
        x => x.Children[1].Kids.Any(k => k.Kids[0].Box.Words!.Any()),
        x => x.Children.Any(c => c.Name == "a" && c.Box.Words!.Any()),
        x => x.Children.Any(c => c.Name == "a" || !c.Box.Words!.Any()),
        x => x.Children.All(c => c.Box.Words!.Any()),
        x => x.Children.All(c => !c.Box.Words!.Any()),
        x => x.Children.Count(c => c.Box.Words!.Any()) == 1);

    [Fact]
    public async Task a_null_or_missing_list_is_empty_and_a_list_with_a_null_is_not()
    {
        PositionedDoc doc(List<string>? words) => new()
        {
            Id = Guid.NewGuid(), DuplicatedWords = [], Children = [new() { Box = { Words = words } }]
        };
        var (none, missing, empty, withNull) = (doc(null), doc([]), doc([]), doc(["a", null!]));
        withNull.DuplicatedWords = ["a", null!];
        theSession.Store(none, missing, empty, withNull);
        await theSession.SaveChangesAsync();

        // As if it was stored before the class had the list
        var table = theSession.DocumentStore.Options.Schema.For<PositionedDoc>();
        theSession.QueueSqlCommand($"update {table} set data = data #- '{{Children,0,Box,Words}}' where id = ?", missing.Id);
        await theSession.SaveChangesAsync();

        async Task shouldFindAsync(Expression<Func<PositionedDoc, bool>> filter, params PositionedDoc[] expected)
        {
            var found = await theSession.Query<PositionedDoc>().Where(filter).Select(x => x.Id).ToListAsync();
            found.ShouldBe(expected.Select(x => x.Id), ignoreOrder: true, filter.ToString());
        }

        await shouldFindAsync(x => x.Children.Any(c => c.Box.Words!.Any()), withNull);
        await shouldFindAsync(x => x.Children.Any(c => c.Box.Words!.IsEmpty()), none, missing, empty);
        await shouldFindAsync(x => x.Children.All(c => !c.Box.Words!.Any()), none, missing, empty);
        await shouldFindAsync(x => x.Children.All(c => c.Box.Words!.Any()), withNull);
        await shouldFindAsync(x => x.Children[0].Box.Words!.Any(), withNull);
        await shouldFindAsync(x => !x.Children[0].Box.Words!.Any(), none, missing, empty);
        await shouldFindAsync(x => x.Children[0].Box.Words!.IsEmpty(), none, missing, empty);

        // The null in the list differs from "a", and a list that is null has no element that does
        await shouldFindAsync(x => x.Children.Any(c => c.Box.Words!.Any(w => w != "a")), withNull);
        await shouldFindAsync(x => x.Children[0].Box.Words!.Any(w => w != "a"), withNull);
        await shouldFindAsync(x => x.DuplicatedWords.Any(w => w != "a"), withNull);
    }

    [Fact]
    public Task a_changed_case_inside_any_and_all() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => c.Name.ToUpper() == "A"),
        x => x.Children.Any(c => c.Name.ToUpper() == "A" && c.Numbers.Contains(3)),
        x => x.Children.Any(c => c.Words[0].ToUpper() == "A"),
        x => x.Children.Any(c => c.Kids[0].Name.ToUpper() == "A"),
        x => x.Children.All(c => c.Name.ToUpper() == "A"),
        x => x.Children.All(c => c.Name.ToUpper() != "A"),
        x => x.Children.All(c => c.Words[0].ToUpper() != "A"));

    // ToUpper(), ToLower() and Trim() are not in the JSON, where a jsonpath looked for a member of that name
    [Fact]
    public Task a_changed_case_in_string_filters() => shouldMatchLinqToObjectsAsync(
        x => x.Children.Any(c => c.Name.ToUpper().StartsWith("A")),
        x => x.Children.Any(c => c.Name.ToUpper().Contains("A")),
        x => x.Children.Any(c => c.Name.ToUpper().EndsWith("A")),
        x => x.Children.Any(c => c.Name.Trim().StartsWith("a")),
        x => x.Children.Any(c => c.Name.ToUpper().StartsWith("a", StringComparison.OrdinalIgnoreCase)),
        x => x.Children.Any(c => Regex.IsMatch(c.Name.ToUpper(), "^A$")),
        x => !x.Children.Any(c => c.Name.ToUpper().StartsWith("A")),
        x => x.Children.Any(c => c.Name.ToUpper().StartsWith("A") && c.Numbers.Contains(3)),
        x => x.Children.Any(c => c.Kids[0].Name.ToUpper().StartsWith("A")),
        x => x.Children.Any(c => c.Kids.Any(k => k.Name.ToUpper().Contains("A"))),
        x => x.Children.All(c => c.Name.ToUpper().StartsWith("A")),
        x => x.Children.All(c => !c.Name.ToUpper().StartsWith("A")));

    [Fact]
    public Task a_changed_case_in_a_scalar_list() => shouldMatchLinqToObjectsAsync(
        x => x.Children[0].Words.Any(w => w.ToUpper() == "A"),
        x => x.Children[0].Words.Any(w => w.ToUpper() != "A"),
        x => x.Children[0].Words.Any(w => w.ToUpper().StartsWith("A")),
        x => x.Children[0].Words.Any(w => Regex.IsMatch(w.ToUpper(), "^A$")),
        x => x.Children[0].Words.All(w => w.ToUpper() == "A"),
        x => x.Children[0].Words.All(w => w.ToUpper() != "A"),
        x => x.Children.Any(c => c.Words.Any(w => w.ToUpper() == "A")),
        x => x.Children.Any(c => c.Name == "a" && c.Words.Any(w => w.ToLower() == "a")),
        x => x.Children.All(c => c.Words.All(w => w.ToUpper() != "A")),
        x => x.DuplicatedWords.Any(w => w.ToUpper() == "A"),
        x => x.DuplicatedWords.Any(w => w.ToUpper().StartsWith("A")),
        x => x.DuplicatedWords.Any(w => w.Length == 2),
        x => x.DuplicatedWords.All(w => w.ToUpper() == "B"));

    // These kept the value and dropped the rest of the predicate, or were refused
    [Fact]
    public Task all_with_other_predicates() => shouldMatchLinqToObjectsAsync(
        x => x.DuplicatedWords.All(w => w == "b"),
        x => x.DuplicatedWords.All(w => w != "b"),
        x => x.DuplicatedWords.All(w => w.StartsWith("b")),
        x => x.Children.All(c => c.Words.Contains("a")),
        x => x.Children.All(c => !c.Words.Contains("a")),
        x => x.Children.All(c => c.Kids[0].Name == "a" || c.Kids[1].Words.Contains("b")));

    [Fact]
    public async Task what_cannot_be_translated_is_refused()
    {
        foreach (var filter in new Expression<Func<PositionedDoc, bool>>[]
                 {
                     x => x.Children[0].Numbers.Any(n => n.ToString() == "3"),
                     x => x.Children[0].Words.All(w => w != null),
                     x => x.DuplicatedWords.All(w => w != null),
                     x => x.Children.Count(c => c.Name.ToUpper().StartsWith("A")) == 1
                 })
        {
            await Should.ThrowAsync<BadLinqExpressionException>(() =>
                theSession.Query<PositionedDoc>().Where(filter).ToListAsync());
        }
    }

    [Fact]
    public Task all_over_dates() => shouldMatchLinqToObjectsAsync(
        x => x.Children.All(c => c.Date == _day),
        x => x.Children.All(c => c.Date != _day),
        x => x.Children.All(c => c.Date > _day),
        x => x.Children.All(c => c.Date >= _day),
        x => x.Children.All(c => c.Date < _day),
        x => x.Children.All(c => c.Date <= _day),
        x => !x.Children.All(c => c.Date <= _day));

    [Fact]
    public async Task a_whole_element_behind_a_position()
    {
        await storeAsync();
        var kid = _docs[3].Children[1].Kids[0];

        var found = await theSession.Query<PositionedDoc>().Where(x => x.Children[1].Kids.Contains(kid)).ToListAsync();

        found.ShouldHaveSingleItem().Id.ShouldBe(_docs[3].Id);
    }

    [Fact]
    public async Task compiled_queries_bind_each_value()
    {
        await storeAsync();

        await bindsAsync(new PositionedDocsByWord { Word = "a" }, x => x.Children[1].Words.Contains("a"));
        await bindsAsync(new PositionedDocsByWord { Word = "b" }, x => x.Children[1].Words.Contains("b"));
        await bindsAsync(new PositionedDocsWithoutWord { Word = "a" }, x => x.Children.Any(c => !c.Words.Contains("a")));
        await bindsAsync(new PositionedDocsWithoutWord { Word = "b" }, x => x.Children.Any(c => !c.Words.Contains("b")));
        await bindsAsync(new PositionedDocsWithOtherWord { Word = "a" }, x => x.Words.Any(w => w != "a"));
        await bindsAsync(new PositionedDocsWithOtherWord { Word = "b" }, x => x.Words.Any(w => w != "b"));
        await bindsAsync(new PositionedDocsByDuplicatedWord { Word = "a" }, x => x.DuplicatedWords.Contains("a"));
        await bindsAsync(new PositionedDocsByDuplicatedWord { Word = "b" }, x => x.DuplicatedWords.Contains("b"));
        await bindsAsync(new PositionedDocsByOtherTagAndValue { Key = "a", Value = "b" },
            x => x.Children[0].Tags.Keys.Any(k => k != "a") && x.Children[0].Tags.Values.Contains("b"));
        await bindsAsync(new PositionedDocsByOtherTagAndValue { Key = "c", Value = "d" },
            x => x.Children[0].Tags.Keys.Any(k => k != "c") && x.Children[0].Tags.Values.Contains("d"));
        await bindsAsync(new PositionedDocsByKid { Kid = "a" }, x => x.Children.Any(c => c.Kids[0].Name == "a"));
        await bindsAsync(new PositionedDocsByKid { Kid = "b" }, x => x.Children.Any(c => c.Kids[0].Name == "b"));
        await bindsAsync(new PositionedDocsByUpperCaseName { Text = "A" }, x => x.Children.Any(c => c.Name == "a"));
        await bindsAsync(new PositionedDocsByUpperCaseName { Text = "B" }, x => x.Children.Any(c => c.Name == "b"));
        await bindsAsync(new PositionedDocsByUpperCaseWords { Text = "A" }, x => !x.Children[0].Words.Contains("a"));
        await bindsAsync(new PositionedDocsByUpperCaseWords { Text = "B" }, x => !x.Children[0].Words.Contains("b"));
        await bindsAsync(new PositionedDocsByDate { Date = _day }, x => x.Children.All(c => c.Date >= _day));
        await bindsAsync(new PositionedDocsByDate { Date = _day.AddDays(1) },
            x => x.Children.All(c => c.Date >= _day.AddDays(1)));
    }

    private async Task bindsAsync(ICompiledListQuery<PositionedDoc> query, Func<PositionedDoc, bool> expected)
    {
        var found = await theSession.QueryAsync(query);
        found.Select(x => x.Id).ShouldBe(_docs.Where(expected).Select(x => x.Id), ignoreOrder: true);
    }
}
