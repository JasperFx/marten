using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class Bug6419ReadOnlyTags
{
    public Guid Id { get; set; }
    public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
}

/// <summary>
///     marten#6419: a member declared as <c>IReadOnlyDictionary&lt;,&gt;</c> is stored like any other dictionary, so LINQ
///     translates it like one. The indexer used to compile to <c>where data is null</c> and match nothing.
/// </summary>
public partial class dictionary_regressions
{
    private async Task<Guid> storeReadOnlyTagsAsync()
    {
        // The class shares one store, so start each fact from an empty table
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6419ReadOnlyTags));

        var match = new Bug6419ReadOnlyTags { Tags = new Dictionary<string, string> { ["a"] = "b" } };
        var other = new Bug6419ReadOnlyTags { Tags = new Dictionary<string, string> { ["c"] = "d", ["e"] = "f" } };

        theSession.Store(match, other);
        await theSession.SaveChangesAsync();

        return match.Id;
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.indexer")]
    public async Task read_only_dictionary_indexer()
    {
        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags["a"] == "b").ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.contains_key")]
    public async Task read_only_dictionary_contains_key()
    {
        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.ContainsKey("a")).ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.keys_contains")]
    public async Task read_only_dictionary_keys_contains()
    {
        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.Keys.Contains("a")).ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.values_contains")]
    public async Task read_only_dictionary_values_contains()
    {
        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.Values.Contains("b")).ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.contains_entry")]
    public async Task read_only_dictionary_contains_entry()
    {
        var id = await storeReadOnlyTagsAsync();
        var pair = new KeyValuePair<string, string>("a", "b");

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.Contains(pair)).ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.any_by_key")]
    public async Task read_only_dictionary_any_by_key()
    {
        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.Any(p => p.Key == "a"))
            .ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.count")]
    public async Task read_only_dictionary_count()
    {
        // Newtonsoft writes a "$type" key into a dictionary held by an interface-typed member, which a key count sees
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization());

        var id = await storeReadOnlyTagsAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.Count == 1).ToListAsync();

        found.Select(x => x.Id).ShouldBe([id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6419_read_only_dictionary_members.order_by_indexer")]
    public async Task read_only_dictionary_order_by_indexer()
    {
        await storeReadOnlyTagsAsync();
        var last = new Bug6419ReadOnlyTags { Tags = new Dictionary<string, string> { ["a"] = "z" } };
        theSession.Store(last);
        await theSession.SaveChangesAsync();

        var found = await theSession.Query<Bug6419ReadOnlyTags>().Where(x => x.Tags.ContainsKey("a"))
            .OrderByDescending(x => x.Tags["a"]).ToListAsync();

        found.Select(x => x.Tags["a"]).ShouldBe(["z", "b"]);
    }
}
