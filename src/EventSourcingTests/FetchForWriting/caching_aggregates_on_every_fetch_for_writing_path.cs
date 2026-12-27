using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Operations;
using Marten.Metadata;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

/// <summary>
///     #6086: <c>CacheAggregatesForWriting&lt;T&gt;()</c> on the fetches other than the plain
///     <c>FetchForWriting(id)</c>: the expected-version overload (what Wolverine's aggregate handler workflow calls
///     when the command carries a version), the batched fetches and <c>FetchManyForWriting</c>, under all three
///     lifecycles. The rules are the plain fetch's (jasperfx#1050): take the entry on read, fold the newer events
///     onto it, put it back after the session's own commit, and fetch uncached when the stream is archived or behind
///     the cached aggregate.
/// </summary>
/// <remarks>
///     jasperfx#1530: the rules on every path are AggregateWriteCacheCompliance facts now (each hop starting from the hop
///     before, a cache ahead of the stream, a stale entry, the expected version checked against the stream, tenants,
///     archived and tombstoned streams). What stays here is what the shared facts leave out on purpose: how many events
///     each hop replays, the version Marten labels an entry with, and the up-front stream lock under
///     <c>FetchManyForWriting</c>.
/// </remarks>
public class caching_aggregates_on_every_fetch_for_writing_path: OneOffConfigurationsContext
{
    public enum FetchPath
    {
        ExpectedVersion,
        Batched,
        BatchedWithExpectedVersion,
        BatchedExclusive,
        FetchMany
    }

    private readonly MartenTestAggregateWriteCache theCache = new();

    private void configure(ProjectionLifecycle lifecycle, Action<StoreOptions> more = null)
    {
        StoreOptions(opts =>
        {
            switch (lifecycle)
            {
                case ProjectionLifecycle.Inline:
                    opts.Projections.Snapshot<Bug6086Tally>(SnapshotLifecycle.Inline);
                    break;
                case ProjectionLifecycle.Async:
                    opts.Projections.Snapshot<Bug6086Tally>(SnapshotLifecycle.Async);
                    break;
            }

            opts.Events.AggregateWriteCaching.Cache = theCache;
            opts.Events.CacheAggregatesForWriting<Bug6086Tally>();
            opts.OpenTelemetry.TrackFetchForWritingMetrics();
            more?.Invoke(opts);
        });
    }

    private static async Task<IEventStream<Bug6086Tally>> fetch(IDocumentSession session, FetchPath path,
        Guid streamId, long expectedVersion)
    {
        switch (path)
        {
            case FetchPath.ExpectedVersion:
                return await session.Events.FetchForWriting<Bug6086Tally>(streamId, expectedVersion);

            case FetchPath.FetchMany:
                return (await session.Events.FetchManyForWriting<Bug6086Tally>([streamId])).Single();
        }

        var batch = session.CreateBatchQuery();
        var pending = path switch
        {
            FetchPath.Batched => batch.Events.FetchForWriting<Bug6086Tally>(streamId),
            FetchPath.BatchedWithExpectedVersion => batch.Events.FetchForWriting<Bug6086Tally>(streamId, expectedVersion),
            FetchPath.BatchedExclusive => batch.Events.FetchForExclusiveWriting<Bug6086Tally>(streamId),
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };

        await batch.Execute();
        return await pending;
    }

    private async Task<Guid> startStream(int count)
    {
        var streamId = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<Bug6086Tally>(streamId, Enumerable.Range(0, count).Select(_ => new AEvent()).ToArray());
        await session.SaveChangesAsync();
        return streamId;
    }

    private async Task append(Guid streamId, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(streamId, events);
        await session.SaveChangesAsync();
    }

    // A fetch, an append and a commit through the path, which leaves the aggregate in the cache
    private async Task warmUp(FetchPath path, Guid streamId, long version)
    {
        await using var session = theStore.LightweightSession();
        var stream = await fetch(session, path, streamId, version);
        stream.AppendOne(new BEvent());
        await session.SaveChangesAsync();
    }

    public static TheoryData<ProjectionLifecycle, FetchPath> EveryPath()
    {
        var data = new TheoryData<ProjectionLifecycle, FetchPath>();
        foreach (var lifecycle in new[] { ProjectionLifecycle.Live, ProjectionLifecycle.Inline, ProjectionLifecycle.Async })
        {
            foreach (var path in Enum.GetValues<FetchPath>())
            {
                data.Add(lifecycle, path);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task each_hop_of_a_chain_is_served_from_the_cache(ProjectionLifecycle lifecycle, FetchPath path)
    {
        configure(lifecycle);
        var streamId = await startStream(10);

        using var recorder = new EventsReplayedRecorder("marten.fetch_for_writing.events_replayed");

        // Six handlers, one stream, each in its own session and transaction, each appending two events
        for (var hop = 0; hop < 6; hop++)
        {
            await using var session = theStore.LightweightSession();
            var stream = await fetch(session, path, streamId, 10 + 2 * hop);
            stream.Aggregate.ACount.ShouldBe(10 + hop);
            stream.Aggregate.BCount.ShouldBe(hop);
            stream.CurrentVersion.ShouldBe(10 + 2 * hop);

            stream.AppendMany(new AEvent(), new BEvent());
            await session.SaveChangesAsync();
        }

        theCache.Hits.ShouldBe(5);

        long[] replayed;
        lock (recorder.Measurements)
        {
            replayed = recorder.Measurements
                .Where(x => x.AggregateType == typeof(Bug6086Tally).FullNameInCode())
                .Select(x => x.Value)
                .ToArray();
        }

        // The first hop reads the whole stream, and every hop after it only the two events the hop before appended.
        // An Inline aggregate is stored at the stream's version, so it never replays anything: what the cache
        // saves there is the snapshot load, which the next test shows.
        replayed.ShouldBe(lifecycle == ProjectionLifecycle.Inline ? [0, 0, 0, 0, 0, 0] : [10, 2, 2, 2, 2, 2]);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task a_cache_hit_folds_onto_the_cached_aggregate(ProjectionLifecycle lifecycle, FetchPath path)
    {
        configure(lifecycle);
        var streamId = await startStream(3);
        await warmUp(path, streamId, 3);

        // Poison the cached aggregate. Nothing read from the database lands on 100 or more.
        var (_, cachedVersion) = theCache.SingleEntry();
        theCache.Overwrite(theCache.SingleKey(), new Bug6086Tally { Id = streamId, ACount = 100 }, cachedVersion);

        // A Live or Async aggregate is cached at the version it was fetched at, so the warm-up's own event is
        // folded too. An Inline one is cached at the committed version, and has to be exactly at the stream's.
        var expectedACount = 100;
        if (lifecycle != ProjectionLifecycle.Inline)
        {
            await append(streamId, new AEvent(), new AEvent());
            expectedACount = 102;
        }

        await using var session = theStore.LightweightSession();
        var version = lifecycle == ProjectionLifecycle.Inline ? 4 : 6;
        var stream = await fetch(session, path, streamId, version);

        theCache.Hits.ShouldBe(1);
        stream.CurrentVersion.ShouldBe(version);
        stream.Aggregate.ACount.ShouldBe(expectedACount);

        stream.AppendOne(new AEvent());
        await session.SaveChangesAsync();

        var (aggregate, written) = theCache.SingleEntry();
        ((Bug6086Tally)aggregate).ACount.ShouldBe(lifecycle == ProjectionLifecycle.Inline ? expectedACount + 1 : expectedACount);
        written.ShouldBe(lifecycle == ProjectionLifecycle.Inline ? version + 1 : version);
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task fetch_many_from_the_cache_still_queues_the_up_front_lock(ProjectionLifecycle lifecycle)
    {
        var listener = new LockCounter();
        configure(lifecycle, opts => opts.Listeners.Add(listener));

        var one = await startStream(3);
        var two = await startStream(2);
        await warmUp(FetchPath.ExpectedVersion, one, 3);
        await warmUp(FetchPath.ExpectedVersion, two, 2);

        await using var session = theStore.LightweightSession();
        var streams = await session.Events.FetchManyForWriting<Bug6086Tally>([two, one]);

        theCache.Hits.ShouldBe(2);
        streams[0].Aggregate.ACount.ShouldBe(2);
        streams[1].Aggregate.ACount.ShouldBe(3);

        streams[0].AppendOne(new AEvent());
        streams[1].AppendOne(new AEvent());
        await session.SaveChangesAsync();

        // #6083: two streams appended to in one save are locked up front, in a stable order
        listener.Locks.ShouldBe(1);
        listener.LockIsFirst.ShouldBeTrue();
    }

    private class LockCounter: DocumentSessionListenerBase
    {
        public int Locks { get; private set; }
        public bool LockIsFirst { get; private set; }

        public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            var operations = ((Marten.Internal.Sessions.DocumentSessionBase)session).WorkTracker.AllOperations;
            Locks = operations.Count(x => x is LockStreamsForAppend);
            LockIsFirst = operations.Count > 0 && operations[0] is LockStreamsForAppend;
            return Task.CompletedTask;
        }
    }
}

public class Bug6086Tally: IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int ACount { get; set; }
    public int BCount { get; set; }

    public void Apply(AEvent _) => ACount++;
    public void Apply(BEvent _) => BCount++;
}
