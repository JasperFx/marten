using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public partial class where_clause_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables

    [Fact(DisplayName = "LinqTests.Bugs.Bug_2895_no_stack_overflow_please.do_not_blow_up_in_linq_parsing")]
    public async Task do_not_blow_up_in_linq_parsing()
    {
        string? category = null;
        await theSession.Query<Entity4>().Where(p =>
                p.SomeBool == false && (category == null || p.StringArray.Contains(category)))
            .ToListAsync();
    }
}

public sealed record Entity4(Guid Id, bool SomeBool, string[] StringArray);
