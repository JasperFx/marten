using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
namespace LinqTests.Bugs;

public partial class where_clause_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables


    [Fact(DisplayName = "LinqTests.Bugs.Bug_3027_using_string_null_check.broken_linq_condition_3")]
    public async Task broken_linq_condition_3()
    {
        var guid = Guid.NewGuid();

        theSession.Store(new Bug3027Object(Guid.NewGuid(), guid, "sometext"));
        await theSession.SaveChangesAsync();
        string? str = null;

        var query = await theSession.Query<Bug3027Object>()
            .Where(x=> x.FilterGuid == guid && (str == null || x.SomeText == str)).ToListAsync();

        query.Count.ShouldBe(1);

    }
}

public record Bug3027Object(Guid Id, Guid FilterGuid, string SomeText);
