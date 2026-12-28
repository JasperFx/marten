using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Newtonsoft;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace LinqTests.Bugs;

// Each serializer reads its own attribute, and the encoder of System.Text.Json escapes the + of the second one
public enum RenamedKey
{
    Plain,

    [JsonStringEnumMemberName("renamed-a")]
    [EnumMember(Value = "renamed-a")]
    A,

    [JsonStringEnumMemberName("b+c")]
    [EnumMember(Value = "b+c")]
    B
}

public class DocWithNamedKeys
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Dictionary<RenamedKey, string> ByKey { get; set; } = new();
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<short, string> ByNumber { get; set; } = new();
    public Dictionary<DateTime, string> ByDate { get; set; } = new();
    public Dictionary<string, NamedEntry> Entries { get; set; } = new();
}

public class NamedEntry
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

[JsonSerializable(typeof(DocWithNamedKeys))]
public partial class DocWithNamedKeysJson: JsonSerializerContext;

public class NamedKeysDocsByOtherTag: ICompiledListQuery<DocWithNamedKeys>
{
    public string Tag { get; set; } = "";

    public Expression<Func<IMartenQueryable<DocWithNamedKeys>, IEnumerable<DocWithNamedKeys>>> QueryIs() =>
        q => q.Where(x => x.Tags.Keys.Any(k => k != Tag));
}

public class NamedKeysDocsByTag: ICompiledListQuery<DocWithNamedKeys>
{
    public string Tag { get; set; } = "";

    public Expression<Func<IMartenQueryable<DocWithNamedKeys>, IEnumerable<DocWithNamedKeys>>> QueryIs() =>
        q => q.Where(x => x.Tags.ContainsKey(Tag));
}

/// <summary>
///     A dictionary filter named the key itself, with ToString(), and matched nothing when the serializer stores the
///     key under another name: a renamed enum member (#5376 for keys), or a string key that is cased.
/// </summary>
public partial class dictionary_regressions
{
    private async Task storeNamedKeysAsync(Action<StoreOptions> serializer)
    {
        StoreOptions(serializer);
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(DocWithNamedKeys));

        theSession.Store(
            new DocWithNamedKeys
            {
                Name = "one",
                ByKey = { [RenamedKey.A] = "v" },
                Tags = { ["FirstKey"] = "v" },
                ByNumber = { [1] = "v" }
            },
            new DocWithNamedKeys
            {
                Name = "two",
                ByKey = { [RenamedKey.B] = "v" },
                Tags = { ["it's"] = "w" },
                ByNumber = { [2] = "v" }
            },
            new DocWithNamedKeys { Name = "three", ByKey = { [RenamedKey.Plain] = "v" } });
        await theSession.SaveChangesAsync();
    }

    private async Task shouldOnlyFindNamedAsync(string name, params Expression<Func<DocWithNamedKeys, bool>>[] filters)
    {
        foreach (var filter in filters)
        {
            var found = await theSession.Query<DocWithNamedKeys>().Where(filter).Select(x => x.Name).ToListAsync();
            found.ShouldBe([name], filter.ToString());
        }
    }

    private async Task shouldFindRenamedEnumKeysAsync()
    {
        await shouldOnlyFindNamedAsync("one",
            x => x.ByKey.ContainsKey(RenamedKey.A),
            x => x.ByKey.Keys.Contains(RenamedKey.A),
            x => x.ByKey.Any(p => p.Key == RenamedKey.A),
            x => x.ByKey.Keys.Any(k => k == RenamedKey.A),
            x => x.ByKey[RenamedKey.A] == "v");
        await shouldOnlyFindNamedAsync("two",
            x => x.ByKey.ContainsKey(RenamedKey.B),
            x => x.ByKey.Keys.Contains(RenamedKey.B),
            x => x.ByKey.Any(p => p.Key == RenamedKey.B),
            x => x.ByKey[RenamedKey.B] == "v");
        await shouldOnlyFindNamedAsync("three",
            x => x.ByKey.ContainsKey(RenamedKey.Plain),
            x => x.ByKey[RenamedKey.Plain] == "v");
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString)]
    public async Task finds_dictionary_keys_of_renamed_enum_members(bool systemTextJson, EnumStorage enumStorage)
    {
        await storeNamedKeysAsync(opts =>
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

        await shouldFindRenamedEnumKeysAsync();
    }

    // The options of a trimmed application know the types of the document and no others
    [Fact]
    public async Task finds_dictionary_keys_of_renamed_enum_members_with_a_source_generated_resolver()
    {
        await storeNamedKeysAsync(opts => opts.UseSystemTextJsonForSerialization(
            new JsonSerializerOptions { TypeInfoResolver = DocWithNamedKeysJson.Default }));

        await shouldFindRenamedEnumKeysAsync();
    }

    // Newtonsoft cases the keys of a dictionary along with the properties, System.Text.Json only when it is told to
    public static TheoryData<string, Action<StoreOptions>> KeyCasings() => new()
    {
        { "Newtonsoft", opts => opts.UseNewtonsoftForSerialization() },
        { "Newtonsoft camel case", opts => opts.UseNewtonsoftForSerialization(casing: Casing.CamelCase) },
        { "Newtonsoft snake case", opts => opts.UseNewtonsoftForSerialization(casing: Casing.SnakeCase) },
        { "System.Text.Json", opts => opts.UseSystemTextJsonForSerialization() },
        { "System.Text.Json camel case", opts => opts.UseSystemTextJsonForSerialization(casing: Casing.CamelCase) },
        { "System.Text.Json snake case", opts => opts.UseSystemTextJsonForSerialization(casing: Casing.SnakeCase) },
        {
            "System.Text.Json key policy",
            opts => opts.UseSystemTextJsonForSerialization(configure: o =>
                o.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase)
        }
    };

    [Theory]
    [MemberData(nameof(KeyCasings))]
    public async Task finds_dictionary_keys_the_serializer_cases(string name, Action<StoreOptions> serializer)
    {
        await storeNamedKeysAsync(serializer);

        await shouldOnlyFindNamedAsync("one",
            x => x.Tags.ContainsKey("FirstKey"),
            x => x.Tags.Keys.Contains("FirstKey"),
            x => x.Tags["FirstKey"] == "v",
            x => x.Tags.Any(p => p.Key == "FirstKey"),
            x => x.Tags.Any(p => p.Value == "v"),
            x => x.Tags.Keys.Any(k => k == "FirstKey"),
            x => x.Tags.Keys.Any(k => k != "it's"),
            x => x.ByNumber.Any(p => p.Key == 1),
            x => x.ByNumber.Keys.Any(k => k == 1),
            x => x.ByNumber.ContainsKey(1),
            x => x.ByNumber[1] == "v");
        await shouldOnlyFindNamedAsync("two",
            x => x.Tags.ContainsKey("it's"),
            x => x.Tags["it's"] == "w",
            x => x.Tags.Any(p => p.Key == "it's"),
            x => x.Tags.Any(p => p.Value == "w"));

        (await theSession.QueryAsync(new NamedKeysDocsByTag { Tag = "FirstKey" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new NamedKeysDocsByTag { Tag = "it's" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new NamedKeysDocsByOtherTag { Tag = "FirstKey" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new NamedKeysDocsByOtherTag { Tag = "it's" })).Single().Name.ShouldBe("one");
    }

    // These were taken for the key and the value of the pair, and searched the dictionary for them
    [Fact]
    public async Task a_key_or_value_inside_the_value_of_a_pair_is_refused()
    {
        StoreOptions(_ => { });

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.Query<DocWithNamedKeys>().Where(x => x.Entries.Any(p => p.Value.Key == "a")).ToListAsync());
        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.Query<DocWithNamedKeys>().Where(x => x.Entries.Any(p => p.Value.Value == "a")).ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task finds_dictionary_keys_that_are_dates(bool systemTextJson)
    {
        await useSerializerAsync(systemTextJson);
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(DocWithNamedKeys));
        theSession.Store(
            new DocWithNamedKeys { Name = "one", ByDate = { [new DateTime(2026, 1, 2)] = "v" } },
            new DocWithNamedKeys { Name = "two", ByDate = { [new DateTime(2026, 2, 1)] = "v" } });
        await theSession.SaveChangesAsync();

        await shouldOnlyFindNamedAsync("one",
            x => x.ByDate.ContainsKey(new DateTime(2026, 1, 2)),
            x => x.ByDate[new DateTime(2026, 1, 2)] == "v");
    }
}
