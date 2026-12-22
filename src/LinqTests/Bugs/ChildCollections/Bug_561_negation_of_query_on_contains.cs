using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public partial class child_collection_regressions: IntegrationContext
{

    private async Task seed_561()
    {
        await theStore.Advanced.ResetAllData();
        var doc1 = new DocWithArrays { Strings = ["a", "b", "c"] };
        var doc2 = new DocWithArrays { Strings = ["c", "d", "e"] };
        var doc3 = new DocWithArrays { Strings = ["d", "e", "f"] };
        var doc4 = new DocWithArrays { Strings = ["g", "h", "i"] };

        theSession.Store(doc1, doc2, doc3, doc4);

        await theSession.SaveChangesAsync();
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_561_negation_of_query_on_contains.negated_contains")]
    public async Task negated_contains()
    {
        #region sample_negated-contains
        (await theSession.Query<DocWithArrays>().CountAsync(x => !x.Strings.Contains("c")))
            .ShouldBe(2);
        #endregion
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_561_negation_of_query_on_contains.NotContainsInExpressionThrowsNotSupportedException")]
    public async Task NotContainsInExpressionThrowsNotSupportedException()
    {
        (await theSession.Query<DocWithArrays>().CountAsync(x => x.Strings.Contains("d") && !x.Strings.Contains("c")))
            .ShouldBe(1);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_561_negation_of_query_on_contains.ExpressionWithNotContainsReturnsCorrectResults")]
    public async Task ExpressionWithNotContainsReturnsCorrectResults()
    {
        (await theSession.Query<DocWithArrays>().CountAsync(x => x.Strings.Contains("d") && !x.Strings.Contains("c")))
            .ShouldBe(1);
    }
}

public class Bug_561_negation_of_query_on_contains_with_camel_casing: BugIntegrationContext, IAsyncLifetime
{
    public Bug_561_negation_of_query_on_contains_with_camel_casing()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(casing: Casing.CamelCase));
    }

    public override async ValueTask InitializeAsync()
    {
        var doc1 = new DocWithArrays { Strings = ["a", "b", "c"] };
        var doc2 = new DocWithArrays { Strings = ["c", "d", "e"] };
        var doc3 = new DocWithArrays { Strings = ["d", "e", "f"] };
        var doc4 = new DocWithArrays { Strings = ["g", "h", "i"] };

        theSession.Store(doc1, doc2, doc3, doc4);

        await theSession.SaveChangesAsync();
    }

    public override ValueTask DisposeAsync()
    {
        return base.DisposeAsync();
    }

    [Fact]
    public async Task negated_contains()
    {
        (await theSession.Query<DocWithArrays>().CountAsync(x => !x.Strings.Contains("c")))
            .ShouldBe(2);
    }

    [Fact]
    public async Task NotContainsInExpressionThrowsNotSupportedException()
    {
        (await theSession.Query<DocWithArrays>().CountAsync(x => x.Strings.Contains("d") && !x.Strings.Contains("c")))
            .ShouldBe(1);
    }

    [Fact]
    public async Task ExpressionWithNotContainsReturnsCorrectResults()
    {
        (await theSession.Query<DocWithArrays>().CountAsync(x => x.Strings.Contains("d") && !x.Strings.Contains("c")))
            .ShouldBe(1);
    }
}

public class DocWithArrays
{
    public Guid Id { get; set; }

    public int[] Numbers { get; set; }

    public string[] Strings { get; set; }

    public DateTime[] Dates { get; set; }
}
