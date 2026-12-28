using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Newtonsoft;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

public class Bug6504Doc
{
    public Guid Id { get; set; }
    public Dictionary<string, string> Tags { get; set; } = new();
    public IDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Names { get; set; } = new Dictionary<string, string>();
    public Dictionary<int, string> Numbers { get; set; } = new();
}

/// <summary>
///     marten#6504: <c>ContainsKey</c>, <c>Keys.Contains</c> and <c>Any(p =&gt; p.Key == key)</c> on a dictionary member
///     matched nothing when the key held a character System.Text.Json escapes as <c>\uXXXX</c>. The key went into a
///     <c>text[]</c> path literal as the serializer's JSON, where a backslash only makes the next character literal, so
///     <c>"a\u002Bb"</c> was read as the key <c>au002Bb</c>. The indexer found the same key, and Newtonsoft, which does
///     not escape these characters, always did.
/// </summary>
public partial class serializer_regressions
{
    public static IEnumerable<object[]> Bug6504Keys()
    {
        // One row per character class, under each serializer
        var keys = new[]
        {
            "plain",
            "a+b",          // escaped by System.Text.Json's default encoder
            "a&b",          // HTML-sensitive
            "a<b>",         // HTML-sensitive
            "Ä",            // non-ASCII
            "it's",         // apostrophe, escaped by STJ and doubled for the SQL literal
            "say \"hi\"",   // double quote, escaped by both serializers
            "back\\slash",  // backslash, escaped by both serializers
            "a,b}{c"        // the text[] literal's own delimiters
        };

        foreach (var serializer in new[] { "SystemTextJson", "Newtonsoft" })
        {
            foreach (var key in keys)
            {
                yield return [serializer, key];
            }
        }
    }

    private DocumentStore bug6504Store(string serializer) => SeparateStore(opts =>
    {
        if (serializer == "Newtonsoft")
        {
            opts.UseNewtonsoftForSerialization();
        }
        else
        {
            opts.UseSystemTextJsonForSerialization();
        }

        opts.DatabaseSchemaName = "bug6504_" + serializer.ToLowerInvariant();
    });

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6504_dictionary_keys_the_serializer_escapes.every_key_form_finds_the_stored_key")]
    [MemberData(nameof(Bug6504Keys))]
    public async Task every_key_form_finds_a_key_the_serializer_escapes(string serializer, string key)
    {
        var store = bug6504Store(serializer);
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6504Doc));

        var doc = new Bug6504Doc
        {
            Tags = { [key] = "v" },
            Labels = { [key] = "v" },
            Names = new Dictionary<string, string> { [key] = "v" }
        };
        var other = new Bug6504Doc
        {
            Tags = { ["other"] = "v" },
            Labels = { ["other"] = "v" },
            Names = new Dictionary<string, string> { ["other"] = "v" }
        };

        await using (var session = store.LightweightSession())
        {
            session.Store(doc, other);
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();

        // The indexer always found it: the control
        (await query.Query<Bug6504Doc>().Where(x => x.Tags[key] == "v").Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id]);

        (await query.Query<Bug6504Doc>().Where(x => x.Tags.ContainsKey(key)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id], "Dictionary.ContainsKey");
        (await query.Query<Bug6504Doc>().Where(x => x.Tags.Keys.Contains(key)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id], "Dictionary.Keys.Contains");
        (await query.Query<Bug6504Doc>().Where(x => x.Tags.Any(p => p.Key == key)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id], "Dictionary.Any(p => p.Key == key)");

        (await query.Query<Bug6504Doc>().Where(x => x.Labels.ContainsKey(key)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id], "IDictionary.ContainsKey");
        (await query.Query<Bug6504Doc>().Where(x => x.Names.ContainsKey(key)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id], "IReadOnlyDictionary.ContainsKey");

        // And a key that is not there is still not found
        var missing = key + "-missing";
        (await query.Query<Bug6504Doc>().Where(x => x.Tags.ContainsKey(missing)).CountAsync()).ShouldBe(0);
    }

    // A key that is not a string is written as the JSON of its value, unquoted for a number
    [Theory(DisplayName = "LinqTests.Bugs.Bug_6504_dictionary_keys_the_serializer_escapes.a_numeric_key_is_still_found")]
    [InlineData("SystemTextJson")]
    [InlineData("Newtonsoft")]
    public async Task a_numeric_key_is_still_found(string serializer)
    {
        var store = bug6504Store(serializer);
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6504Doc));

        var doc = new Bug6504Doc { Numbers = { [42] = "v" } };
        await using (var session = store.LightweightSession())
        {
            session.Store(doc, new Bug6504Doc { Numbers = { [7] = "v" } });
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await query.Query<Bug6504Doc>().Where(x => x.Numbers.ContainsKey(42)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id]);
        (await query.Query<Bug6504Doc>().Where(x => x.Numbers.Keys.Contains(42)).Select(x => x.Id).ToListAsync())
            .ShouldBe([doc.Id]);
    }
}
