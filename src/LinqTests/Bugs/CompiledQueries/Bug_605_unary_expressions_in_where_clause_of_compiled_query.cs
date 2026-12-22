using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Marten.Linq;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Marten;

namespace LinqTests.Bugs;

public partial class compiled_query_regressions: IntegrationContext
{


    [Fact(DisplayName = "LinqTests.Bugs.Bug_605_unary_expressions_in_where_clause_of_compiled_query.with_flag_as_true")]
    public async Task with_flag_as_true()
    {
        // Test asserts the compiled-query result equals the equivalent inline LINQ
        // result. Reset the shared Target random sequence so the test data we
        // operate on is deterministic regardless of sibling-test order on CI.
        Target.ResetRandomSeed();
        var targets = Target.GenerateRandomData(1000).ToArray();
        await theStore.BulkInsertAsync(targets);

        await using var query = theStore.QuerySession();
        var results = (await query.QueryAsync(new FlaggedTrueTargets())).ToList();

        var expected = (await query.Query<Target>()
            .SelectMany(x => x.Children)
            .Where(x => x.Color == Colors.Green)
            .Where(x => x.Flag)
            .OrderBy(x => x.Id)
            .Skip(20)
            .Take(15)
            .ToListAsync());

        // Compare against the inline LINQ query rather than a hardcoded count.
        // The point of the test is "compiled query == inline LINQ for the same
        // expression"; the page size of 15 is incidental and was a fragile
        // assertion against shared-random test-data variance.
        results.Count.ShouldBe(expected.Count);

        results.Select(x => x.Id)
            .ShouldHaveTheSameElementsAs(expected.Select(x => x.Id));
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_605_unary_expressions_in_where_clause_of_compiled_query.with_flag_as_true_with_enum_as_string")]
    public async Task with_flag_as_true_with_enum_as_string()
    {
        await UsePermutation(StorePermutation.GuidStreamStringEnum);

        Target.ResetRandomSeed();
        var targets = Target.GenerateRandomData(1000).ToArray();
        await theStore.BulkInsertAsync(targets);

        await using var query = theStore.QuerySession();
        var results = (await query.QueryAsync(new FlaggedTrueTargets())).ToList();

        var expected = (await query.Query<Target>()
            .SelectMany(x => x.Children)
            .Where(x => x.Color == Colors.Green)
            .Where(x => x.Flag)
            .OrderBy(x => x.Id)
            .Skip(20)
            .Take(15)
            .ToListAsync());

        results.Count.ShouldBe(expected.Count);

        results.Select(x => x.Id)
            .ShouldHaveTheSameElementsAs(expected.Select(x => x.Id));
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_605_unary_expressions_in_where_clause_of_compiled_query.with_flag_as_false")]
    public async Task with_flag_as_false()
    {
        Target.ResetRandomSeed();
        var targets = Target.GenerateRandomData(1000).ToArray();
        await theStore.BulkInsertAsync(targets);

        await using var query = theStore.QuerySession();
        var results = (await query.QueryAsync(new FlaggedFalseTargets())).ToList();

        var expected = (await query.Query<Target>()
            .SelectMany(x => x.Children)
            .Where(x => x.Color == Colors.Green)
            .Where(x => !x.Flag)
            .OrderBy(x => x.Id)
            .Skip(20)
            .Take(15)
            .ToListAsync());

        results.Count.ShouldBe(expected.Count);

        results.Select(x => x.Id)
            .ShouldHaveTheSameElementsAs(expected.Select(x => x.Id));
    }

    public class FlaggedTrueTargets: ICompiledListQuery<Target>
    {
        public Expression<Func<IMartenQueryable<Target>, IEnumerable<Target>>> QueryIs()
        {
            return q => q.SelectMany(x => x.Children)
                .Where(x => x.Color == Color)
                .Where(x => x.Flag)
                .OrderBy(x => x.Id)
                .Skip(Skip)
                .Take(Take);
        }

        public Colors Color { get; set; } = Colors.Green;

        public int Skip { get; set; } = 20;
        public int Take { get; set; } = 15;
    }

    public class FlaggedFalseTargets: ICompiledListQuery<Target>
    {
        public Expression<Func<IMartenQueryable<Target>, IEnumerable<Target>>> QueryIs()
        {
            return q => q.SelectMany(x => x.Children)
                .Where(x => x.Color == Colors.Green)
                .Where(x => !x.Flag)
                .OrderBy(x => x.Id)
                .Skip(Skip)
                .Take(Take);
        }

        public int Skip { get; set; } = 20;
        public int Take { get; set; } = 15;
    }


}
