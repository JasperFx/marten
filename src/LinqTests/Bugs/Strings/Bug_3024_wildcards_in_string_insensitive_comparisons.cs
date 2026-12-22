using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
namespace LinqTests.Bugs;

public partial class string_matching_regressions: OneOffConfigurationsContext
{

    public record ComparisionRecord(Guid Id, string Data);

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3024_wildcards_in_string_insensitive_comparisons.ignore_case_with_percentage_wildcard_should_not_impact_results")]
    public async Task ignore_case_with_percentage_wildcard_should_not_impact_results()
    {
        theSession.Store(new ComparisionRecord(Guid.NewGuid(), "MyString"));
        await theSession.SaveChangesAsync();

        var results = await theSession.Query<ComparisionRecord>()
            .Where(x => x.Data.Equals("%MyString", StringComparison.OrdinalIgnoreCase))
            .ToListAsync();

        Assert.Empty(results);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3024_wildcards_in_string_insensitive_comparisons.ignore_case_with_underscore_wildcard_should_not_impact_results")]
    public async Task ignore_case_with_underscore_wildcard_should_not_impact_results()
    {
        theSession.Store(new ComparisionRecord(Guid.NewGuid(), "MyString"));
        await theSession.SaveChangesAsync();

        var results = await theSession.Query<ComparisionRecord>()
            .Where(x => x.Data.Equals("MyStrin_", StringComparison.OrdinalIgnoreCase))
            .ToListAsync();

        Assert.Empty(results);
    }
}
