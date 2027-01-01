#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Exceptions;
using Marten.Internal.Operations;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Storage;
using Xunit;

namespace EventSourcingTests;

public record TripStarted(string Name);
public record TripMoved(int Miles);
public record TripTag(Guid Value);

public partial class TripSummary
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Miles { get; set; }

    public void Apply(TripMoved e) => Miles += e.Miles;
}

public partial class TaggedTrip
{
    public int Moves { get; set; }
    public void Apply(TripMoved _) => Moves++;
}

/// <summary>
///     A save that PostgreSQL decides alone sends its COMMIT in the same batch as its writes. These pin which saves
///     do, which must not, and that a refused save leaves nothing behind either way.
/// </summary>
public class commit_travels_with_the_writes: OneOffConfigurationsContext
{
    private readonly CommitRecorder _recorder = new();

    private void configure(Action<StoreOptions>? configure = null)
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<TripStarted>();
            opts.Events.AddEventType<TripMoved>();
            opts.Events.RegisterTagType<TripTag>("trip");
            opts.Projections.Snapshot<TripSummary>(SnapshotLifecycle.Inline);
            configure?.Invoke(opts);
        });
    }

    private IDocumentSession open()
    {
        var session = theStore.LightweightSession();
        session.Logger = _recorder;
        return session;
    }

    private async Task<Guid> startTrip()
    {
        await using var session = theStore.LightweightSession();
        var id = session.Events.StartStream<TripSummary>(new TripStarted("one"), new TripMoved(5)).Id;
        await session.SaveChangesAsync();
        return id;
    }

    private async Task<long> versionOf(Guid id)
    {
        await using var query = theStore.QuerySession();
        return (await query.Events.FetchStreamStateAsync(id))?.Version ?? 0;
    }

    private static IEvent tagged(IDocumentSession session, Guid tag)
        => session.Events.BuildEvent(new TripMoved(1)).WithTag(new TripTag(tag));

    [Fact]
    public async Task an_append_with_an_inline_snapshot()
    {
        configure();
        var id = await startTrip();

        await using var session = open();
        var stream = await session.Events.FetchForWriting<TripSummary>(id);
        stream.AppendMany(new TripMoved(1), new TripMoved(2));
        await session.SaveChangesAsync();

        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(true);

        // What the batch returned was still read
        stream.Events.Select(x => x.Version).ShouldBe([3, 4]);
        stream.Events.ShouldAllBe(x => x.Sequence > 0);

        await using var query = theStore.QuerySession();
        var summary = (await query.LoadAsync<TripSummary>(id)).ShouldNotBeNull();
        summary.Miles.ShouldBe(8);
        summary.Version.ShouldBe(4);
    }

    [Fact]
    public async Task a_dcb_boundary()
    {
        configure();
        var tag = Guid.NewGuid();

        // Once with no version row for the tag, and once with one
        for (var i = 0; i < 2; i++)
        {
            await using var session = open();
            var boundary = await session.Events.FetchForWritingByTags<TaggedTrip>(new EventTagQuery().Or(new TripTag(tag)));
            (boundary.Aggregate?.Moves ?? 0).ShouldBe(i);
            boundary.AppendOne(tagged(session, tag));
            await session.SaveChangesAsync();

            _recorder.LastSaveCommittedWithItsWrites.ShouldBe(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_lost_dcb_boundary_saves_nothing_and_names_every_tag_that_moved(bool tagsHaveEvents)
    {
        configure();
        var moved1 = Guid.NewGuid();
        var moved2 = Guid.NewGuid();
        var still = Guid.NewGuid();

        async Task appendTo(params Guid[] tags)
        {
            await using var other = theStore.LightweightSession();
            foreach (var tag in tags) other.Events.StartStream(Guid.NewGuid(), tagged(other, tag));
            await other.SaveChangesAsync();
        }

        if (tagsHaveEvents) await appendTo(moved1, moved2, still);

        await using var session = open();
        var boundary = await session.Events.FetchForWritingByTags<TaggedTrip>(new EventTagQuery()
            .Or(new TripTag(moved1)).Or(new TripTag(moved2)).Or(new TripTag(still)));
        boundary.AppendOne(tagged(session, still));
        var bystander = session.Events.StartStream<TripSummary>(new TripStarted("lost")).Id;

        await appendTo(moved1, moved2);

        var ex = await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());
        ex.ConflictingTags.Select(x => ((TripTag)x.Value).Value).ShouldBe([moved1, moved2], ignoreOrder: true);

        (await versionOf(bystander)).ShouldBe(0);
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<TripSummary>(bystander)).ShouldBeNull();
    }

    [Fact]
    public async Task a_lost_stream_version_saves_nothing()
    {
        configure();
        var id = await startTrip();

        await using var session = open();
        var stream = await session.Events.FetchForWriting<TripSummary>(id);
        stream.AppendOne(new TripMoved(100));

        await using (var other = theStore.LightweightSession())
        {
            other.Events.Append(id, new TripMoved(1));
            await other.SaveChangesAsync();
        }

        await Should.ThrowAsync<EventStreamUnexpectedMaxEventIdException>(() => session.SaveChangesAsync());

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<TripSummary>(id))!.Miles.ShouldBe(6);
    }

    [Fact]
    public async Task a_commit_that_fails_on_a_deferred_constraint_saves_nothing()
    {
        configure();
        var id = await startTrip();
        var schema = theStore.Options.DatabaseSchemaName;

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand(
                    $"create table {schema}.trip_parent(id int primary key); create table {schema}.trip_child(id int references {schema}.trip_parent deferrable initially deferred)")
                .ExecuteNonQueryAsync();
        }

        await using var session = open();
        session.Events.Append(id, new TripMoved(1));
        session.QueueOperation(new WriteOnly($"insert into {schema}.trip_child (id) values (42)"));

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        (ex as PostgresException ?? ex.InnerException as PostgresException).ShouldNotBeNull().SqlState
            .ShouldBe(PostgresErrorCodes.ForeignKeyViolation);

        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(true);
        (await versionOf(id)).ShouldBe(2);
    }

    [Fact]
    public async Task cancelling_a_save_that_waits_on_a_lock_saves_nothing()
    {
        configure();
        var id = await startTrip();

        await using var blocker = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await blocker.CreateCommand($"select 1 from {theStore.Options.DatabaseSchemaName}.mt_streams for update")
            .ExecuteNonQueryAsync();

        await using var session = open();
        session.Events.Append(id, new TripMoved(1));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Should.ThrowAsync<OperationCanceledException>(() => session.SaveChangesAsync(cancellation.Token));

        await tx.RollbackAsync();
        (await versionOf(id)).ShouldBe(2);
    }

    [Fact]
    public async Task the_save_runs_at_read_committed_whatever_the_database_defaults_to()
    {
        configure(opts => opts.Connection(ConnectionSource.ConnectionString +
                                          ";Options=-c default_transaction_isolation=serializable"));
        var id = await startTrip();
        var table = $"{theStore.Options.DatabaseSchemaName}.isolation_seen";

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($"create table {table}(level text)").ExecuteNonQueryAsync();
        }

        await using var session = open();
        session.Events.Append(id, new TripMoved(1));
        session.QueueOperation(new WriteOnly($"insert into {table} values (current_setting('transaction_isolation'))"));
        await session.SaveChangesAsync();
        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(true);

        await using var check = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await check.OpenAsync();
        (await check.CreateCommand($"select level from {table}").ExecuteScalarAsync()).ShouldBe("read committed");
    }

    [Fact]
    public async Task a_refusal_made_in_code_keeps_its_own_commit()
    {
        configure(opts => opts.Events.UseMandatoryStreamTypeDeclaration = true);

        await using var session = open();
        var id = Guid.NewGuid();
        session.Events.Append(id, new TripMoved(1));

        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(false);
        (await versionOf(id)).ShouldBe(0);
    }

    [Fact]
    public async Task a_document_insert_keeps_its_own_commit()
    {
        // marten#6564: unless PostgreSQL makes the concurrency checks
        configure(opts => opts.Advanced.DecideConcurrencyChecksOnServer = false);
        var id = await startTrip();

        await using var session = open();
        session.Events.Append(id, new TripMoved(1));
        session.Insert(new TripSummary { Id = id });

        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(false);
        (await versionOf(id)).ShouldBe(2);
    }

    // marten#6502: queued SQL that returns rows ahead of an answer is refused in C#
    [Fact]
    public async Task queued_sql_ahead_of_an_answer_keeps_its_own_commit()
    {
        configure();
        var id = await startTrip();

        await using var session = open();
        session.QueueSqlCommand("select 1");
        session.Events.Append(id, new TripMoved(1));

        await Should.ThrowAsync<QueuedSqlReturnedRowsException>(() => session.SaveChangesAsync());
        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(false);
        (await versionOf(id)).ShouldBe(2);
    }

    [Fact]
    public async Task a_transaction_participant_keeps_its_own_commit()
    {
        configure();
        var id = await startTrip();
        var participant = new RecordingParticipant();

        await using var session = open();
        ((ITransactionParticipantRegistrar)session).AddTransactionParticipant(participant);
        session.Events.Append(id, new TripMoved(1));
        await session.SaveChangesAsync();

        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(false);
        participant.TransactionWasOpen.ShouldBeTrue();
    }

    [Fact]
    public async Task a_transaction_of_the_callers_is_not_committed()
    {
        configure();
        var id = await startTrip();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var session = theStore.LightweightSession(SessionOptions.ForTransaction(tx)))
        {
            session.Logger = _recorder;
            session.Events.Append(id, new TripMoved(1));
            await session.SaveChangesAsync();
        }

        _recorder.LastSaveCommittedWithItsWrites.ShouldBe(false);
        await tx.RollbackAsync();
        (await versionOf(id)).ShouldBe(2);
    }

    [Fact]
    public async Task a_failure_to_read_the_results_is_reported_as_committed_and_never_replayed()
    {
        configure();
        var id = await startTrip();

        await using var session = open();
        session.Events.Append(id, new TripMoved(1));
        session.QueueOperation(new UnreadableOperation());

        var ex = await Should.ThrowAsync<MartenException>(() => session.SaveChangesAsync());
        ex.Message.ShouldContain("was committed");
        ex.InnerException.ShouldBeOfType<MartenCommandException>();

        // Once: MartenCommandException on its own is replayed by the write retry policy
        (await versionOf(id)).ShouldBe(3);
    }

    // Breaks the promise it makes, with the exception type the write pipeline would otherwise retry
    private class UnreadableOperation: Marten.Internal.Operations.IStorageOperation, IServerDecidedOperation
    {
        public bool CanDecideOnServer(bool raiseRefusals) => true;
        public void DecideOnServer() { }
        public Type DocumentType => typeof(IEvent);
        public OperationRole Role() => OperationRole.Other;

        public void ConfigureCommand(Weasel.Postgresql.ICommandBuilder builder, IStorageSession session)
            => builder.Append("select 1");

        public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
            => throw new MartenCommandException(null, new InvalidCastException("nope"));
    }

    private class WriteOnly(string sql): Marten.Internal.Operations.IStorageOperation, NoDataReturnedCall
    {
        public Type DocumentType => typeof(IEvent);
        public OperationRole Role() => OperationRole.Other;

        public void ConfigureCommand(Weasel.Postgresql.ICommandBuilder builder, IStorageSession session)
            => builder.Append(sql);

        public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
            => Task.CompletedTask;
    }

    private class RecordingParticipant: ITransactionParticipant
    {
        public bool TransactionWasOpen { get; private set; }

        public async Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
        {
            await using var command = new NpgsqlCommand("select 1", connection, transaction);
            TransactionWasOpen = (int)(await command.ExecuteScalarAsync(token))! == 1;
        }
    }

    private class CommitRecorder: IMartenSessionLogger
    {
        public bool? LastSaveCommittedWithItsWrites { get; private set; }

        private void record(NpgsqlBatch batch)
        {
            // Reads go through here too
            if (batch.BatchCommands.Cast<NpgsqlBatchCommand>().Any(x => x.CommandText.Contains("mt_quick_append_events")))
            {
                LastSaveCommittedWithItsWrites = batch.BatchCommands[^1].CommandText.Trim() == "commit";
            }
        }

        public void LogSuccess(NpgsqlCommand command) { }
        public void LogFailure(NpgsqlCommand command, Exception ex) { }
        public void LogSuccess(NpgsqlBatch batch) => record(batch);
        public void LogFailure(NpgsqlBatch batch, Exception ex) => record(batch);
        public void LogFailure(Exception ex, string message) { }
        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit) { }
        public void OnBeforeExecute(NpgsqlCommand command) { }
        public void OnBeforeExecute(NpgsqlBatch batch) { }
    }
}
