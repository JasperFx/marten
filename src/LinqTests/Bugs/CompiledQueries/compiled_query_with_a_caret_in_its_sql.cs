using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Linq;
using Marten.Linq.MatchesSql;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

/// <summary>
///     The plan of a compiled query marked its parameters with ^, which regular expressions and dictionary keys contain
///     too. Those were cut at it, and the parameters after it got the wrong values.
/// </summary>
public class compiled_query_with_a_caret_in_its_sql: IntegrationContext
{
    public compiled_query_with_a_caret_in_its_sql(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(TaggedDoc)];

    protected override async Task fixtureSetup()
    {
        theSession.Store(new[] { "one", "two" }.Select(name => new TaggedDoc
        {
            Name = name, Words = [name, "  "], Tags = { ["a^b"] = name }, Children = [new() { Name = $"{name}^" }]
        }).ToArray());
        await theSession.SaveChangesAsync();
    }

    public abstract class ByText: ICompiledListQuery<TaggedDoc, string>
    {
        public string Text { get; set; } = "";

        public abstract Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs();
    }

    public class NotWhiteSpace: ByText
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.Where(x => !string.IsNullOrWhiteSpace(x.Name) && x.Name == Text).Select(x => x.Name);
    }

    public class ByTag: ByText
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.Where(x => x.Tags["a^b"] == Text).Select(x => x.Name);
    }

    public class ByChildStartingWith: ByText
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.Where(x => x.Children.Any(c => c.Name.StartsWith("t") || c.Name.StartsWith("o")) && x.Name == Text)
                .Select(x => x.Name);
    }

    public class ByConstantWithACaret: ByText
    {
        public override Expression<Func<IMartenQueryable<TaggedDoc>, IEnumerable<string>>> QueryIs() =>
            q => q.Where(x => x.MatchesSql("d.data ->> 'Name' ~ '^(one|two)$'") && x.Name == Text).Select(x => x.Name);
    }

    [Fact]
    public async Task binds_the_parameters_around_it()
    {
        foreach (var query in new ByText[] { new NotWhiteSpace(), new ByTag(), new ByChildStartingWith(), new ByConstantWithACaret() })
        {
            foreach (var name in new[] { "one", "two" })
            {
                query.Text = name;
                (await theSession.QueryAsync(query)).ShouldBe([name], query.GetType().Name);
            }
        }
    }
}
