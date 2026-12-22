using System;
using System.Threading.Tasks;
using Marten.Services;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class document_storage_shared_store_regressions: IntegrationContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_654_document_session_delete_Tests.upsert_then_delete_should_delete")]
    public async Task upsert_then_delete_should_delete()
    {
        var issue = new Issue { Id = Guid.NewGuid() };

        using var session = theStore.IdentitySession();
        session.Store(issue);
        session.Delete<Issue>(issue.Id);
        await session.SaveChangesAsync();

        var loadedIssue = await session.LoadAsync<Issue>(issue.Id);
        loadedIssue.ShouldBeNull();
    }

}
