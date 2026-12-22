using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Daemon;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public sealed record Bug6302Failed;

public sealed record Bug6302Recovered;

public sealed class Bug6302Probe
{
    public Guid Id { get; set; }
    public string State { get; set; } = "";
    public int Recoveries { get; set; }
}

public sealed class Bug6302ProbeProjection: SingleStreamProjection<Bug6302Probe, Guid>
{
    public Bug6302ProbeProjection()
    {
        IncludeType<Bug6302Failed>();
        IncludeType<Bug6302Recovered>();
    }

    public override Bug6302Probe? Evolve(Bug6302Probe? snapshot, Guid id, IEvent e) =>
        e.Data switch
        {
            Bug6302Failed => throw new InvalidOperationException("fails on purpose"),
            Bug6302Recovered => new Bug6302Probe
            {
                Id = id, State = "recovered", Recoveries = (snapshot?.Recoveries ?? 0) + 1
            },
            _ => snapshot
        };
}

public sealed class Bug6302KeyedProbe
{
    public Guid Id { get; set; }

    [NaturalKey]
    public string? Code { get; set; }

    public int Recoveries { get; set; }

    [NaturalKeySource]
    public void Apply(Bug6302Named e) => Code = e.Code;

    public void Apply(Bug6302Recovered _) => Recoveries++;

    public void Apply(Bug6302Failed _) => throw new InvalidOperationException("fails on purpose");
}

public sealed record Bug6302Named(string Code);

public enum Bug6302Read
{
    FetchForWriting,
    FetchForExclusiveWriting,
    FetchForWritingWithExpectedVersion,
    FetchLatest,
    BatchedFetchForWriting,
    BatchedFetchLatest
}

/// <summary>
///     marten#6302: the Async fetch plan read the events after the snapshot without the <c>is_skipped</c> filter
///     every other read of the event store applies, so FetchForWriting and FetchLatest on an Async aggregate folded
///     an event marked as skipped. A deterministically failing Apply then blocked every later write to the stream,
///     and marking the event skipped did not unblock it.
/// </summary>
public partial class fetch_for_writing_regressions: OneOffConfigurationsContext
{
    private void configure(bool cache = false)
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add<Bug6302ProbeProjection>(ProjectionLifecycle.Async);
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
            if (cache)
            {
                opts.Events.CacheAggregatesForWriting<Bug6302Probe>();
            }
        });
    }

    private async Task catchUp()
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(30));
        await daemon.StopAllAsync();
    }

    private async Task<long> sequenceOf<T>(Guid id)
    {
        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(id);
        return events.Single(x => x.Data is T).Sequence;
    }

    // The steps of the report, through the public API only. Without the rebuild the snapshot stays at version 1
    // below the skipped event, which the fetch then folded. (On master the single-stream rebuild already stores the
    // snapshot at the stream's version 2, so the rebuild alone unblocked it there.)
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6302_async_fetch_leaves_skipped_events_out.the_reported_recovery_recipe_unblocks_fetch_for_writing")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_reported_recovery_recipe_unblocks_fetch_for_writing(bool rebuild)
    {
        configure();

        var id = Guid.NewGuid();
        theSession.Events.StartStream<Bug6302Probe>(id, new Bug6302Recovered());
        await theSession.SaveChangesAsync();

        theSession.Events.Append(id, new Bug6302Failed());
        await theSession.SaveChangesAsync();

        // The daemon skips the failing event and dead letters it
        await catchUp();

        var failed = await sequenceOf<Bug6302Failed>(id);
        await using (var query = theStore.QuerySession())
        {
            (await query.Query<DeadLetterEvent>().Where(x => x.EventSequence == failed).CountAsync())
                .ShouldBe(1);
            (await query.LoadAsync<Bug6302Probe>(id))!.Recoveries.ShouldBe(1);
        }

        await theStore.Storage.Database.MarkEventsAsSkipped([failed]);
        if (rebuild)
        {
            await ((IEventStore)theStore).RebuildSingleStreamAsync(typeof(Bug6302Probe), id, null, default);
        }

        await using var session = theStore.LightweightSession();
        var stream = await session.Events.FetchForWriting<Bug6302Probe>(id);

        stream.Aggregate!.State.ShouldBe("recovered");
        stream.Aggregate.Recoveries.ShouldBe(1);
        stream.CurrentVersion.ShouldBe(2);

        stream.AppendOne(new Bug6302Recovered());
        await session.SaveChangesAsync();
    }

    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6302_async_fetch_leaves_skipped_events_out.an_async_fetch_does_not_fold_a_skipped_event")]
    [InlineData(Bug6302Read.FetchForWriting, false)]
    [InlineData(Bug6302Read.FetchForExclusiveWriting, false)]
    [InlineData(Bug6302Read.FetchForWritingWithExpectedVersion, false)]
    [InlineData(Bug6302Read.FetchLatest, false)]
    [InlineData(Bug6302Read.BatchedFetchForWriting, false)]
    [InlineData(Bug6302Read.BatchedFetchLatest, false)]
    [InlineData(Bug6302Read.FetchForWriting, true)]
    [InlineData(Bug6302Read.BatchedFetchForWriting, true)]
    public async Task an_async_fetch_does_not_fold_a_skipped_event(Bug6302Read read, bool cache)
    {
        configure(cache);

        var id = Guid.NewGuid();
        theSession.Events.StartStream<Bug6302Probe>(id, new Bug6302Recovered());
        await theSession.SaveChangesAsync();

        // The snapshot is at version 1
        await catchUp();

        // Appended through FetchForWriting, so with the cache on the aggregate is owed to the cache at version 1
        // and the next fetch takes the cached path
        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Bug6302Probe>(id);
            stream.AppendMany(new Bug6302Failed(), new Bug6302Recovered());
            await session.SaveChangesAsync();
        }

        await theStore.Storage.Database.MarkEventsAsSkipped([await sequenceOf<Bug6302Failed>(id)]);

        Bug6302Probe? aggregate;
        await using (var session = theStore.LightweightSession())
        {
            switch (read)
            {
                case Bug6302Read.FetchForWriting:
                    aggregate = (await session.Events.FetchForWriting<Bug6302Probe>(id)).Aggregate;
                    break;
                case Bug6302Read.FetchForExclusiveWriting:
                    aggregate = (await session.Events.FetchForExclusiveWriting<Bug6302Probe>(id)).Aggregate;
                    break;
                case Bug6302Read.FetchForWritingWithExpectedVersion:
                    aggregate = (await session.Events.FetchForWriting<Bug6302Probe>(id, 3)).Aggregate;
                    break;
                case Bug6302Read.FetchLatest:
                    aggregate = await session.Events.FetchLatest<Bug6302Probe>(id);
                    break;
                case Bug6302Read.BatchedFetchForWriting:
                {
                    var batch = session.CreateBatchQuery();
                    var fetched = batch.Events.FetchForWriting<Bug6302Probe>(id);
                    await batch.Execute();
                    var stream = await fetched;
                    stream.CurrentVersion.ShouldBe(3);
                    aggregate = stream.Aggregate;
                    break;
                }
                default:
                {
                    var batch = session.CreateBatchQuery();
                    var fetched = batch.Events.FetchLatest<Bug6302Probe>(id);
                    await batch.Execute();
                    aggregate = await fetched;
                    break;
                }
            }
        }

        // Version 2 was skipped, version 3 folded on top of the version 1 snapshot
        aggregate!.Recoveries.ShouldBe(2);
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6302_async_fetch_leaves_skipped_events_out.an_async_fetch_by_natural_key_does_not_fold_a_skipped_event")]
    public async Task an_async_fetch_by_natural_key_does_not_fold_a_skipped_event()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<Bug6302KeyedProbe>(SnapshotLifecycle.Async);
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        });

        var id = Guid.NewGuid();
        theSession.Events.StartStream<Bug6302KeyedProbe>(id, new Bug6302Named("PROBE-6302"), new Bug6302Recovered());
        await theSession.SaveChangesAsync();

        await catchUp();

        theSession.Events.Append(id, new Bug6302Failed(), new Bug6302Recovered());
        await theSession.SaveChangesAsync();

        await theStore.Storage.Database.MarkEventsAsSkipped([await sequenceOf<Bug6302Failed>(id)]);

        await using var session = theStore.LightweightSession();
        var stream = await session.Events.FetchForWriting<Bug6302KeyedProbe, string>("PROBE-6302");
        stream.Aggregate!.Recoveries.ShouldBe(2);

        (await session.Events.FetchLatest<Bug6302KeyedProbe, string>("PROBE-6302"))!.Recoveries.ShouldBe(2);
    }
}
