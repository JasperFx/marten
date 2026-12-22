using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Marten.Linq;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;

namespace LinqTests.Bugs;

public partial class compiled_query_regressions: IntegrationContext
{
    [Fact(DisplayName = "LinqTests.Bugs.Bug_606_string_contains_starts_or_ends_with_in_compiled_queries.compiled_query_with_ends_with")]
    public void compiled_query_with_ends_with()
    {
        var query = theStore.Diagnostics.PreviewCommand(new WhereUsernameEndsWith("foo.com"));

        query.Parameters[0].Value.ShouldBe("%foo.com");
    }

    public class WhereUsernameEndsWith: ICompiledListQuery<User, User>
    {
        public string EndsWith { get; }

        public WhereUsernameEndsWith(string endsWith)
        {
            EndsWith = endsWith;
        }

        public Expression<Func<IMartenQueryable<User>, IEnumerable<User>>> QueryIs()
        {
            return q => q.Where(u => u.UserName.EndsWith(EndsWith));
        }
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_606_string_contains_starts_or_ends_with_in_compiled_queries.compiled_query_with_starts_with")]
    public void compiled_query_with_starts_with()
    {
        var query = theStore.Diagnostics.PreviewCommand(new WhereUsernameStartsWith("foo.com"));

        query.Parameters[0].Value.ShouldBe("foo.com%");
    }

    public class WhereUsernameStartsWith: ICompiledListQuery<User, User>
    {
        public string StartsWith { get; }

        public WhereUsernameStartsWith(string startsWith)
        {
            StartsWith = startsWith;
        }

        public Expression<Func<IMartenQueryable<User>, IEnumerable<User>>> QueryIs()
        {
            return q => q.Where(u => u.UserName.StartsWith(StartsWith));
        }
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_606_string_contains_starts_or_ends_with_in_compiled_queries.compiled_query_with_contains")]
    public void compiled_query_with_contains()
    {
        var query = theStore.Diagnostics.PreviewCommand(new WhereUsernameContains("foo.com"));

        query.Parameters[0].Value.ShouldBe("%foo.com%");
    }

    public class WhereUsernameContains: ICompiledListQuery<User, User>
    {
        public string Contains { get; }

        public WhereUsernameContains(string contains)
        {
            Contains = contains;
        }

        public Expression<Func<IMartenQueryable<User>, IEnumerable<User>>> QueryIs()
        {
            return q => q.Where(u => u.UserName.Contains(Contains));
        }
    }

}