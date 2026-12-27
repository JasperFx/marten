using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6442. QueryAsync&lt;T&gt;(sql) decides whether the caller's SQL is a whole select or a fragment, and what to put
/// in front of a fragment. "with" was looked for anywhere in the text, a fragment that did not start with where /
/// order but contained " where " was glued to the document alias with no space, and a fragment starting with
/// limit, offset or group got " where " in front of it.
/// </summary>
public partial class querying_regressions
{
    private async Task<User[]> seedUsersAsync()
    {
        StoreOptions(_ => { });
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(User));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Company));

        var users = new[]
        {
            new User { FirstName = "Anne", LastName = "with select" },
            new User { FirstName = "Bob", LastName = "Smith" },
            new User { FirstName = "Cy", LastName = "Smith" }
        };

        await using var session = theStore.LightweightSession();
        session.Store(users);
        session.Store(new Company { Name = "Smith" });
        await session.SaveChangesAsync();
        return users;
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6442_query_by_sql_fragments.with_inside_a_string_literal_is_not_a_common_table_expression")]
    public async Task with_inside_a_string_literal_is_not_a_common_table_expression()
    {
        await seedUsersAsync();

        await using var session = theStore.QuerySession();
        var found = await session.QueryAsync<User>("where data ->> 'LastName' = 'with select'");
        found.Single().FirstName.ShouldBe("Anne");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6442_query_by_sql_fragments.a_join_fragment_containing_where")]
    public async Task a_join_fragment_containing_where()
    {
        await seedUsersAsync();

        await using var session = theStore.QuerySession();
        var found = await session.QueryAsync<User>(
            $"inner join {SchemaName}.mt_doc_company c on c.data ->> 'Name' = d.data ->> 'LastName' where d.data ->> 'FirstName' = ?",
            "Bob");
        found.Single().FirstName.ShouldBe("Bob");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6442_query_by_sql_fragments.a_fragment_starting_with_a_clause_keyword")]
    public async Task a_fragment_starting_with_a_clause_keyword()
    {
        await seedUsersAsync();

        await using var session = theStore.QuerySession();
        (await session.QueryAsync<User>("limit 2")).Count.ShouldBe(2);
        (await session.QueryAsync<User>("offset 1")).Count.ShouldBe(2);
        (await session.QueryAsync<User>("order by data ->> 'FirstName' limit 1 offset 2")).Single().FirstName.ShouldBe("Cy");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6442_query_by_sql_fragments.a_plain_predicate_still_gets_where")]
    public async Task a_plain_predicate_still_gets_where()
    {
        await seedUsersAsync();

        await using var session = theStore.QuerySession();
        (await session.QueryAsync<User>("data ->> 'LastName' = ?", "Smith")).Count.ShouldBe(2);
        (await session.QueryAsync<User>("where data ->> 'LastName' = ?", "Smith")).Count.ShouldBe(2);
    }
}
