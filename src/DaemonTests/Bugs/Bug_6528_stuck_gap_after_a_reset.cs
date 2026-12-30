using System;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.HighWater;
using Marten.Services;
using Marten.Storage;
using Marten.Testing;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Bugs;

/// <summary>
/// #6528: deleting all event data restarts the event sequence at 1, so a store can be stuck at the same mark again,
/// over a different gap. A detector that did not poll in between (the standby node of a HotCold pair) must not give
/// that gap the clock and the transaction fence of the one it saw before the reset.
/// </summary>
public class Bug_6528_stuck_gap_after_a_reset: DaemonContext
{
    public Bug_6528_stuck_gap_after_a_reset(ITestOutputHelper output): base(output)
    {
    }

    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    public async Task a_live_gap_at_the_mark_of_a_gap_from_before_the_reset_is_held(int mark)
    {
        StoreOptions(opts => opts.Projections.StaleSequenceThreshold = 500.Milliseconds());
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), TestContext.Current.CancellationToken);

        var detector = buildDetector();

        await using (await stuckAtAsync(mark))
        {
            (await detector.Detect(CancellationToken.None)).CurrentMark.ShouldBe(mark);
        }

        await Task.Delay(700.Milliseconds(), TestContext.Current.CancellationToken);
        await theStore.Advanced.Clean.DeleteAllEventDataAsync(TestContext.Current.CancellationToken);

        await using var open = await stuckAtAsync(mark);

        var held = await detector.DetectInSafeZone(CancellationToken.None);
        held.LastMark.ShouldBe(mark);
        held.CurrentMark.ShouldBe(mark, "an append that is still open can fill the gap");

        // However old it gets
        await Task.Delay(700.Milliseconds(), TestContext.Current.CancellationToken);
        (await detector.DetectInSafeZone(CancellationToken.None)).CurrentMark.ShouldBe(mark);

        // And a dead gap is still skipped as soon as nothing can fill it
        await open.DisposeAsync();
        (await detector.DetectInSafeZone(CancellationToken.None)).CurrentMark.ShouldBe(mark + 2);
    }

    // The mark is at `mark`, the sequence number above it belongs to the open append that is returned, and the one
    // after that is committed
    private async Task<NpgsqlConnection> stuckAtAsync(int mark)
    {
        if (mark > 0)
        {
            await using var session = theStore.LightweightSession();
            for (var i = 0; i < mark; i++) session.Events.StartStream(Guid.NewGuid(), new Bug6528ResetEvent(i));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            await buildDetector().MarkHighWaterMarkInDatabaseAsync(mark, TestContext.Current.CancellationToken);
        }

        var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var session = theStore.LightweightSession(SessionOptions.ForTransaction(tx)))
        {
            session.Events.StartStream(Guid.NewGuid(), new Bug6528ResetEvent(100));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new Bug6528ResetEvent(200));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return conn;
    }

    private HighWaterDetector buildDetector() => new(
        (MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events, NullLogger.Instance);
}

public record Bug6528ResetEvent(int Number);
