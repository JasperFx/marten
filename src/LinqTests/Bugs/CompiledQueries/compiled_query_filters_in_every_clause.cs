using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Internal.CompiledQueries;
using Marten.Linq;
using Marten.Linq.Members;
using Marten.Linq.Parsing;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace LinqTests.Bugs;

/// <summary>
///     A compiled query looked for the filters that bind its members in the WHERE of its first statement only. One in
///     any other place kept the value the plan was built with and matched nothing, without an error. Every query runs
///     with two values, because one run cannot tell a bound value from a frozen one.
/// </summary>
public class compiled_query_filters_in_every_clause: IntegrationContext
{
    public compiled_query_filters_in_every_clause(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(TaggedDoc)];

    // Everything in a document carries the document's name
    protected override async Task fixtureSetup()
    {
        theSession.Store(new[] { "one", "two" }.Select(name => new TaggedDoc
        {
            Name = name,
            Words = [name],
            Children =
            [
                new()
                {
                    Name = name, Tags = { [name] = "x" }, Numbered = { [name == "one" ? 1 : 2] = "x" }, Words = [name]
                }
            ]
        }).ToArray());
        await theSession.SaveChangesAsync();
    }

    public abstract class ByText<T>: ICompiledListQuery<TaggedDoc, T>
    {
        public string Text { get; set; } = "";

        public abstract Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<T>>> QueryIs();
    }

    private async Task<string> runAsync<TQuery, T>(string text) where TQuery : ByText<T>, new()
    {
        var rows = await theSession.QueryAsync(new TQuery { Text = text });
        return string.Join(",", rows.Select(x => x is TaggedDoc doc ? doc.Name : x!.ToString()));
    }

    private async Task shouldFindAsync<TQuery, T>(string withOne = "one", string withTwo = "two")
        where TQuery : ByText<T>, new()
    {
        (await runAsync<TQuery, T>("one")).ShouldBe(withOne, typeof(TQuery).Name);
        (await runAsync<TQuery, T>("two")).ShouldBe(withTwo, typeof(TQuery).Name);
    }

    public class ChildrenContaining: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Name.Contains(Text));
    }

    public class ChildrenIgnoringCase: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Name.Equals(Text, StringComparison.OrdinalIgnoreCase));
    }

    public class ChildrenWithKey: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Tags.ContainsKey(Text));
    }

    public class ChildrenWithAnyWord: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Words.Any(w => w.StartsWith(Text)));
    }

    public class Words: ByText<string>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.SelectMany(x => x.Words).Where(w => w.EndsWith(Text));
    }

    [Fact]
    public async Task behind_select_many()
    {
        await shouldFindAsync<ChildrenContaining, TaggedDoc>();
        await shouldFindAsync<ChildrenIgnoringCase, TaggedDoc>();
        await shouldFindAsync<ChildrenWithKey, TaggedDoc>();
        await shouldFindAsync<ChildrenWithAnyWord, TaggedDoc>();
        await shouldFindAsync<Words, string>();
    }

    [Fact]
    public async Task a_wildcard_behind_select_many_is_escaped()
    {
        // This one did bind, but by its raw value, so "_" matched any character
        (await runAsync<ChildrenIgnoringCase, TaggedDoc>("ONE")).ShouldBe("one");
        (await runAsync<ChildrenIgnoringCase, TaggedDoc>("o_e")).ShouldBe("");
    }

    public class OnAPage: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.OrderBy(x => x.Name).Take(10).Where(x => x.Name.Contains(Text));
    }

    [Fact]
    public Task after_a_page() => shouldFindAsync<OnAPage, TaggedDoc>();

    public record Counted(string Name, int Count)
    {
        public override string ToString() => $"{Name}:{Count}";
    }

    public class GroupsWithACount: ByText<Counted>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<Counted>>> QueryIs() =>
            q => q.GroupBy(x => x.Name).Where(g => g.Count(x => x.Name.Contains(Text)) > 0)
                .Select(g => new Counted(g.Key, g.Count()));
    }

    public class GroupsWithTwoConditions: ByText<Counted>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<Counted>>> QueryIs() =>
            q => q.GroupBy(x => x.Name).Where(g => g.Count() > 0 && 1 == g.Count(x => x.Name.StartsWith(Text)))
                .Select(g => new Counted(g.Key, g.Count()));
    }

    [Fact]
    public async Task in_having()
    {
        await shouldFindAsync<GroupsWithACount, Counted>("one:1", "two:1");
        await shouldFindAsync<GroupsWithTwoConditions, Counted>("one:1", "two:1");
    }

    public class GroupsInOrder: ByText<Counted>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<Counted>>> QueryIs() =>
            q => q.GroupBy(x => x.Name).OrderByDescending(g => g.Count(x => x.Name.Contains(Text)))
                .Select(g => new Counted(g.Key, g.Count()));
    }

    // The count is rendered twice, so one filter writes two parameters
    public class GroupsInOrderOfAProjectedCount: ByText<Counted>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<Counted>>> QueryIs() =>
            q => q.GroupBy(x => x.Name)
                .Select(g => new Counted(g.Key, g.Count(x => x.Name.Contains(Text))))
                .OrderByDescending(x => x.Count);
    }

    [Fact]
    public async Task in_the_order_of_groups()
    {
        await shouldFindAsync<GroupsInOrder, Counted>("one:1,two:1", "two:1,one:1");
        await shouldFindAsync<GroupsInOrderOfAProjectedCount, Counted>("one:1,two:0", "two:1,one:0");
    }

    public class CountsWithStatistics: ByText<Counted>
    {
        public QueryStatistics Statistics { get; } = new();

        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<Counted>>> QueryIs() =>
            q => q.OrderBy(x => x.Name).Select(x => new Counted(x.Name, x.Children.Count(c => c.Name == Text)));
    }

    [Fact]
    public Task in_a_projection_with_statistics() =>
        shouldFindAsync<CountsWithStatistics, Counted>("one:1,two:0", "one:0,two:1");

    public class ChildrenWithNumber: ICompiledListQuery<TaggedDoc>
    {
        public int Number { get; set; }

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Numbered.ContainsKey(Number));
    }

    public class ChildrenWithAChildContaining: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.SelectMany(x => x.Children).Where(c => c.Children.Any(k => k.Name.Contains(Text)));
    }

    public class CountContaining: ByText<TaggedDoc>
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children.Count(c => c.Name.Contains(Text)) > 0);
    }

    [Fact]
    public async Task a_value_that_cannot_bind_is_refused()
    {
        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new ChildrenWithNumber { Number = 1 }));

        // The text is part of the SQL here
        await Should.ThrowAsync<BadLinqExpressionException>(() => runAsync<ChildrenWithAChildContaining, TaggedDoc>("one"));
        await Should.ThrowAsync<BadLinqExpressionException>(() => runAsync<CountContaining, TaggedDoc>("one"));
    }
}

/// <summary>
///     A filter from outside Marten cannot report itself to the plan, which has to find it in the query
/// </summary>
public class compiled_query_with_a_custom_filter: OneOffConfigurationsContext
{
    public class NameContaining: ICompiledListQuery<TaggedDoc>
    {
        public string Text { get; set; } = "";

        public Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<TaggedDoc>>> QueryIs() =>
            q => q.Where(x => x.Name != "three" && x.Name.HasInside(Text));
    }

    [Fact]
    public async Task binds_on_every_execution()
    {
        StoreOptions(opts => opts.Linq.MethodCallParsers.Add(new HasInsideParser()));
        theSession.Store(new TaggedDoc { Name = "one" }, new TaggedDoc { Name = "two" }, new TaggedDoc { Name = "three" });
        await theSession.SaveChangesAsync();

        (await theSession.QueryAsync(new NameContaining { Text = "n" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new NameContaining { Text = "t" })).Single().Name.ShouldBe("two");
    }
}

public static class CustomFilterExtensions
{
    public static bool HasInside(this string text, string part) => text.Contains(part);
}

public class HasInsideParser: IMethodCallParser
{
    public bool Matches(MethodCallExpression expression) => expression.Method.Name == nameof(CustomFilterExtensions.HasInside);

    public ISqlFragment Parse(IQueryableMemberCollection memberCollection, IReadOnlyStoreOptions options,
        MethodCallExpression expression) =>
        new HasInsideFilter(memberCollection.MemberFor(expression.Arguments[0]).RawLocator,
            (string)expression.Arguments[1].ReduceToConstant().Value!);
}

public class HasInsideFilter(string locator, string part): ISqlFragment, ICompiledQueryAwareFilter
{
    private MemberInfo _member = null!;

    public string ParameterName { get; private set; } = null!;

    public void Apply(ICommandBuilder builder)
    {
        builder.Append($"{locator} like ");
        builder.AppendParameter($"%{part}%");
        ParameterName = builder.LastParameterName!;
    }

    public bool TryMatchValue(object value, MemberInfo member)
    {
        if (!part.Equals(value)) return false;

        _member = member;
        return true;
    }

    public Action<NpgsqlParameter, object> BuildSetter() => (parameter, query) =>
        parameter.Value = $"%{((PropertyInfo)_member).GetValue(query)}%";
}
