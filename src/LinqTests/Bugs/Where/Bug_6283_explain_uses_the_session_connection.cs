using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

public class Bug6283Doc
{
    public Guid Id { get; set; }
    public int Number { get; set; }
}

/// <summary>
///     marten#6283: <c>IMartenQueryable.ExplainAsync()</c> opened a connection of its own instead of using the
///     session's, so the EXPLAIN saw neither the session's open transaction (its uncommitted writes) nor anything
///     set on its connection, such as a <c>SET LOCAL</c>.
/// </summary>
public partial class where_clause_custom_store_regressions: OneOffConfigurationsContext
{
    private async Task storeCommittedDocuments(int count)
    {
        StoreOptions(opts => opts.Schema.For<Bug6283Doc>());

        await theStore.BulkInsertDocumentsAsync(Enumerable.Range(0, count)
            .Select(i => new Bug6283Doc { Id = Guid.NewGuid(), Number = i }).ToArray());
    }

    private static Task<Marten.Linq.QueryPlan> explainSequentialRead(IQuerySession session) =>
        session.Query<Bug6283Doc>().Where(x => x.Number > 5).ExplainAsync();

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6283_explain_uses_the_session_connection.a_set_local_in_a_session_transaction_reaches_the_plan")]
    public async Task a_set_local_in_a_session_transaction_reaches_the_plan()
    {
        await storeCommittedDocuments(100);

        decimal baseline;
        await using (var query = theStore.QuerySession())
        {
            baseline = (await explainSequentialRead(query)).TotalCost!.Value;
        }

        await using var session = theStore.LightweightSession();
        await session.BeginTransactionAsync();

        // Every page read now costs a thousand times as much, which only the session's connection knows about
        await session.ExecuteAsync(new NpgsqlCommand("set local seq_page_cost = 1000"));

        var plan = await explainSequentialRead(session);
        plan.TotalCost!.Value.ShouldBeGreaterThan(baseline * 10);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6283_explain_uses_the_session_connection.a_session_over_a_caller_owned_transaction_explains_inside_it")]
    public async Task a_session_over_a_caller_owned_transaction_explains_inside_it()
    {
        await storeCommittedDocuments(100);

        decimal baseline;
        await using (var query = theStore.QuerySession())
        {
            baseline = (await explainSequentialRead(query)).TotalCost!.Value;
        }

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var set = new NpgsqlCommand("set local seq_page_cost = 1000", conn, tx))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using var session = theStore.QuerySession(SessionOptions.ForTransaction(tx));
        var plan = await explainSequentialRead(session);
        plan.TotalCost!.Value.ShouldBeGreaterThan(baseline * 10);

        await tx.RollbackAsync();
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6283_explain_uses_the_session_connection.explain_analyze_sees_the_sessions_uncommitted_documents")]
    public async Task explain_analyze_sees_the_sessions_uncommitted_documents()
    {
        StoreOptions(opts => opts.Schema.For<Bug6283Doc>());
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using var session = theStore.LightweightSession(SessionOptions.ForTransaction(tx));
        session.Store(Enumerable.Range(0, 25).Select(i => new Bug6283Doc { Id = Guid.NewGuid(), Number = i })
            .ToArray());

        // A flush inside the caller's transaction, which the caller has not committed
        await session.SaveChangesAsync();

        var plan = await session.Query<Bug6283Doc>().ExplainAsync(configureExplain: x => x.Analyze());
        plan.ActualRows.ShouldBe(25);

        // Nobody outside the transaction sees them
        await using (var other = theStore.QuerySession())
        {
            (await other.Query<Bug6283Doc>().CountAsync()).ShouldBe(0);
        }

        await tx.RollbackAsync();
    }
}
