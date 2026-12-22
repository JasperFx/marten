using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;

namespace LinqTests.Bugs;

public partial class include_regressions: IntegrationContext
{

    // This class used to own a schema of its own; on the shared store it starts from empty tables

    [Fact(DisplayName = "LinqTests.Bugs.Bug_3082_trouble_with_repeated_include_usage.query_multiple_times")]
    public async Task query_multiple_times()
    {
        await theSession.BeginTransactionAsync(CancellationToken.None);

        await executeQuery();
        await executeQuery();
    }

    private async Task executeQuery()
    {
        User3082 user = null;
        BusinessFields businessField = null;
        var userEducation = await theSession
            .Query<UserEducation>()
            .Include<User3082>(x => x.UserId, u => user = u)
            .Include<BusinessFields>(x => x.EducationFieldId, bf => businessField = bf)
            .FirstOrDefaultAsync(x => x.Id == Guid.NewGuid().ToString());
    }
}

public class UserEducation
{
    public string Id{ get; set; }
    public string EducationFieldId { get; set; }
    public string UserId { get; set; }
}

public class User3082
{
    public string Id { get; set; }
    public string Name { get; set; }
}
public class BusinessFields
{
    public string Id { get; set; }
    public string Name { get; set; }
}
