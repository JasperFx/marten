using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public partial class select_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_where_matches_where_before_select_different_type")]
    public async Task select_before_where_matches_where_before_select_different_type()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "low" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "mid" } };
        var doc3 = new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "high" } };

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        // Normal order: Where().Select()
        var expected = await theSession.Query<DocWithInner>()
            .Where(x => x.Inner.Value > 40)
            .Select(x => x.Inner)
            .ToListAsync();

        // Reversed order: Select().Where()
        var actual = await theSession.Query<DocWithInner>()
            .Select(x => x.Inner)
            .Where(x => x.Value > 40)
            .ToListAsync();

        actual.Count.ShouldBe(expected.Count);
        actual.Select(x => x.Value).OrderBy(x => x)
            .ShouldBe(expected.Select(x => x.Value).OrderBy(x => x));
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_where_with_same_type")]
    public async Task select_before_where_with_same_type()
    {
        // Target.Inner is also of type Target, so this tests same-type Select hoisting
        var targets = Target.GenerateRandomData(50).ToArray();
        await theStore.BulkInsertAsync(targets);

        // Only targets where Inner is not null
        var targetsWithInner = targets.Where(x => x.Inner != null).ToArray();

        // Normal order
        var expected = await theSession.Query<Target>()
            .Where(x => x.Inner != null && x.Inner.Number > 0)
            .Select(x => x.Inner)
            .ToListAsync();

        // Reversed order
        var actual = await theSession.Query<Target>()
            .Select(x => x.Inner)
            .Where(x => x != null && x.Number > 0)
            .ToListAsync();

        actual.Count.ShouldBe(expected.Count);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_multiple_where_clauses")]
    public async Task select_before_multiple_where_clauses()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } };
        var doc3 = new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "gamma" } };

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        // Multiple Where clauses after Select
        var results = await theSession.Query<DocWithInner>()
            .Select(x => x.Inner)
            .Where(x => x.Value > 5)
            .Where(x => x.Value < 80)
            .ToListAsync();

        results.Count.ShouldBe(2);
        results.ShouldContain(x => x.Value == 10);
        results.ShouldContain(x => x.Value == 50);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_where_with_string_comparison")]
    public async Task select_before_where_with_string_comparison()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } };
        var doc3 = new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "gamma" } };

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        var results = await theSession.Query<DocWithInner>()
            .Select(x => x.Inner)
            .Where(x => x.Text == "beta")
            .ToListAsync();

        results.Count.ShouldBe(1);
        results[0].Value.ShouldBe(50);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_where_with_first_or_default")]
    public async Task select_before_where_with_first_or_default()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } };

        theSession.Store(doc1, doc2);
        await theSession.SaveChangesAsync();

        var result = await theSession.Query<DocWithInner>()
            .Select(x => x.Inner)
            .Where(x => x.Text == "beta")
            .FirstOrDefaultAsync();

        result.ShouldNotBeNull();
        result.Value.ShouldBe(50);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_before_where_with_count")]
    public async Task select_before_where_with_count()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } };
        var doc3 = new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "gamma" } };

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        var count = await theSession.Query<DocWithInner>()
            .Select(x => x.Inner)
            .Where(x => x.Value > 40)
            .CountAsync();

        count.ShouldBe(2);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.where_before_and_after_select")]
    public async Task where_before_and_after_select()
    {
        var doc1 = new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } };
        var doc2 = new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } };
        var doc3 = new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "gamma" } };

        theSession.Store(doc1, doc2, doc3);
        await theSession.SaveChangesAsync();

        // Pre-Select Where on document + post-Select Where on projected type
        var results = await theSession.Query<DocWithInner>()
            .Where(x => x.Name != "one")
            .Select(x => x.Inner)
            .Where(x => x.Value < 80)
            .ToListAsync();

        results.Count.ShouldBe(1);
        results[0].Value.ShouldBe(50);
    }

    private async Task storeThreeAsync()
    {
        theSession.Store(
            new DocWithInner { Id = Guid.NewGuid(), Name = "one", Inner = new InnerDoc { Value = 10, Text = "alpha" } },
            new DocWithInner { Id = Guid.NewGuid(), Name = "two", Inner = new InnerDoc { Value = 50, Text = "beta" } },
            new DocWithInner { Id = Guid.NewGuid(), Name = "three", Inner = new InnerDoc { Value = 90, Text = "gamma" } });
        await theSession.SaveChangesAsync();
    }

    // marten#6389: a Where() after an anonymous-type projection was ignored and every row came back
    [Fact]
    public async Task where_after_an_anonymous_projection()
    {
        await storeThreeAsync();

        var rows = await theSession.Query<DocWithInner>()
            .Select(x => new { N = x.Name, V = x.Inner.Value })
            .Where(y => y.V > 40 && y.N != "three")
            .ToListAsync();

        rows.Single().N.ShouldBe("two");

        var nested = await theSession.Query<DocWithInner>()
            .Select(x => new { Outer = new { x.Inner, Label = x.Name } })
            .Where(y => y.Outer.Inner.Text == "gamma" && y.Outer.Label == "three")
            .ToListAsync();

        nested.Single().Outer.Inner.Value.ShouldBe(90);
    }

    // marten#6389
    [Fact]
    public async Task where_after_an_object_initializer_projection()
    {
        await storeThreeAsync();

        var rows = await theSession.Query<DocWithInner>()
            .Select(x => new NameAndValue { Name = x.Name, Value = x.Inner.Value })
            .Where(y => y.Value < 60)
            .ToListAsync();

        rows.Select(x => x.Name).OrderBy(x => x).ShouldBe(["one", "two"]);
    }

    // marten#6389
    [Fact]
    public async Task predicate_terminators_after_an_anonymous_projection()
    {
        await storeThreeAsync();

        var query = theSession.Query<DocWithInner>().Select(x => new { N = x.Name, V = x.Inner.Value });

        (await query.CountAsync(y => y.V > 40)).ShouldBe(2);
        (await query.AnyAsync(y => y.N == "nobody")).ShouldBeFalse();
        (await query.Where(y => y.N == "one").SingleAsync()).V.ShouldBe(10);
    }

    // marten#6389: a Where() Marten cannot read back to the document is refused rather than dropped
    [Fact]
    public async Task untranslatable_where_after_a_projection_is_refused()
    {
        await storeThreeAsync();

        // A constructor projection has no member to read back to
        await Should.ThrowAsync<JasperFx.BadLinqExpressionException>(() => theSession.Query<DocWithInner>()
            .Select(x => new NameAndValueRecord(x.Name, x.Inner.Value))
            .Where(y => y.Value > 40)
            .ToListAsync());

        // A member the object initializer does not set
        await Should.ThrowAsync<JasperFx.BadLinqExpressionException>(() => theSession.Query<DocWithInner>()
            .Select(x => new NameAndValue { Name = x.Name })
            .Where(y => y.Value > 40)
            .ToListAsync());

        // marten#6386: a Where() after a page of a projection cannot be applied to that page
        await Should.ThrowAsync<JasperFx.BadLinqExpressionException>(() => theSession.Query<DocWithInner>()
            .Select(x => new { N = x.Name, V = x.Inner.Value })
            .Take(2)
            .Where(y => y.V > 40)
            .ToListAsync());
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3009_select_before_where.select_deep_member_before_where")]
    public async Task select_deep_member_before_where()
    {
        var doc1 = new DocWithNested
        {
            Id = Guid.NewGuid(),
            Level1 = new Level1Doc
            {
                Level2 = new Level2Doc { Score = 100, Label = "a" }
            }
        };
        var doc2 = new DocWithNested
        {
            Id = Guid.NewGuid(),
            Level1 = new Level1Doc
            {
                Level2 = new Level2Doc { Score = 200, Label = "b" }
            }
        };

        theSession.Store(doc1, doc2);
        await theSession.SaveChangesAsync();

        // Select a deeply nested member, then filter
        var results = await theSession.Query<DocWithNested>()
            .Select(x => x.Level1.Level2)
            .Where(x => x.Score > 150)
            .ToListAsync();

        results.Count.ShouldBe(1);
        results[0].Label.ShouldBe("b");
    }
}

public class DocWithInner
{
    public Guid Id { get; set; }
    public string Name { get; set; }
    public InnerDoc Inner { get; set; }
}

public class InnerDoc
{
    public int Value { get; set; }
    public string Text { get; set; }
}

public class DocWithNested
{
    public Guid Id { get; set; }
    public Level1Doc Level1 { get; set; }
}

public class Level1Doc
{
    public Level2Doc Level2 { get; set; }
}

public class Level2Doc
{
    public int Score { get; set; }
    public string Label { get; set; }
}

public class NameAndValue
{
    public string Name { get; set; }
    public int Value { get; set; }
}

public record NameAndValueRecord(string Name, int Value);
