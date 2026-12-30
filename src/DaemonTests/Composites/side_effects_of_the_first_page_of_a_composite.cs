#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Internal.Sessions;
using Marten.Services;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Composites;

// marten#6538: a composite that starts at 0 beside events goes through them in a replay, which raises no side effects.
// A composite that was already running when the first event arrived, and paused or stopped before it finished a page,
// is not beside old events: it owes the side effects of that page when it starts again.
public class side_effects_of_the_first_page_of_a_composite: DaemonContext
{
    private readonly FirstPageOutbox theOutbox = new();
    private readonly Guid[] theStreams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

    public side_effects_of_the_first_page_of_a_composite(ITestOutputHelper output): base(output)
    {
    }

    private void configure(StoreOptions opts)
    {
        opts.Events.MessageOutbox = theOutbox;
        opts.Projections.Errors.SkipApplyErrors = true;

        // With a cache, what a failed attempt left behind would show
        var projection = new FirstPageTallyProjection();
        projection.Options.CacheLimitPerTenant = 1000;
        opts.Projections.CompositeProjectionFor("FirstPages", x => x.Add(projection));
    }

    private async Task appendAsync(IDocumentStore store, Func<Guid, object>? @event = null)
    {
        await using var session = store.LightweightSession();
        foreach (var stream in theStreams) session.Events.Append(stream, @event?.Invoke(stream) ?? new FirstPageTicked());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // Two documents, so that the daemon blames no event and builds the page again until it gives up
    private void twoDocumentsFail(bool afterSideEffects)
    {
        foreach (var stream in theStreams.Take(2)) FirstPageTallyProjection.Fail(stream, afterSideEffects);
    }

    private void nothingFails()
    {
        foreach (var stream in theStreams) FirstPageTallyProjection.Recover(stream);
    }

    private static Task<ShardState> pauseOf(IProjectionDaemon daemon)
        => daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Paused, "paused", 30.Seconds());

    private async Task shouldBeAsync(IDocumentStore store, int[] ticks, int[] sideEffects)
    {
        await using var query = store.QuerySession();
        var actualTicks = new List<int>();
        var raised = new List<int>();
        foreach (var stream in theStreams)
        {
            actualTicks.Add(
                (await query.LoadAsync<FirstPageTally>(stream, TestContext.Current.CancellationToken))?.Ticks ?? 0);
            raised.Add((await query.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken))
                .Count(x => x.Data is FirstPageNoted));
        }

        var sent = theStreams.Select(theOutbox.CountFor).ToArray();
        _output.WriteLine($"ticks {string.Join(",", actualTicks)}; raised {string.Join(",", raised)}; sent {string.Join(",", sent)}");

        actualTicks.ShouldBe(ticks);
        raised.ShouldBe(sideEffects);
        sent.ShouldBe(sideEffects);
    }

    private Task shouldBeAsync(IDocumentStore store, int ticks, int sideEffects)
        => shouldBeAsync(store, [ticks, ticks, ticks], [sideEffects, sideEffects, sideEffects]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task are_raised_once_when_the_hosted_daemon_starts_the_paused_shard_again(bool afterSideEffects)
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync("first_page", TestContext.Current.CancellationToken);
        }

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = "first_page";
                opts.Projections.HealthCheckPollingTime = 200.Milliseconds();
                opts.Projections.AgentPauseTime = 50.Milliseconds();
                configure(opts);
            }).AddAsyncDaemon(DaemonMode.Solo)).StartAsync(TestContext.Current.CancellationToken);

        var store = host.Services.GetRequiredService<IDocumentStore>();
        var daemon = host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>().DaemonForMainDatabase();
        await daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Started, "started", 30.Seconds());

        // It pauses more than once before the page goes through
        var paused = pauseOf(daemon);
        twoDocumentsFail(afterSideEffects);
        await appendAsync(store);
        await paused;
        await pauseOf(daemon);
        await shouldBeAsync(store, 0, 0);

        nothingFails();
        await store.WaitForNonStaleProjectionDataAsync(30.Seconds());
        await shouldBeAsync(store, 1, 1);

        await appendAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(30.Seconds());
        await shouldBeAsync(store, 2, 2);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private async Task<IProjectionDaemon> pausedOnTheFirstPageAsync(Func<Guid, object>? @event = null)
    {
        StoreOptions(configure, true);
        var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        var paused = pauseOf(daemon);
        twoDocumentsFail(false);
        await appendAsync(theStore, @event);
        await paused;
        nothingFails();
        return daemon;
    }

    [Fact]
    public async Task are_raised_once_when_the_daemon_is_stopped_and_started_again()
    {
        using var daemon = await pausedOnTheFirstPageAsync();
        await daemon.StopAllAsync();

        // Events that arrive while nothing runs are no older than the first start either
        await appendAsync(theStore);

        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await using var query = theStore.QuerySession();
        foreach (var stream in theStreams)
        {
            (await query.LoadAsync<FirstPageTally>(stream, TestContext.Current.CancellationToken))!.Ticks.ShouldBe(2);

            // One page, so one slice of two events per stream
            theOutbox.CountFor(stream).ShouldBe(1);
        }
    }

    // jasperfx#1579: the page is built again without the event that can't be applied
    [Fact]
    public async Task are_raised_once_when_the_page_skips_an_event_after_the_restart()
    {
        using var daemon = await pausedOnTheFirstPageAsync(stream =>
            stream == theStreams[2] ? new FirstPagePoisoned() : new FirstPageTicked());

        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await shouldBeAsync(theStore, [1, 1, 0], [1, 1, 0]);
    }

    [Fact]
    public async Task are_not_raised_when_the_paused_composite_is_rebuilt_instead()
    {
        using var daemon = await pausedOnTheFirstPageAsync();

        await daemon.RebuildProjectionAsync("FirstPages", 30.Seconds(), TestContext.Current.CancellationToken);
        await shouldBeAsync(theStore, 1, 0);

        await daemon.StartAllAsync();
        await appendAsync(theStore);
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await shouldBeAsync(theStore, 2, 1);
    }

    // As before marten#6538: the replay of what was there already is silent, also in its second attempt
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task are_not_raised_for_events_that_are_older_than_the_composite(bool pauses)
    {
        StoreOptions(configure, true);
        await appendAsync(theStore);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        if (pauses)
        {
            var paused = pauseOf(daemon);
            twoDocumentsFail(false);
            await daemon.StartAllAsync();
            await paused;
            nothingFails();
        }

        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await shouldBeAsync(theStore, 1, 0);

        await appendAsync(theStore);
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await shouldBeAsync(theStore, 2, 1);
    }
}

public record FirstPageTicked;

public record FirstPagePoisoned;

public record FirstPageNoted;

public record FirstPageTallied(Guid Id);

public class FirstPageTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
}

public partial class FirstPageTallyProjection: SingleStreamProjection<FirstPageTally, Guid>
{
    // The value: whether the failure comes after the side effects were raised
    private static readonly ConcurrentDictionary<Guid, bool> _failing = new();

    public FirstPageTallyProjection() => Name = "FirstPageTally";

    public static void Fail(Guid stream, bool afterSideEffects) => _failing[stream] = afterSideEffects;

    public static void Recover(Guid stream) => _failing.TryRemove(stream, out _);

    private static void visit(Guid stream, bool afterSideEffects)
    {
        if (_failing.TryGetValue(stream, out var after) && after == afterSideEffects)
        {
            throw new NpgsqlException("The connection pool has been exhausted", new TimeoutException());
        }
    }

    public void Apply(FirstPageTally tally, IEvent<FirstPageTicked> e)
    {
        visit(e.StreamId, false);
        tally.Ticks++;
    }

    public void Apply(FirstPageTally tally, FirstPagePoisoned _)
        => throw new InvalidOperationException("This event cannot be applied");

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<FirstPageTally> slice)
    {
        if (slice.Snapshot != null && slice.Events().Any(x => x.Data is FirstPageTicked))
        {
            slice.AppendEvent(new FirstPageNoted());
            slice.PublishMessage(new FirstPageTallied(slice.Snapshot.Id));
            visit(slice.Snapshot.Id, true);
        }

        return new ValueTask();
    }
}

// Counts what a commit let go. A batch that was thrown away sent nothing.
public class FirstPageOutbox: IMessageOutbox
{
    private readonly ConcurrentQueue<FirstPageTallied> _sent = new();

    public int CountFor(Guid stream) => _sent.Count(x => x.Id == stream);

    public ValueTask<IMessageBatch> CreateBatch(DocumentSessionBase session) => new(new Batch(this));

    private class Batch(FirstPageOutbox parent): IMessageBatch
    {
        private readonly ConcurrentQueue<FirstPageTallied> _messages = new();

        public ValueTask PublishAsync<T>(T message, string tenantId)
        {
            if (message is FirstPageTallied tallied) _messages.Enqueue(tallied);
            return new ValueTask();
        }

        public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
            => Task.CompletedTask;

        public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            foreach (var message in _messages) parent._sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}
