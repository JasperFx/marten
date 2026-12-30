using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Internal.Sessions;
using Marten.Services;
using Shouldly;
using Xunit;

namespace DaemonTests;

// jasperfx#1579: the daemon skips a failing event by building its page again without it. What the failed build left
// behind, in the projection's aggregate cache or in the batch the members of a composite share, must not reach the
// other streams of the page.
public class skipping_a_failing_event_applies_the_others_once: DaemonContext
{
    private readonly CommittedMessages theMessages = new();
    private readonly Guid[] theStreams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

    public skipping_a_failing_event_applies_the_others_once(ITestOutputHelper output): base(output)
    {
    }

    // A page that every stream commits, then one in which the first stream's event fails
    private async Task skipOneEventAsync(bool composite, int? cacheLimit, bool untouchedDefaults = false)
    {
        StoreOptions(opts =>
        {
            if (!untouchedDefaults) opts.Projections.Errors.SkipApplyErrors = true;
            opts.Events.MessageOutbox = theMessages;

            var projection = new SkipTallyProjection();
            if (cacheLimit.HasValue) projection.Options.CacheLimitPerTenant = cacheLimit.Value;

            if (composite)
            {
                opts.Projections.CompositeProjectionFor("SkipTallies", x => x.Add(projection));
            }
            else
            {
                opts.Projections.Add(projection, ProjectionLifecycle.Async);
            }
        }, true);

        // Started before there are events: a composite that starts with some replays them with its side effects off
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await appendAsync(daemon, _ => new SkipTicked());
        await appendAsync(daemon, stream => stream == theStreams[0] ? new SkipPoisoned() : new SkipTicked());
        await daemon.StopAllAsync();
    }

    private async Task appendAsync(JasperFx.Events.Daemon.IProjectionDaemon daemon, Func<Guid, object> @event)
    {
        await using var session = theStore.LightweightSession();
        foreach (var stream in theStreams) session.Events.Append(stream, @event(stream));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        await daemon.WaitForNonStaleData(30.Seconds());
    }

    // Neither the error options nor the cache are set: Marten 9 skips a failing event by itself
    [Fact]
    public async Task a_composite_with_untouched_defaults()
    {
        await skipOneEventAsync(true, null, true);

        await using var query = theStore.QuerySession();
        var ticks = new List<int>();
        var raised = new List<int>();
        foreach (var stream in theStreams)
        {
            ticks.Add((await query.LoadAsync<SkipTally>(stream, TestContext.Current.CancellationToken))!.Ticks);
            raised.Add((await query.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken))
                .Count(x => x.Data is SkipNoted));
        }

        var published = theMessages.All().OfType<SkipTallied>().ToArray();
        var sent = theStreams.Select(stream => published.Count(x => x.Id == stream)).ToArray();

        TestContext.Current.TestOutputHelper!.WriteLine($"ticks {string.Join(",", ticks)}; raised {string.Join(",", raised)}; sent {string.Join(",", sent)}");
        ticks.ShouldBe([1, 2, 2]);
        raised.ShouldBe([1, 2, 2]);
        sent.ShouldBe([1, 2, 2]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 0)]
    [InlineData(true, 1000)]
    public async Task events(bool composite, int cacheLimit)
    {
        await skipOneEventAsync(composite, cacheLimit);

        await using var query = theStore.QuerySession();
        var ticks = new List<int>();
        foreach (var stream in theStreams)
        {
            ticks.Add((await query.LoadAsync<SkipTally>(stream, TestContext.Current.CancellationToken))!.Ticks);
        }

        ticks.ShouldBe([1, 2, 2]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 0)]
    [InlineData(true, 1000)]
    public async Task raised_events(bool composite, int cacheLimit)
    {
        await skipOneEventAsync(composite, cacheLimit);

        await using var query = theStore.QuerySession();
        var raised = new List<int>();
        foreach (var stream in theStreams)
        {
            var events = await query.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken);
            raised.Add(events.Count(x => x.Data is SkipNoted));
        }

        raised.ShouldBe([1, 2, 2]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 0)]
    [InlineData(true, 1000)]
    public async Task published_messages(bool composite, int cacheLimit)
    {
        await skipOneEventAsync(composite, cacheLimit);

        var published = theMessages.All().OfType<SkipTallied>().ToArray();
        theStreams.Select(stream => published.Count(x => x.Id == stream)).ShouldBe([1, 2, 2]);
    }
}

public record SkipTicked;

public record SkipPoisoned;

public record SkipNoted;

public record SkipTallied(Guid Id);

public class SkipTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
}

public partial class SkipTallyProjection: SingleStreamProjection<SkipTally, Guid>
{
    public SkipTallyProjection() => Name = "SkipTally";

    public void Apply(SkipTally tally, SkipTicked _) => tally.Ticks++;

    public void Apply(SkipTally tally, SkipPoisoned _)
        => throw new InvalidOperationException("This event cannot be applied");

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<SkipTally> slice)
    {
        if (slice.Snapshot != null && slice.Events().Any(x => x.Data is SkipTicked))
        {
            slice.AppendEvent(new SkipNoted());
            slice.PublishMessage(new SkipTallied(slice.Snapshot.Id));
        }

        return new ValueTask();
    }
}

// Only what a commit let go: a batch that was thrown away never sent anything
public class CommittedMessages: IMessageOutbox
{
    private readonly List<object> _committed = new();

    public IReadOnlyList<object> All()
    {
        lock (_committed) return _committed.ToList();
    }

    public ValueTask<IMessageBatch> CreateBatch(DocumentSessionBase session) => new(new Batch(this));

    private class Batch(CommittedMessages parent): IMessageBatch
    {
        private readonly List<object> _messages = new();

        public ValueTask PublishAsync<T>(T message, string tenantId)
        {
            lock (_messages) _messages.Add(message!);
            return new ValueTask();
        }

        public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
            => Task.CompletedTask;

        public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            lock (_messages)
            {
                lock (parent._committed) parent._committed.AddRange(_messages);
            }

            return Task.CompletedTask;
        }
    }
}
