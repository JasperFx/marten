using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public class TaggedDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    public Dictionary<int, string> Numbered { get; set; } = new();
    public List<string> Words { get; set; } = new();
    public string[] Codes { get; set; } = [];
    public List<TaggedDoc> Children { get; set; } = new();
}

/// <summary>
///     Marten writes a dictionary key and a list position into the text of the SQL. A compiled query is planned once,
///     from generated values, so a key or position read from the query object kept its generated value and matched
///     nothing, without an error.
/// </summary>
public class compiled_query_keys_and_positions: IntegrationContext
{
    public compiled_query_keys_and_positions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(TaggedDoc)];

    protected override async Task fixtureSetup()
    {
        theSession.Store(
            new TaggedDoc
            {
                Name = "one", Tags = { ["a"] = "x", ["b"] = "y" }, Numbered = { [1] = "x", [2] = "y" },
                Words = ["x", "y"], Codes = ["x", "y"], Children = [new() { Name = "x" }, new() { Name = "y" }]
            },
            new TaggedDoc
            {
                Name = "two", Tags = { ["a"] = "y", ["b"] = "x" }, Numbered = { [1] = "y", [2] = "x" },
                Words = ["y", "x"], Codes = ["y", "x"], Children = [new() { Name = "y" }, new() { Name = "x" }]
            });
        await theSession.SaveChangesAsync();
    }

    public class ByKey: ICompiledListQuery<TaggedDoc>
    {
        public string Key { get; set; } = "";

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Tags[Key] == "x");
    }

    public class ByNumberedKey: ICompiledListQuery<TaggedDoc>
    {
        public int Key { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Numbered[Key] == "x");
    }

    public class OrderedByKey: ICompiledListQuery<TaggedDoc>
    {
        public string Key { get; set; } = "";

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.OrderBy(x => x.Tags[Key]);
    }

    public class SelectedByKey: ICompiledListQuery<TaggedDoc, string>
    {
        public string Key { get; set; } = "";

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.Select(x => x.Tags[Key]);
    }

    public class ByChildPosition: ICompiledListQuery<TaggedDoc>
    {
        public int Position { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children[Position].Name == "x");
    }

    // Without the check, the position it plans with would stay in the SQL: the generated one is negative and refused
    public class ByPlannedPosition: ICompiledListQuery<TaggedDoc>, IQueryPlanning
    {
        public int Position { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children[Position].Name == "x");

        public void SetUniqueValuesForQueryPlanning() => Position = 1;
    }

    public class ByElementAt: ICompiledListQuery<TaggedDoc>
    {
        public int Position { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Words.ElementAt(Position) == "x");
    }

    public class ByArrayPosition: ICompiledListQuery<TaggedDoc>
    {
        public int Position { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Codes[Position] == "x");
    }

    public class ByConstantKeyAndPosition: ICompiledListQuery<TaggedDoc>
    {
        private const string Key = "a";

        public string Value { get; set; } = "";

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Tags[Key] == Value && x.Children[0].Name == Value && x.Codes[0] == Value)
                .OrderBy(x => x.Tags["b"]);
    }

    private async Task shouldBeRefusedAsync<T>(ICompiledListQuery<TaggedDoc, T> query, string read)
    {
        // Twice, since the second run could find a plan the first one left in the cache
        for (var i = 0; i < 2; i++)
        {
            var failure = await Should.ThrowAsync<InvalidCompiledQueryException>(() => theSession.QueryAsync(query));
            failure.Message.ShouldContain($"`{read}`");
        }
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task a_dictionary_key_from_the_query_object_is_refused(string key)
    {
        await shouldBeRefusedAsync(new ByKey { Key = key }, "query.Key");
        await shouldBeRefusedAsync(new OrderedByKey { Key = key }, "query.Key");
        await shouldBeRefusedAsync(new SelectedByKey { Key = key }, "query.Key");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task a_numeric_dictionary_key_from_the_query_object_is_refused(int key) =>
        shouldBeRefusedAsync(new ByNumberedKey { Key = key }, "query.Key");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task a_position_from_the_query_object_is_refused(int position)
    {
        await shouldBeRefusedAsync(new ByChildPosition { Position = position }, "query.Position");
        await shouldBeRefusedAsync(new ByPlannedPosition { Position = position }, "query.Position");
        await shouldBeRefusedAsync(new ByElementAt { Position = position }, "query.Position");
        await shouldBeRefusedAsync(new ByArrayPosition { Position = position }, "query.Position");
    }

    [Fact]
    public async Task a_constant_key_and_position_bind_the_other_values()
    {
        (await theSession.QueryAsync(new ByConstantKeyAndPosition { Value = "x" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new ByConstantKeyAndPosition { Value = "y" })).Single().Name.ShouldBe("two");
    }
}
