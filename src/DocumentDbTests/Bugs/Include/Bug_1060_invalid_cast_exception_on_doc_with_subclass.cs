using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using Marten;

namespace DocumentDbTests.Bugs;

public partial class include_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1060_invalid_cast_exception_on_doc_with_subclass.can_issue_query_on_doc_hierarchy_with_include")]
    public async Task can_issue_query_on_doc_hierarchy_with_include()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<User>()
                .AddSubClass<SuperUser>()
                .AddSubClass<AdminUser>();
            opts.Schema.For<Issue>();
        });

        var user = new User { Id = System.Guid.NewGuid() };
        var admin = new AdminUser { Id = System.Guid.NewGuid() };
        var issue = new Issue { Id = System.Guid.NewGuid(), ReporterId = user.Id };
        var issue2 = new Issue { Id = System.Guid.NewGuid(), ReporterId = admin.Id };

        await using var session = theStore.LightweightSession();
        session.Store(user);
        session.Store(admin);
        session.Store(issue);
        session.Store(issue2);
        await session.SaveChangesAsync();

        var users = new List<User>();
        var admins = new List<AdminUser>();

        var userIssues = (await session.Query<Issue>()
            .Include(i => i.ReporterId, users)
            .ToListAsync());

        var adminIssues = (await session.Query<Issue>()
            .Include(i => i.ReporterId, admins)
            .ToListAsync());

        // validate for parent document (base class)
        users.Count(p => p != null).ShouldBe(2);

        // validate for subclass document
        admins.Count(p => p != null).ShouldBe(1);
    }

}
