using System;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.Bugs;

public record RacedFirstInsertEvent(string Name);

public class RacedFirstInsertDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>
///     Plays the second copy of the shard: the first time it applies an event, it writes the shard's progression row
///     on its own connection, as another daemon that committed first would have. The shard started from no row, so
///     its commit then runs <c>InsertProjectionProgress</c> and fails on the row's key.
/// </summary>
public partial class RacedFirstInsertProjection: EventProjection
{
    public const string ShardName = "RacedFirstInsert:All";

    private readonly string _connectionString;
    private readonly string? _progressionTable;
    private int _raced;

    /// <param name="progressionTable">The qualified progression table to race on, or null not to race</param>
    public RacedFirstInsertProjection(string connectionString, string? progressionTable)
    {
        _connectionString = connectionString;
        _progressionTable = progressionTable;
        Name = "RacedFirstInsert";
        IncludeType<RacedFirstInsertEvent>();
    }

    public override async ValueTask ApplyAsync(IDocumentOperations operations, IEvent e, CancellationToken cancellation)
    {
        if (e.Data is not RacedFirstInsertEvent raced) return;

        if (_progressionTable != null && Interlocked.Exchange(ref _raced, 1) == 0)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(cancellation);
            await using var cmd = conn.CreateCommand();

            // Past 0, so the insert's own cleanup of a failure-only row (marten#6127) leaves it alone
            cmd.CommandText = $"insert into {_progressionTable} (name, last_seq_id) values (@name, 1)";
            cmd.Parameters.AddWithValue("name", ShardName);
            await cmd.ExecuteNonQueryAsync(cancellation);
        }

        operations.Insert(new RacedFirstInsertDoc { Id = e.StreamId, Name = raced.Name });
    }
}

/// <summary>
///     marten#6416 (jasperfx#1501): two copies of a shard starting from no progression row both insert one, and the
///     loser fails with PostgresException 23505 on <c>mt_event_progression</c>. The daemon classified that as
///     <see cref="ShardFailureCategory.Other" /> and paused the shard, where a progression conflict stops it.
/// </summary>
public partial class daemon_progress_regressions
{
    [Fact(DisplayName = "DaemonTests.Bug_6416_progression_first_insert_race.losing_the_first_progression_insert_stops_the_shard_as_a_progression_conflict")]
    public async Task losing_the_first_progression_insert_stops_the_shard_as_a_progression_conflict()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(
                new RacedFirstInsertProjection(ConnectionSource.ConnectionString,
                    $"{opts.DatabaseSchemaName}.mt_event_progression"), ProjectionLifecycle.Async);
        });

        await theStore.Advanced.Clean.DeleteAllEventDataAsync();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new RacedFirstInsertEvent("one"));
            await session.SaveChangesAsync();
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        var stopped = new ShardActionWatcher(daemon.Tracker, RacedFirstInsertProjection.ShardName,
            ShardAction.Stopped, TimeSpan.FromSeconds(60));
        var paused = new ShardActionWatcher(daemon.Tracker, RacedFirstInsertProjection.ShardName,
            ShardAction.Paused, TimeSpan.FromSeconds(60));

        await daemon.StartAllAsync();

        var state = await await Task.WhenAny(stopped.Task, paused.Task);

        state.Action.ShouldBe(ShardAction.Stopped);
        var failure = state.Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.ProgressionOutOfOrder);
        failure.RootExceptionType.ShouldBe(typeof(PostgresException).FullName);

        daemon.StatusFor(RacedFirstInsertProjection.ShardName).ShouldBe(AgentStatus.Stopped);
    }

    [Fact(DisplayName = "DaemonTests.Bug_6416_progression_first_insert_race.a_duplicate_key_on_a_document_table_still_pauses_the_shard")]
    public async Task a_duplicate_key_on_a_document_table_still_pauses_the_shard()
    {
        // No race: the same first commit, but the duplicate key is the projected document's
        StoreOptions(opts =>
        {
            opts.Projections.Add(new RacedFirstInsertProjection(ConnectionSource.ConnectionString, null),
                ProjectionLifecycle.Async);
        });

        await theStore.Advanced.Clean.DeleteAllEventDataAsync();
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RacedFirstInsertDoc));

        var streamId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new RacedFirstInsertEvent("one"));

            // The projection inserts a document with the stream's id, which is already there
            session.Store(new RacedFirstInsertDoc { Id = streamId, Name = "already here" });
            await session.SaveChangesAsync();
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        var stopped = new ShardActionWatcher(daemon.Tracker, RacedFirstInsertProjection.ShardName,
            ShardAction.Stopped, TimeSpan.FromSeconds(60));
        var paused = new ShardActionWatcher(daemon.Tracker, RacedFirstInsertProjection.ShardName,
            ShardAction.Paused, TimeSpan.FromSeconds(60));

        await daemon.StartAllAsync();

        var state = await await Task.WhenAny(stopped.Task, paused.Task);

        state.Action.ShouldBe(ShardAction.Paused);
        state.Failure.ShouldNotBeNull().Category.ShouldNotBe(ShardFailureCategory.ProgressionOutOfOrder);
    }
}
