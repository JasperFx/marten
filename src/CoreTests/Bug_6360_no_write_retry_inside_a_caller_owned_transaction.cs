#nullable enable
using System;
using System.Threading.Tasks;
using System.Transactions;
using Marten;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using Marten.Util;
using Npgsql;
using Polly;
using Polly.Retry;
using Shouldly;
using Xunit;

namespace CoreTests;

public class Bug6360Doc
{
    public Guid Id { get; set; }
}

/// <summary>
/// #6360. When the session's transaction belongs to the caller -- <c>SessionOptions.ForTransaction(tx)</c> or an
/// ambient <c>TransactionScope</c> -- no replay of a failed commit can succeed: PostgreSQL has aborted the caller's
/// transaction, Marten cannot begin a fresh one in its place, and the replay runs in the aborted one. The write
/// pipeline is not consulted there, so the commit is attempted once and the caller sees the original failure (here
/// a deadlock, 40P01), not the <see cref="SessionTransactionUnusableException" /> the replays used to end in.
/// </summary>
/// <remarks>
/// The deadlock is real as far as Marten can tell: a function raises SQLSTATE 40P01 from inside the commit's batch,
/// so PostgreSQL aborts the transaction exactly as it does for a detected deadlock.
/// </remarks>
public class Bug_6360_no_write_retry_inside_a_caller_owned_transaction: OneOffConfigurationsContext
{
    private const string RaiseDeadlock = "select bug6360_raise_deadlock()";

    private int _retries;

    public Bug_6360_no_write_retry_inside_a_caller_owned_transaction()
    {
        StoreOptions(opts => opts.Schema.For<Bug6360Doc>());
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "create or replace function public.bug6360_raise_deadlock() returns void language plpgsql as " +
            "$$ begin raise exception 'bug 6360: a deadlock' using errcode = '40P01'; end $$;", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A write pipeline that retries anything and counts how often, so a test can see it was not asked.</summary>
    private void useACountingWritePipeline()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<Bug6360Doc>();
            opts.ConfigureWritePolly(builder => builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(),
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromMilliseconds(10),
                OnRetry = _ =>
                {
                    _retries++;
                    return default;
                }
            }));
        });
    }

    [Fact]
    public async Task the_counting_pipeline_does_retry_a_deadlock_in_a_transaction_marten_owns()
    {
        // The control: without it the tests below could pass because the pipeline was never wired in
        useACountingWritePipeline();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var session = theStore.LightweightSession();
        session.Store(new Bug6360Doc { Id = Guid.NewGuid() });
        session.QueueSqlCommand(RaiseDeadlock);

        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());

        _retries.ShouldBe(3);
    }

    [Fact]
    public async Task an_external_transaction_is_attempted_once()
    {
        useACountingWritePipeline();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var failure = await saveWithADeadlockAsync(theStore.LightweightSession(SessionOptions.ForTransaction(tx)));

        _retries.ShouldBe(0);
        assertTheDeadlockReachedTheCaller(failure);

        // Still the caller's to resolve
        await Should.NotThrowAsync(async () => await tx.RollbackAsync());
    }

    [Fact]
    public async Task an_external_transaction_marten_commits_is_attempted_once()
    {
        useACountingWritePipeline();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // shouldAutoCommit: Marten commits (and on failure rolls back) the caller's transaction object, but it
        // still cannot begin a new one, so a replay has nowhere to run
        var failure = await saveWithADeadlockAsync(
            theStore.LightweightSession(SessionOptions.ForTransaction(tx, shouldAutoCommit: true)));

        _retries.ShouldBe(0);
        assertTheDeadlockReachedTheCaller(failure);
    }

    [Fact]
    public async Task an_external_transaction_with_the_default_write_pipeline_reports_the_deadlock()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var failure = await saveWithADeadlockAsync(theStore.LightweightSession(SessionOptions.ForTransaction(tx)));

        assertTheDeadlockReachedTheCaller(failure);
    }

    [Fact]
    public async Task an_ambient_transaction_is_attempted_once()
    {
        useACountingWritePipeline();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        Exception failure;
        using (new TransactionScope(TransactionScopeOption.Required,
                   new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                   TransactionScopeAsyncFlowOption.Enabled))
        {
            failure = await saveWithADeadlockAsync(theStore.LightweightSession(SessionOptions.ForCurrentTransaction()));

            // no Complete(): the scope rolls back
        }

        _retries.ShouldBe(0);
        assertTheDeadlockReachedTheCaller(failure);
    }

    [Fact]
    public void an_unusable_transaction_is_never_replayed_whatever_caused_it()
    {
        // The guard: a session whose transaction already refuses every command cannot be fixed by a replay, even
        // though the failure that made it unusable is one the classifier would otherwise call retryable
        var deadlock = new PostgresException("deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
        WriteRetryClassifier.IsSafeToRetry(deadlock).ShouldBeTrue();

        var unusable = new SessionTransactionUnusableException("the transaction was aborted.", deadlock);
        WriteRetryClassifier.IsSafeToRetry(unusable).ShouldBeFalse();
        WriteRetryClassifier.IsSafeToRetry(new MartenCommandException(new NpgsqlCommand(), unusable)).ShouldBeFalse();
    }

    private static async Task<Exception> saveWithADeadlockAsync(IDocumentSession session)
    {
        await using (session)
        {
            session.Store(new Bug6360Doc { Id = Guid.NewGuid() });
            session.QueueSqlCommand(RaiseDeadlock);

            var failure = await Record.ExceptionAsync(() => session.SaveChangesAsync());
            failure.ShouldNotBeNull();
            return failure;
        }
    }

    private static void assertTheDeadlockReachedTheCaller(Exception failure)
    {
        for (var e = failure; e != null; e = e.InnerException)
        {
            e.ShouldNotBeOfType<SessionTransactionUnusableException>(
                "the caller got the replay's failure instead of the deadlock");
        }

        findPostgres(failure)?.SqlState.ShouldBe(PostgresErrorCodes.DeadlockDetected);
        findPostgres(failure).ShouldNotBeNull();
    }

    private static PostgresException? findPostgres(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is PostgresException pg) return pg;
        }

        return null;
    }
}
