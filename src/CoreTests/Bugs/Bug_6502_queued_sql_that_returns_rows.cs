using System;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
///     marten#6502: SQL queued with <c>QueueSqlCommand</c> that returns a row shifted every answer after it in the
///     batch by one, so a failed optimistic concurrency check went unnoticed and an inline snapshot beside it failed
///     with an InvalidCastException that named neither. Marten now refuses such a batch, naming the statement, and
///     commits none of it.
/// </summary>
public class Bug_6502_queued_sql_that_returns_rows: OneOffConfigurationsContext
{
    private const string Select = "select 1";
    private const string SelectNotify = "select pg_notify('bug_6502', 'cab 12')";
    private const string Notify = "notify bug_6502, 'cab 12'";

    private async Task configureAsync()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<Bug6502Cab>(SnapshotLifecycle.Inline);
            opts.Schema.For<Bug6502Driver>().UseOptimisticConcurrency(true);
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    // Stores a driver, changes it through another session, then saves the stale copy with sql queued around the Store
    private async Task<(Exception? Error, string Name)> saveStaleCopyAsync(string sql, bool queuedBefore)
    {
        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Bug6502Driver { Id = id, Name = "the first" });
            await session.SaveChangesAsync();
        }

        await using var late = theStore.LightweightSession();
        var mine = (await late.LoadAsync<Bug6502Driver>(id))!;

        await using (var other = theStore.LightweightSession())
        {
            var theirs = (await other.LoadAsync<Bug6502Driver>(id))!;
            theirs.Name = "the other session's";
            other.Store(theirs);
            await other.SaveChangesAsync();
        }

        Exception? error = null;
        try
        {
            if (queuedBefore) late.QueueSqlCommand(sql);
            mine.Name = "its own";
            late.Store(mine);
            if (!queuedBefore) late.QueueSqlCommand(sql);
            await late.SaveChangesAsync();
        }
        catch (Exception e)
        {
            error = e;
        }

        await using var query = theStore.QuerySession();
        return (error, (await query.LoadAsync<Bug6502Driver>(id))!.Name);
    }

    [Theory]
    [InlineData(Select)]
    [InlineData(SelectNotify)]
    public async Task a_row_returning_statement_before_a_concurrency_check_is_refused_and_named(string sql)
    {
        await configureAsync();

        var (error, name) = await saveStaleCopyAsync(sql, queuedBefore: true);

        var refused = error.ShouldBeOfType<QueuedSqlReturnedRowsException>();
        refused.Message.ShouldContain(sql);
        refused.Statements.ShouldContain(sql);

        // Nothing in the batch committed
        name.ShouldBe("the other session's");
    }

    [Fact]
    public async Task a_statement_that_returns_nothing_leaves_the_concurrency_check_alone()
    {
        await configureAsync();

        var (error, name) = await saveStaleCopyAsync(Notify, queuedBefore: true);

        error.ShouldBeOfType<ConcurrencyException>();
        name.ShouldBe("the other session's");
    }

    [Fact]
    public async Task a_row_returning_statement_after_every_answer_is_harmless_and_allowed()
    {
        await configureAsync();

        // Queued after the Store, so its row comes after every answer the batch reads: the concurrency check still
        // sees its own answer, as it always did
        var (error, name) = await saveStaleCopyAsync(Select, queuedBefore: false);

        error.ShouldBeOfType<ConcurrencyException>();
        name.ShouldBe("the other session's");
    }

    [Fact]
    public async Task a_row_returning_statement_after_every_answer_still_commits()
    {
        await configureAsync();

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Bug6502Driver { Id = id, Name = "the first" });
            session.QueueSqlCommand(SelectNotify);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Bug6502Driver>(id))!.Name.ShouldBe("the first");
    }

    [Fact]
    public async Task a_row_returning_statement_beside_an_inline_snapshot_is_refused_and_named()
    {
        await configureAsync();

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Bug6502Cab>(id, new Bug6502Started());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Bug6502Cab>(id);
            session.QueueSqlCommand(SelectNotify);
            stream.AppendOne(new Bug6502Offered(1));

            var refused = await Should.ThrowAsync<QueuedSqlReturnedRowsException>(() => session.SaveChangesAsync());
            refused.Message.ShouldContain(SelectNotify);
        }

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(id))!.Version.ShouldBe(1);
        (await query.LoadAsync<Bug6502Cab>(id))!.Last.ShouldBe(0);
    }

    [Fact]
    public async Task a_statement_that_returns_nothing_beside_an_inline_snapshot_saves()
    {
        await configureAsync();

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Bug6502Cab>(id, new Bug6502Started());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Bug6502Cab>(id);
            session.QueueSqlCommand(Notify);
            stream.AppendOne(new Bug6502Offered(1));
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Bug6502Cab>(id))!.Last.ShouldBe(1);
    }
}

public class Bug6502Driver
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public record Bug6502Started;

public record Bug6502Offered(int No);

public class Bug6502Cab
{
    public Guid Id { get; set; }
    public int Last { get; set; }
    public void Apply(Bug6502Started e) { }
    public void Apply(Bug6502Offered e) => Last = e.No;
}
