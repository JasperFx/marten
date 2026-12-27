using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public record Bug6467Bumped;

public class Bug6467Counter
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Count { get; set; }

    public void Apply(Bug6467Bumped _) => Count++;
}

/// <summary>
///     #6467: with <c>CacheAggregatesForWriting&lt;T&gt;()</c> on a live aggregate, the commit handed the session's own
///     instance to the aggregate write cache while the session kept it in its identity map. A <c>FetchLatest</c> in the
///     same session folded the stream's events onto that instance, so the cached aggregate counted them twice and the
///     next <c>FetchForWriting</c> handed a command handler wrong state. The session now gives up its handle on publish.
/// </summary>
public class Bug_6467_write_cache_after_publish: OneOffConfigurationsContext
{
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Async)]
    [InlineData(ProjectionLifecycle.Inline)]
    public async Task fetch_latest_after_the_save_does_not_double_count_the_cached_aggregate(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts =>
        {
            switch (lifecycle)
            {
                case ProjectionLifecycle.Live:
                    opts.Projections.LiveStreamAggregation<Bug6467Counter>();
                    break;
                case ProjectionLifecycle.Inline:
                    opts.Projections.Snapshot<Bug6467Counter>(SnapshotLifecycle.Inline);
                    break;
                default:
                    opts.Projections.Snapshot<Bug6467Counter>(SnapshotLifecycle.Async);
                    break;
            }

            opts.Events.CacheAggregatesForWriting<Bug6467Counter>();
        });

        var id = Guid.NewGuid();
        await using (var setup = theStore.LightweightSession())
        {
            setup.Events.StartStream<Bug6467Counter>(id, new Bug6467Bumped(), new Bug6467Bumped());
            await setup.SaveChangesAsync();
        }

        await using var session = theStore.LightweightSession();

        await session.Events.WriteToAggregate<Bug6467Counter>(id, stream => stream.AppendOne(new Bug6467Bumped()));

        var latest = await session.Events.FetchLatest<Bug6467Counter>(id);
        latest.ShouldNotBeNull().Count.ShouldBe(3);

        // Read what the handler is given inside the handler: under Inline the commit's projection applies the new
        // event to that very instance, so after the save it is at version 4 by design
        int? givenVersion = null;
        int? givenCount = null;
        await session.Events.WriteToAggregate<Bug6467Counter>(id, stream =>
        {
            var given = stream.Aggregate.ShouldNotBeNull();
            givenVersion = given.Version;
            givenCount = given.Count;
            stream.AppendOne(new Bug6467Bumped());
        });

        givenVersion.ShouldBe(3);
        givenCount.ShouldBe(3);

        // and a later session sees the stored state
        await using var next = theStore.LightweightSession();
        var stream = await next.Events.FetchForWriting<Bug6467Counter>(id);
        stream.Aggregate.ShouldNotBeNull().Count.ShouldBe(4);
    }
}
