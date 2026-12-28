using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Shouldly;

namespace LinqTests.Bugs;

public class LabelledTicket
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, string> Labels { get; set; } = new();
    public Dictionary<int, string> Numbers { get; set; } = new();
    public List<LabelledTicket> Children { get; set; } = new();
}

/// <summary>
///     A compiled query's member inside a negated filter froze at the value the plan was built with: the filter that
///     binds it sat inside a NotWhereFragment, where the plan did not look. Every query runs twice with different
///     values, because one run cannot tell a bound value from a frozen one.
/// </summary>
public partial class compiled_query_regressions
{
    public class NotContaining: ICompiledListQuery<Ticket>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<Ticket>>> QueryIs() =>
            q => q.Where(x => !x.Name.Contains(Text));
    }

    public class NotStartingWith: ICompiledListQuery<Ticket>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<Ticket>>> QueryIs() =>
            q => q.Where(x => !x.Name.StartsWith(Text));
    }

    public class NotEndingWith: ICompiledListQuery<Ticket>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<Ticket>>> QueryIs() =>
            q => q.Where(x => !x.Name.EndsWith(Text));
    }

    public class NotEqualIgnoringCase: ICompiledListQuery<Ticket>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<Ticket>>> QueryIs() =>
            q => q.Where(x => !x.Name.Equals(Text, StringComparison.OrdinalIgnoreCase));
    }

    public class NeitherContainingNorAbove: ICompiledListQuery<Ticket>
    {
        public string Text { get; set; } = string.Empty;
        public int Number { get; set; }

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<Ticket>>> QueryIs() =>
            q => q.Where(x => !(x.Name.Contains(Text) || x.Number > Number));
    }

    public class CountNotContaining: ICompiledQuery<Ticket, IEnumerable<TicketCount>>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<Ticket>, IEnumerable<TicketCount>>> QueryIs() =>
            q => q.GroupBy(x => x.Name)
                .Select(g => new TicketCount { Name = g.Key, Count = g.Count(x => !x.Name.Contains(Text)) });
    }

    public class TicketCount
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    public class AnyChildNotContaining: ICompiledListQuery<LabelledTicket>
    {
        public string Text { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<LabelledTicket>, IEnumerable<LabelledTicket>>> QueryIs() =>
            q => q.Where(x => x.Children.Any(c => !c.Name.Contains(Text)));
    }

    public class WithLabel: ICompiledListQuery<LabelledTicket>
    {
        public string Label { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<LabelledTicket>, IEnumerable<LabelledTicket>>> QueryIs() =>
            q => q.Where(x => x.Labels.ContainsKey(Label));
    }

    public class WithoutLabel: ICompiledListQuery<LabelledTicket>
    {
        public string Label { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<LabelledTicket>, IEnumerable<LabelledTicket>>> QueryIs() =>
            q => q.Where(x => !x.Labels.ContainsKey(Label));
    }

    public class WithoutNumber: ICompiledListQuery<LabelledTicket>
    {
        public int Number { get; set; }

        public Expression<Func<IMartenQueryable<LabelledTicket>, IEnumerable<LabelledTicket>>> QueryIs() =>
            q => q.Where(x => !x.Numbers.ContainsKey(Number));
    }

    public class NamedWithConstantKeys: ICompiledListQuery<LabelledTicket>
    {
        public string Name { get; set; } = string.Empty;

        public Expression<Func<IMartenQueryable<LabelledTicket>, IEnumerable<LabelledTicket>>> QueryIs() =>
            q => q.Where(x => x.Name == Name && x.Numbers.ContainsKey(1) && !x.Numbers.ContainsKey(2));
    }

    [Fact]
    public async Task negated_string_filters_bind_on_every_execution()
    {
        await seedAsync_5711();

        names(await theSession.QueryAsync(new NotContaining { Text = "A" })).ShouldBe(["BB", "CD", "aa"]);
        names(await theSession.QueryAsync(new NotContaining { Text = "B" })).ShouldBe(["AA", "CD", "aa"]);

        names(await theSession.QueryAsync(new NotStartingWith { Text = "A" })).ShouldBe(["BB", "CD", "aa"]);
        names(await theSession.QueryAsync(new NotStartingWith { Text = "B" })).ShouldBe(["AA", "AB", "CD", "aa"]);

        names(await theSession.QueryAsync(new NotEndingWith { Text = "A" })).ShouldBe(["AB", "BB", "CD", "aa"]);
        names(await theSession.QueryAsync(new NotEndingWith { Text = "B" })).ShouldBe(["AA", "CD", "aa"]);

        names(await theSession.QueryAsync(new NotEqualIgnoringCase { Text = "aa" })).ShouldBe(["AB", "BB", "CD"]);
        names(await theSession.QueryAsync(new NotEqualIgnoringCase { Text = "ab" })).ShouldBe(["AA", "BB", "CD", "aa"]);
    }

    [Fact]
    public async Task a_filter_inside_a_negated_or_binds_on_every_execution()
    {
        await seedAsync_5711();

        names(await theSession.QueryAsync(new NeitherContainingNorAbove { Text = "A", Number = 4 }))
            .ShouldBe(["BB", "CD"]);
        names(await theSession.QueryAsync(new NeitherContainingNorAbove { Text = "B", Number = 3 }))
            .ShouldBe(["AA", "CD"]);
    }

    [Fact]
    public async Task a_negated_filter_in_a_grouped_count_binds_on_every_execution()
    {
        await seedAsync_5711();

        static string[] counted(IEnumerable<TicketCount> rows) =>
            rows.Where(x => x.Count == 1).Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        counted(await theSession.QueryAsync(new CountNotContaining { Text = "A" })).ShouldBe(["BB", "CD", "aa"]);
        counted(await theSession.QueryAsync(new CountNotContaining { Text = "B" })).ShouldBe(["AA", "CD", "aa"]);
    }

    private async Task storeLabelledTicketsAsync()
    {
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(LabelledTicket));
        theSession.Store(new[] { "one", "two" }.Select(name => new LabelledTicket
        {
            Name = name, Labels = { [name] = "x" }, Numbers = { [1] = "x" }, Children = [new() { Name = name }]
        }).ToArray());
        await theSession.SaveChangesAsync();
    }

    [Fact]
    public async Task a_negated_filter_inside_a_child_collection_any_binds_on_every_execution()
    {
        await storeLabelledTicketsAsync();

        (await theSession.QueryAsync(new AnyChildNotContaining { Text = "one" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new AnyChildNotContaining { Text = "two" })).Single().Name.ShouldBe("one");
    }

    [Fact]
    public async Task a_dictionary_key_binds_when_it_is_a_string()
    {
        await storeLabelledTicketsAsync();

        (await theSession.QueryAsync(new WithLabel { Label = "one" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new WithLabel { Label = "two" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new WithoutLabel { Label = "one" })).Single().Name.ShouldBe("two");
        (await theSession.QueryAsync(new WithoutLabel { Label = "two" })).Single().Name.ShouldBe("one");
    }

    // Only a key read from the query object is refused, not a constant beside a member that binds
    [Fact]
    public async Task any_other_dictionary_key_is_refused_unless_it_is_a_constant()
    {
        await storeLabelledTicketsAsync();

        await Should.ThrowAsync<BadLinqExpressionException>(() =>
            theSession.QueryAsync(new WithoutNumber { Number = 1 }));

        (await theSession.QueryAsync(new NamedWithConstantKeys { Name = "one" })).Single().Name.ShouldBe("one");
        (await theSession.QueryAsync(new NamedWithConstantKeys { Name = "two" })).Single().Name.ShouldBe("two");
    }
}
