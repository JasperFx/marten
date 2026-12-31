#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

// marten#6551: a composite that is new in a store with old events replays them without side effects. Its first start
// stores up to which event that holds, so that a pause, a restart of the process or another node taking over neither
// raises side effects for old events nor loses those of the events that came after.
public class a_new_composite_beside_old_events: DaemonContext
{
    private readonly FirstPageOutbox theOutbox = new();
    private readonly Guid[] theStreams = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();

    public a_new_composite_beside_old_events(ITestOutputHelper output): base(output)
    {
    }

    private void configure(StoreOptions opts)
    {
        opts.Events.MessageOutbox = theOutbox;
        opts.Projections.CompositeProjectionFor("FirstPages", x =>
        {
            // Six streams with one event each are two pages
            x.Options.BatchSize = 3;
            x.Add(new FirstPageTallyProjection());
        });
    }

    // Another process or node on the same database
    private DocumentStore anotherNode() => SeparateStore(configure);

    private async Task appendAsync(IDocumentStore store)
    {
        foreach (var stream in theStreams)
        {
            await using var session = store.LightweightSession();
            session.Events.Append(stream, new FirstPageTicked());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
    }

    // Two documents, so that no event is blamed and the page pauses the shard
    private void theSecondPageFails()
    {
        FirstPageTallyProjection.Fail(theStreams[3], false);
        FirstPageTallyProjection.Fail(theStreams[4], false);
    }

    private void theFirstPageFails()
    {
        FirstPageTallyProjection.Fail(theStreams[0], false);
        FirstPageTallyProjection.Fail(theStreams[1], false);
    }

    private void nothingFails()
    {
        foreach (var stream in theStreams) FirstPageTallyProjection.Recover(stream);
    }

    private static Task<ShardState> pauseOf(IProjectionDaemon daemon)
        => daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Paused, "paused", 30.Seconds());

    private async Task shouldBeAsync(IDocumentStore store, int ticks, int sideEffects)
    {
        await using var query = store.QuerySession();
        foreach (var stream in theStreams)
        {
            ((await query.LoadAsync<FirstPageTally>(stream, TestContext.Current.CancellationToken))?.Ticks ?? 0)
                .ShouldBe(ticks);
        }

        var sent = theStreams.Select(theOutbox.CountFor).ToArray();
        _output.WriteLine($"sent {string.Join(",", sent)}");
        sent.ShouldAllBe(x => x == sideEffects);
    }

    private async Task<IProjectionDaemon> pausedOnTheSecondPageOfTheReplayAsync()
    {
        StoreOptions(configure, true);
        await appendAsync(theStore);

        var daemon = await theStore.BuildProjectionDaemonAsync();
        var paused = pauseOf(daemon);
        theSecondPageFails();
        await daemon.StartAllAsync();
        await paused;
        nothingFails();
        return daemon;
    }

    [Fact]
    public async Task the_rest_of_the_old_events_raise_nothing_when_the_paused_replay_starts_again()
    {
        using var daemon = await pausedOnTheSecondPageOfTheReplayAsync();

        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await shouldBeAsync(theStore, 1, 0);

        // And the events after them raise theirs
        await appendAsync(theStore);
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
        await shouldBeAsync(theStore, 2, 1);
    }

    [Fact]
    public async Task the_rest_of_the_old_events_raise_nothing_when_another_node_takes_over()
    {
        using (var paused = await pausedOnTheSecondPageOfTheReplayAsync())
        {
            await paused.StopAllAsync();
        }

        // Events that came while nothing ran are no older than the composite
        await appendAsync(theStore);

        var node = anotherNode();
        using var daemon = await node.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await shouldBeAsync(node, 2, 1);
    }

    [Fact]
    public async Task the_first_page_raises_its_side_effects_after_a_restart_of_the_process()
    {
        StoreOptions(configure, true);
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            var paused = pauseOf(daemon);
            theFirstPageFails();
            await appendAsync(theStore);
            await paused;
            await daemon.StopAllAsync();
        }

        theStore.Dispose();
        nothingFails();

        var restarted = anotherNode();
        using var again = await restarted.BuildProjectionDaemonAsync();
        await again.StartAllAsync();
        await again.WaitForNonStaleData(30.Seconds());
        await again.StopAllAsync();

        await shouldBeAsync(restarted, 1, 1);
    }

    [Fact]
    public async Task the_mark_is_cleared_once_the_composite_is_past_it()
    {
        StoreOptions(configure, true);
        await appendAsync(theStore);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        // EventRangeMarks.SilentReplayKey
        const string key = "silent-replay:FirstPages:All";
        var database = (IEventDatabase)theStore.Storage.Database;
        long? mark = 0;
        for (var i = 0; i < 50 && mark != null; i++)
        {
            mark = await database.FetchEventRangeMarkAsync(key, null, TestContext.Current.CancellationToken);
            if (mark != null) await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        mark.ShouldBeNull();
        await daemon.StopAllAsync();
        await shouldBeAsync(theStore, 1, 0);
    }
}
