using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Newtonsoft;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace LinqTests.Bugs;

public enum Bug6504Color
{
    Red,
    Green
}

public class Bug6504Child
{
    public string Name { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    public List<string> Words { get; set; } = new();
    public List<Bug6504Child> Kids { get; set; } = new();
}

public class Bug6504EntriesDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<Bug6504Color, string> ByColor { get; set; } = new();
    public Dictionary<string, Guid> Guids { get; set; } = new();
    public Dictionary<string, int> Numbers { get; set; } = new();
    public Dictionary<string, bool> Flags { get; set; } = new();
    public Dictionary<string, decimal> Amounts { get; set; } = new();
    public Dictionary<string, Bug6504Color> Colors { get; set; } = new();
    public List<Bug6504Color> ColorList { get; set; } = new();
    public List<Bug6504Child> Children { get; set; } = new();
}

public class Bug6504DocsWithTagValue: ICompiledListQuery<Bug6504EntriesDoc>
{
    public string Value { get; set; } = "";

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.Tags.Values.Contains(Value));
}

public class Bug6504DocsWithGuidValue: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Guid Value { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.Guids.Values.Contains(Value));
}

public class Bug6504DocsByKey: ICompiledListQuery<Bug6504EntriesDoc>
{
    public string Key { get; set; } = "";

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.Tags.ContainsKey(Key));
}

public class Bug6504DocsWithoutKey: ICompiledListQuery<Bug6504EntriesDoc>
{
    public string Key { get; set; } = "";

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => !x.Tags.ContainsKey(Key));
}

public class Bug6504DocsWithoutTagValue: ICompiledListQuery<Bug6504EntriesDoc>
{
    public string Value { get; set; } = "";

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => !x.Tags.Values.Contains(Value));
}

public class Bug6504DocsWithoutGuidValue: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Guid Value { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => !x.Guids.Values.Contains(Value));
}

public class Bug6504DocsWithoutColorKey: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Bug6504Color Color { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => !x.ByColor.ContainsKey(Color));
}

public class Bug6504DocsByColorKey: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Bug6504Color Color { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.ByColor.Keys.Any(k => k == Color));
}

public class Bug6504DocsByColorInList: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Bug6504Color Color { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.ColorList.Any(c => c == Color));
}

public class Bug6504DocsWithoutColorValue: ICompiledListQuery<Bug6504EntriesDoc>
{
    public Bug6504Color Color { get; set; }

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => !x.Colors.Values.Contains(Color));
}

public class Bug6504NamedDocsWithConstants: ICompiledListQuery<Bug6504EntriesDoc>
{
    public string Name { get; set; } = "";

    public Expression<Func<IMartenQueryable<Bug6504EntriesDoc>, IEnumerable<Bug6504EntriesDoc>>> QueryIs() =>
        q => q.Where(x => x.Name == Name
                          && x.ByColor.ContainsKey(Bug6504Color.Green) && !x.ByColor.ContainsKey(Bug6504Color.Red)
                          && x.Numbers.Values.Contains(5) && !x.Numbers.Values.Contains(6));
}

/// <summary>
///     marten#6504: dictionary filters that matched no rows, without an error, although the document held the key or
///     the value.
/// </summary>
public partial class dictionary_regressions
{
    // The serializer is always set: the harness defaults to Newtonsoft, which hides the escaping miss
    private async Task useSerializerAsync(bool systemTextJson, EnumStorage enumStorage = EnumStorage.AsInteger)
    {
        StoreOptions(opts =>
        {
            if (systemTextJson)
            {
                opts.UseSystemTextJsonForSerialization(enumStorage);
            }
            else
            {
                opts.UseNewtonsoftForSerialization(enumStorage);
            }
        });

        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6504EntriesDoc));
    }

    private async Task storeAsync(params Bug6504EntriesDoc[] docs)
    {
        theSession.Store(docs);
        await theSession.SaveChangesAsync();
    }

    private async Task shouldOnlyFindAsync(string name, Expression<Func<Bug6504EntriesDoc, bool>> filter)
    {
        var found = await theSession.Query<Bug6504EntriesDoc>().Where(filter).Select(x => x.Name).ToListAsync();
        found.ShouldBe([name], filter.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task bug_6504_negated_contains_key_keeps_documents_without_the_dictionary(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);

        var older = new Bug6504EntriesDoc { Name = "saved before Tags existed" };
        await storeAsync(older, new Bug6504EntriesDoc { Name = "tagged", Tags = { ["a+b"] = "v" } });

        var table = theStore.Options.Storage.MappingFor(typeof(Bug6504EntriesDoc)).TableName.QualifiedName;
        theSession.QueueSqlCommand($"update {table} set data = data - 'Tags' where id = ?", older.Id);
        await theSession.SaveChangesAsync();

        await shouldOnlyFindAsync(older.Name, x => !x.Tags.ContainsKey("a+b"));
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString)]
    public async Task bug_6504_finds_enum_keys(bool systemTextJson, EnumStorage enumStorage)
    {
        await useSerializerAsync(systemTextJson, enumStorage);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "red", ByColor = { [Bug6504Color.Red] = "v" } },
            new Bug6504EntriesDoc { Name = "green", ByColor = { [Bug6504Color.Green] = "v" } });

        await shouldOnlyFindAsync("green", x => x.ByColor.ContainsKey(Bug6504Color.Green));
        await shouldOnlyFindAsync("green", x => x.ByColor.Keys.Contains(Bug6504Color.Green));
        await shouldOnlyFindAsync("green", x => x.ByColor.Any(p => p.Key == Bug6504Color.Green));
        await shouldOnlyFindAsync("green", x => x.ByColor.Keys.Any(k => k == Bug6504Color.Green));
        await shouldOnlyFindAsync("green", x => x.ByColor.Keys.Any(k => k != Bug6504Color.Red));
        await shouldOnlyFindAsync("green", x => !x.ByColor.Keys.Any(k => k == Bug6504Color.Red));

        // The keys are text in the JSON, which does not sort as the enum does
        await Should.ThrowAsync<BadLinqExpressionException>(() => theSession.Query<Bug6504EntriesDoc>()
            .Where(x => x.ByColor.Keys.Any(k => k > Bug6504Color.Red)).ToListAsync());
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString)]
    public async Task bug_6504_finds_an_enum_in_a_list(bool systemTextJson, EnumStorage enumStorage)
    {
        await useSerializerAsync(systemTextJson, enumStorage);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "red", ColorList = [Bug6504Color.Red] },
            new Bug6504EntriesDoc { Name = "green", ColorList = [Bug6504Color.Green] });

        await shouldOnlyFindAsync("green", x => x.ColorList.Any(c => c == Bug6504Color.Green));
        await shouldOnlyFindAsync("green", x => x.ColorList.Any(c => c != Bug6504Color.Red));
        await shouldOnlyFindAsync("green", x => x.ColorList.Any(c => !(c == Bug6504Color.Red)));
        await shouldOnlyFindAsync("green", x => x.ColorList.All(c => c == Bug6504Color.Green));

        foreach (var (name, color) in new[] { ("red", Bug6504Color.Red), ("green", Bug6504Color.Green) })
        {
            (await theSession.QueryAsync(new Bug6504DocsByColorInList { Color = color })).Single().Name.ShouldBe(name);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task bug_6504_reads_the_keys_of_a_dictionary_whatever_its_values_are(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "one", Numbers = { ["a"] = 1 }, Tags = { ["a"] = "v" } },
            new Bug6504EntriesDoc { Name = "none", Tags = null!, Numbers = null! });

        await shouldOnlyFindAsync("one", x => x.Numbers.Keys.Any(k => k == "a"));
        await shouldOnlyFindAsync("one", x => x.Numbers.Keys.Any(k => k.StartsWith("a")));
        await shouldOnlyFindAsync("one", x => x.Tags.Values.Any(v => v.StartsWith("v")));

        var keys = await theSession.Query<Bug6504EntriesDoc>().Where(x => x.Name == "one")
            .SelectMany(x => x.Numbers.Keys).ToListAsync();
        keys.ShouldBe(["a"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task bug_6504_finds_entries_of_a_dictionary_behind_an_array_position(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);
        await storeAsync(
            new Bug6504EntriesDoc
            {
                Name = "first", Children = [new() { Tags = { ["a"] = "v" } }, new()]
            },
            new Bug6504EntriesDoc
            {
                Name = "second", Children = [new(), new() { Tags = { ["a"] = "v", ["b"] = "w" } }]
            });

        await shouldOnlyFindAsync("first", x => x.Children[0].Tags.ContainsKey("a"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.ContainsKey("a"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags["a"] == "v");
        await shouldOnlyFindAsync("second", x => x.Children.ElementAt(1).Tags.ContainsKey("a"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.Count == 2);
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.Count() == 2);
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.Any(p => p.Key == "b"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.Any());
        await shouldOnlyFindAsync("first", x => !x.Children[1].Tags.Any());
        await shouldOnlyFindAsync("second", x => x.Children[1].Tags.Values.Contains("w"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task bug_6504_finds_entries_of_a_dictionary_inside_a_child_collection_any(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "match", Children = [new(), new() { Tags = { ["a+b"] = "v" } }] },
            new Bug6504EntriesDoc { Name = "other", Children = [new() { Tags = { ["c"] = "d" } }] });

        await shouldOnlyFindAsync("match", x => x.Children.Any(c => c.Tags.ContainsKey("a+b")));
        await shouldOnlyFindAsync("match", x => x.Children.Any(c => c.Tags.Values.Contains("v")));
        await shouldOnlyFindAsync("match", x => x.Children.Any(c => c.Tags.Any(p => p.Value == "v")));
        await shouldOnlyFindAsync("other", x => !x.Children.Any(c => c.Tags.Values.Contains("v")));
    }

    // The position was dropped for every method call, not only for the dictionary ones
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task bug_6504_method_calls_behind_an_array_position_keep_the_position(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);

        var match = new Bug6504Child { Name = "match", Words = ["word"], Kids = [new() { Name = "kid" }] };
        var other = new Bug6504Child { Name = "other" };
        await storeAsync(
            new Bug6504EntriesDoc { Name = "first", Children = [match, other] },
            new Bug6504EntriesDoc { Name = "second", Children = [other, match] });

        await shouldOnlyFindAsync("second", x => x.Children[1].Name.StartsWith("mat"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Name.IsOneOf("match", "none"));
        await shouldOnlyFindAsync("first", x => !x.Children[1].Name.IsOneOf("match", "none"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Words.Any());
        await shouldOnlyFindAsync("first", x => x.Children[1].Words.IsEmpty());
        await shouldOnlyFindAsync("second", x => x.Children[1].Words.Any(w => w.StartsWith("wo")));
        await shouldOnlyFindAsync("second", x => x.Children[1].Kids.Any(k => k.Name == "kid"));
        await shouldOnlyFindAsync("second", x => x.Children[1].Kids.Any(k => k.Name.StartsWith("ki")));
        await shouldOnlyFindAsync("second", x => x.Children[1].Kids.Count() == 1);
        await shouldOnlyFindAsync("second", x => x.Children[1].Kids.Count(k => k.Name == "kid") == 1);
        await shouldOnlyFindAsync("second", x => x.Children[1].Kids[0].Name.StartsWith("ki"));
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString)]
    public async Task bug_6504_finds_values_that_are_not_strings(bool systemTextJson, EnumStorage enumStorage)
    {
        await useSerializerAsync(systemTextJson, enumStorage);
        var guid = Guid.NewGuid();
        await storeAsync(
            new Bug6504EntriesDoc
            {
                Name = "match",
                Guids = { ["k"] = guid },
                Numbers = { ["k"] = 5 },
                Flags = { ["k"] = true },
                Amounts = { ["k"] = 1.5m },
                Colors = { ["k"] = Bug6504Color.Green }
            },
            new Bug6504EntriesDoc
            {
                Name = "other",
                Guids = { ["k"] = Guid.NewGuid() },
                Numbers = { ["k"] = 55 },
                Flags = { ["k"] = false },
                Amounts = { ["k"] = 15m },
                Colors = { ["k"] = Bug6504Color.Red }
            });

        await shouldOnlyFindAsync("match", x => x.Guids.Values.Contains(guid));
        await shouldOnlyFindAsync("match", x => x.Guids.Any(p => p.Value == guid));
        await shouldOnlyFindAsync("match", x => x.Numbers.Values.Contains(5));
        await shouldOnlyFindAsync("match", x => x.Numbers.Any(p => p.Value == 5));
        await shouldOnlyFindAsync("match", x => x.Flags.Values.Contains(true));
        await shouldOnlyFindAsync("match", x => x.Amounts.Values.Contains(1.5m));
        await shouldOnlyFindAsync("match", x => x.Amounts.Any(p => p.Value == 1.5m));
        await shouldOnlyFindAsync("match", x => x.Colors.Values.Contains(Bug6504Color.Green));
        await shouldOnlyFindAsync("match", x => x.Colors.Any(p => p.Value == Bug6504Color.Green));

        await shouldOnlyFindAsync("match", x => x.Guids.Values.Any(v => v == guid));
        await shouldOnlyFindAsync("other", x => x.Guids.Values.Any(v => v != guid));
        await shouldOnlyFindAsync("match", x => x.Numbers.Values.Any(v => v == 5));
        await shouldOnlyFindAsync("other", x => x.Numbers.Values.Any(v => v != 5));
        await shouldOnlyFindAsync("other", x => x.Numbers.Values.Any(v => v > 5));
        await shouldOnlyFindAsync("match", x => x.Flags.Values.Any(v => v));
        await shouldOnlyFindAsync("match", x => x.Colors.Values.Any(v => v == Bug6504Color.Green));
        await shouldOnlyFindAsync("other", x => x.Colors.Values.Any(v => v != Bug6504Color.Green));
    }

    [Fact]
    public async Task bug_6504_compiled_query_binds_a_string_value_and_refuses_any_other()
    {
        await useSerializerAsync(true);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "one", Tags = { ["k"] = "1" } },
            new Bug6504EntriesDoc { Name = "two", Tags = { ["k"] = "2" } });

        (await theSession.QueryAsync(new Bug6504DocsWithTagValue { Value = "1" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new Bug6504DocsWithTagValue { Value = "2" })).Single().Name.ShouldBe("two");

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new Bug6504DocsWithGuidValue { Value = Guid.NewGuid() }));
    }

    [Fact]
    public async Task bug_6504_compiled_query_binds_a_string_key()
    {
        await useSerializerAsync(true);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "one", Tags = { ["a+b"] = "1" } },
            new Bug6504EntriesDoc { Name = "two", Tags = { ["c"] = "2" } });

        (await theSession.QueryAsync(new Bug6504DocsByKey { Key = "a+b" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new Bug6504DocsByKey { Key = "c" })).Single().Name.ShouldBe("two");

        (await theSession.QueryAsync(new Bug6504DocsWithoutKey { Key = "a+b" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new Bug6504DocsWithoutKey { Key = "c" })).Single().Name.ShouldBe("one");

        (await theSession.QueryAsync(new Bug6504DocsWithoutTagValue { Value = "1" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new Bug6504DocsWithoutTagValue { Value = "2" })).Single().Name.ShouldBe("one");
    }

    [Theory]
    [InlineData(EnumStorage.AsInteger)]
    [InlineData(EnumStorage.AsString)]
    public async Task bug_6504_compiled_query_refuses_a_negated_key_or_value_it_cannot_bind(EnumStorage enumStorage)
    {
        await useSerializerAsync(true, enumStorage);

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new Bug6504DocsWithoutGuidValue { Value = Guid.NewGuid() }));
        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new Bug6504DocsWithoutColorKey { Color = Bug6504Color.Green }));
        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new Bug6504DocsWithoutColorValue { Color = Bug6504Color.Green }));
        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new Bug6504DocsByColorKey { Color = Bug6504Color.Green }));
    }

    // Only a key or a value read from the query object is refused, not a constant beside a member that binds
    [Fact]
    public async Task bug_6504_compiled_query_keeps_constant_keys_and_values_beside_a_member()
    {
        await useSerializerAsync(true);
        await storeAsync(
            new Bug6504EntriesDoc { Name = "one", ByColor = { [Bug6504Color.Green] = "v" }, Numbers = { ["k"] = 5 } },
            new Bug6504EntriesDoc { Name = "two", ByColor = { [Bug6504Color.Green] = "v" }, Numbers = { ["k"] = 5 } },
            new Bug6504EntriesDoc { Name = "three", ByColor = { [Bug6504Color.Red] = "v" }, Numbers = { ["k"] = 5 } });

        (await theSession.QueryAsync(new Bug6504NamedDocsWithConstants { Name = "one" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new Bug6504NamedDocsWithConstants { Name = "two" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new Bug6504NamedDocsWithConstants { Name = "three" })).ShouldBeEmpty();
    }
}
