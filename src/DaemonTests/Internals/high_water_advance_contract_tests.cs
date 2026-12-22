#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon.HighWater;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Internals;

/// <summary>
///     #5738 / jasperfx#1031: the store-agnostic <see cref="IEventStore.PreviewHighWaterAdvanceAsync" /> and
///     <see cref="IEventStore.AdvanceHighWaterMarkToLatestAsync" />, reached through <see cref="IEventStore" />
///     the way CritterWatch reaches them, on a database that keeps one store-global mark.
/// </summary>
public class high_water_advance_contract_tests: OneOffConfigurationsContext
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IEventStore eventStore => theStore;

    private async Task<IEventDatabase> databaseAsync() => (await eventStore.AllDatabases()).Single();

    /// <summary>
    ///     Three appends with the middle one removed, so one sequence number between them has no committed
    ///     event, and the stored mark set to the first append.
    /// </summary>
    private async Task<(long Floor, long Max)> appendWithAHoleAsync()
    {
        var before = await startStreamAsync("Before");
        var hole = await startStreamAsync("Rolled back");
        await startStreamAsync("After");
        await executeAsync($"delete from {SchemaName}.mt_events where stream_id = '{hole}'");

        var floor = await seqIdOfAsync(before);
        await executeAsync(
            $"insert into {SchemaName}.mt_event_progression (name, last_seq_id) values ('HighWaterMark', {floor})");

        return (floor, await maxSeqIdAsync());
    }

    // The preview, the advance, a stale expectation, a mark at the ceiling, no events and a named tenant moved to the
    // shared HighWaterAdvanceCompliance (jasperfx#1470). This fact stays because it also pins the missing and skipped
    // counts from zero on a fresh store, which the shared copy leaves out.
    [Fact]
    public async Task a_mark_never_stored_counts_as_zero_and_the_advance_writes_its_first_row()
    {
        await startStreamAsync("One");
        await startStreamAsync("Two");
        var database = await databaseAsync();

        var preview = (await eventStore.PreviewHighWaterAdvanceAsync(database, null, Token)).Single();
        preview.CurrentMark.ShouldBe(0);
        preview.MissingSequenceCount.ShouldBe(0);
        (await readMarkAsync("HighWaterMark")).ShouldBeNull();

        var advance = (await eventStore.AdvanceHighWaterMarkToLatestAsync(database, null, 0, Token)).Single();

        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.Advanced);
        advance.PreviousMark.ShouldBe(0);
        advance.NewMark.ShouldBe(await maxSeqIdAsync());
        advance.SkippedSequenceCount.ShouldBe(0);
        (await readMarkAsync("HighWaterMark")).ShouldBe(await maxSeqIdAsync());
    }

    [Fact]
    public async Task the_advanced_overload_still_advances_the_database_mark()
    {
        var (_, max) = await appendWithAHoleAsync();

        await theStore.Advanced.AdvanceHighWaterMarkToLatestAsync(Token);

        (await readMarkAsync("HighWaterMark")).ShouldBe(max);
    }

    private async Task<Guid> startStreamAsync(string name)
    {
        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(id, new HighWaterAdvanceStarted(name));
        await session.SaveChangesAsync(Token);
        return id;
    }

    private async Task<long> seqIdOfAsync(Guid streamId)
    {
        await using var conn = await openAsync();
        await using var cmd = conn.CreateCommand($"select max(seq_id) from {SchemaName}.mt_events where stream_id = :id");
        cmd.Parameters.AddWithValue("id", streamId);
        return (long)(await cmd.ExecuteScalarAsync(Token))!;
    }

    private async Task<long> maxSeqIdAsync()
    {
        await using var conn = await openAsync();
        return (long)(await conn.CreateCommand($"select max(seq_id) from {SchemaName}.mt_events")
            .ExecuteScalarAsync(Token))!;
    }

    private async Task<long?> readMarkAsync(string name)
    {
        await using var conn = await openAsync();
        await using var cmd =
            conn.CreateCommand($"select last_seq_id from {SchemaName}.mt_event_progression where name = :name");
        cmd.Parameters.AddWithValue("name", name);
        return await cmd.ExecuteScalarAsync(Token) as long?;
    }

    private async Task executeAsync(string sql)
    {
        await using var conn = await openAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(Token);
    }

    private async Task<NpgsqlConnection> openAsync()
    {
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), Token);
        var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Token);
        return conn;
    }
}

public record HighWaterAdvanceStarted(string Name);
