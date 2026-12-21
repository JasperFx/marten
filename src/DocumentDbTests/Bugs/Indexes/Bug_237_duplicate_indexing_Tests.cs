using System.Threading.Tasks;
using Marten.Services;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class index_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_237_duplicate_indexing_Tests.save")]
    public async Task save()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Issue>()
                .Duplicate(x => x.AssigneeId)
                .ForeignKey<User>(x => x.AssigneeId);
        });

        theSession.Store(new Issue());
        await theSession.SaveChangesAsync();
    }

}
