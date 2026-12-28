using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public record CounterStarted;

public record CounterBumped;

public class MutableCounter
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static MutableCounter Create(CounterStarted _) => new();

    public void Apply(CounterBumped _) => Count++;
}

public record ImmutableCounter(Guid Id, int Count)
{
    public static ImmutableCounter Create(IEvent<CounterStarted> e) => new(e.StreamId, 0);

    public ImmutableCounter Apply(CounterBumped _) => this with { Count = Count + 1 };
}

public static class ReadingAfterFetchForWritingCases
{
    public static TheoryData<ProjectionLifecycle, bool> DirtyTracked => new()
    {
        { ProjectionLifecycle.Live, true },
        { ProjectionLifecycle.Inline, true },
        { ProjectionLifecycle.Async, true },
        { ProjectionLifecycle.Live, false },
        { ProjectionLifecycle.Inline, false },
        { ProjectionLifecycle.Async, false },
    };
}

public class reading_after_fetch_for_writing_a_mutable_aggregate()
    : reading_after_fetch_for_writing_in_the_same_session<MutableCounter>(x => x.Count);

public class reading_after_fetch_for_writing_an_immutable_aggregate()
    : reading_after_fetch_for_writing_in_the_same_session<ImmutableCounter>(x => x.Count);

// marten#6507: FetchLatestCompliance holds the rest of what this class did, on lightweight and identity sessions. This
// stays for #6106 on a dirty-tracked session, which no shared fact opens.
public abstract class reading_after_fetch_for_writing_in_the_same_session<T>(Func<T, int> countOf)
    : OneOffConfigurationsContext where T : class
{
    // #6106: on an IdentitySession with UseIdentityMapForAggregates off, FetchForWriting put the Inline snapshot
    // in the session's identity map, the commit's projection wrote the new snapshot without touching that entry,
    // and every FetchLatest after the commit answered the snapshot from before it.
    [Theory]
    [MemberData(nameof(ReadingAfterFetchForWritingCases.DirtyTracked), MemberType = typeof(ReadingAfterFetchForWritingCases))]
    public async Task fetch_latest_after_the_commit_returns_the_committed_aggregate(ProjectionLifecycle lifecycle,
        bool useIdentityMap)
    {
        var streamId = await startCountedOnce(lifecycle, useIdentityMap);

        await using var session = theStore.OpenSession(new SessionOptions { Tracking = DocumentTracking.DirtyTracking });
        var stream = await session.Events.FetchForWriting<T>(streamId);
        stream.AppendOne(new CounterBumped());
        await session.SaveChangesAsync();

        countOf((await session.Events.FetchLatest<T>(streamId))!).ShouldBe(2);
        countOf((await session.Events.FetchLatest<T>(streamId))!).ShouldBe(2);
    }

    private async Task<Guid> startCountedOnce(ProjectionLifecycle lifecycle, bool useIdentityMap)
    {
        StoreOptions(opts =>
        {
            opts.Events.UseIdentityMapForAggregates = useIdentityMap;

            switch (lifecycle)
            {
                case ProjectionLifecycle.Live:
                    opts.Projections.LiveStreamAggregation<T>();
                    break;
                case ProjectionLifecycle.Inline:
                    opts.Projections.Snapshot<T>(SnapshotLifecycle.Inline);
                    break;
                case ProjectionLifecycle.Async:
                    opts.Projections.Snapshot<T>(SnapshotLifecycle.Async);
                    break;
            }
        });

        var streamId = Guid.NewGuid();
        theSession.Events.StartStream<T>(streamId, new CounterStarted(), new CounterBumped());
        await theSession.SaveChangesAsync();

        return streamId;
    }
}
