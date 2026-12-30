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
using Marten.Events.Aggregation;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests;

// jasperfx#1579: when several documents of a page fail at once and no event is at fault, the daemon builds the page
// again, a limited number of times. Nothing the failed build left behind may be applied, raised or sent twice.
public class building_a_page_again_after_transient_failures: DaemonContext
{
    private readonly CommittedMessages theMessages = new();
    private readonly Guid[] theStreams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

    public building_a_page_again_after_transient_failures(ITestOutputHelper output): base(output)
    {
    }

    private void configure(bool composite, int cacheLimit = 0) => StoreOptions(opts =>
    {
        opts.Events.MessageOutbox = theMessages;

        var projection = new FlakyTallyProjection();
        projection.Options.CacheLimitPerTenant = cacheLimit;

        if (composite)
        {
            opts.Projections.CompositeProjectionFor("FlakyTallies", x => x.Add(projection));
        }
        else
        {
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        }
    }, true);

    private async Task appendAsync(Func<Guid, object> @event)
    {
        await using var session = theStore.LightweightSession();
        foreach (var stream in theStreams) session.Events.Append(stream, @event(stream));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static object tick(Guid _) => new SkipTicked();

    private async Task countsShouldBeAsync(int[] expected)
    {
        await using var query = theStore.QuerySession();
        var ticks = new List<int>();
        var raised = new List<int>();
        foreach (var stream in theStreams)
        {
            ticks.Add((await query.LoadAsync<FlakyTally>(stream, TestContext.Current.CancellationToken))!.Ticks);
            raised.Add((await query.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken))
                .Count(x => x.Data is SkipNoted));
        }

        var published = theMessages.All().OfType<SkipTallied>().ToArray();
        var sent = theStreams.Select(stream => published.Count(x => x.Id == stream)).ToArray();

        ticks.ShouldBe(expected);
        raised.ShouldBe(expected);
        sent.ShouldBe(expected);
    }

    // A first page that commits, so that there is something in the cache, then the page with the failures
    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1000, false)]
    [InlineData(false, 1000, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 1000, false)]
    [InlineData(true, 1000, true)]
    public async Task two_documents_fail_once(bool composite, int cacheLimit, bool afterSideEffects)
    {
        configure(composite, cacheLimit);
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(tick);
        await daemon.WaitForNonStaleData(30.Seconds());

        FlakyTallyProjection.Fail(theStreams[0], 1, afterSideEffects);
        FlakyTallyProjection.Fail(theStreams[1], 1, afterSideEffects);
        await appendAsync(tick);
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await countsShouldBeAsync([2, 2, 2]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 0)]
    [InlineData(true, 1000)]
    public async Task one_document_fails_on_its_event_and_another_one_transiently(bool composite, int cacheLimit)
    {
        configure(composite, cacheLimit);
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(tick);
        await daemon.WaitForNonStaleData(30.Seconds());

        FlakyTallyProjection.Fail(theStreams[1], 1, false);
        await appendAsync(stream => stream == theStreams[0] ? new SkipPoisoned() : new SkipTicked());
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();

        await countsShouldBeAsync([1, 2, 2]);

        // Written in the background
        await using var query = theStore.QuerySession();
        IReadOnlyList<DeadLetterEvent> skipped = [];
        for (var i = 0; i < 50 && skipped.Count == 0; i++)
        {
            skipped = await query.Query<DeadLetterEvent>().ToListAsync(TestContext.Current.CancellationToken);
            if (skipped.Count == 0) await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        skipped.Count.ShouldBe(1);
    }

    // A single failing document pauses the shard at once
    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, 1, 1)]
    [InlineData(false, 2, 6)]
    [InlineData(true, 2, 6)]
    public async Task a_failure_that_stays_pauses_the_shard(bool composite, int failing, int attempts)
    {
        configure(composite);
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        var paused = daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Paused, "paused", 30.Seconds());

        foreach (var stream in theStreams.Take(failing)) FlakyTallyProjection.Fail(stream, int.MaxValue, false);
        await appendAsync(tick);

        (await paused).Failure!.IsTransient.ShouldBeTrue();
        await daemon.StopAllAsync();

        FlakyTallyProjection.FailuresOf(theStreams[0]).ShouldBe(attempts);
        theMessages.All().ShouldBeEmpty();
    }
}

public class FlakyTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
}

public partial class FlakyTallyProjection: SingleStreamProjection<FlakyTally, Guid>
{
    private static readonly ConcurrentDictionary<Guid, Plan> _plans = new();

    public FlakyTallyProjection() => Name = "FlakyTally";

    public static void Fail(Guid stream, int times, bool afterSideEffects)
        => _plans[stream] = new Plan(times, afterSideEffects);

    public static int FailuresOf(Guid stream) => _plans[stream].Failures;

    private static void visit(Guid stream, bool afterSideEffects)
    {
        if (!_plans.TryGetValue(stream, out var plan) || plan.AfterSideEffects != afterSideEffects) return;
        if (plan.Failures >= plan.Times) return;

        Interlocked.Increment(ref plan.Failures);
        throw new NpgsqlException("The connection pool has been exhausted", new TimeoutException());
    }

    public void Apply(FlakyTally tally, IEvent<SkipTicked> e)
    {
        visit(e.StreamId, false);
        tally.Ticks++;
    }

    public void Apply(FlakyTally tally, SkipPoisoned _)
        => throw new InvalidOperationException("This event cannot be applied");

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<FlakyTally> slice)
    {
        if (slice.Snapshot != null && slice.Events().Any(x => x.Data is SkipTicked))
        {
            slice.AppendEvent(new SkipNoted());
            slice.PublishMessage(new SkipTallied(slice.Snapshot.Id));
            visit(slice.Snapshot.Id, true);
        }

        return new ValueTask();
    }

    private class Plan(int times, bool afterSideEffects)
    {
        public readonly int Times = times;
        public readonly bool AfterSideEffects = afterSideEffects;
        public int Failures;
    }
}
