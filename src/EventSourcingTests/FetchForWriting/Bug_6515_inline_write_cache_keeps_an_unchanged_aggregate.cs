using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public record Bug6515Opened;

public record Bug6515Counted;

// No Apply method on the aggregate, so an inline projection given only this event stores nothing
public record Bug6515Noted;

public record Bug6515Closed;

public class Bug6515Tally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static Bug6515Tally Create(Bug6515Opened _) => new();

    public void Apply(Bug6515Counted _) => Count++;

    public bool ShouldDelete(Bug6515Closed _) => true;
}

/// <summary>
///     #6515: after a commit, <c>FetchInlinedPlan.AdvanceAfterCommit</c> wrote back the instance the inline projection
///     stored for the stream. When the session's events changed nothing the projection keeps (no <c>Apply</c> for any of
///     them), the projection stored nothing, and Marten dropped the registered entry. Polecat and Fisher keep it. The
///     instance the caller fetched is then the aggregate at the committed version, so it is kept at that version. Only a
///     projection that deleted the aggregate drops it.
/// </summary>
public class Bug_6515_inline_write_cache_keeps_an_unchanged_aggregate: OneOffConfigurationsContext
{
    private readonly MartenTestAggregateWriteCache theCache = new();

    private void useCachedInlineTally(bool identityMapForAggregates)
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<Bug6515Tally>(SnapshotLifecycle.Inline);
            opts.Events.AggregateWriteCaching.Cache = theCache;
            opts.Events.CacheAggregatesForWriting<Bug6515Tally>();
            opts.Events.UseIdentityMapForAggregates = identityMapForAggregates;
        });
    }

    private async Task<Guid> aTallyAsync()
    {
        var streamId = Guid.NewGuid();
        theSession.Events.StartStream<Bug6515Tally>(streamId, new Bug6515Opened(), new Bug6515Counted());
        await theSession.SaveChangesAsync();
        return streamId;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task events_the_projection_ignores_keep_the_fetched_aggregate_at_the_committed_version(
        bool identityMapForAggregates)
    {
        useCachedInlineTally(identityMapForAggregates);
        var streamId = await aTallyAsync();

        Bug6515Tally fetched;
        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Bug6515Tally>(streamId);
            fetched = stream.Aggregate.ShouldNotBeNull();
            stream.AppendMany(new Bug6515Noted(), new Bug6515Noted());
            await session.SaveChangesAsync();
        }

        // The projection stored nothing for the stream, and the instance the caller fetched is kept, at the version the
        // commit landed on
        var entry = theCache.SingleEntry();
        entry.Version.ShouldBe(4);
        entry.Aggregate.ShouldBeSameAs(fetched);

        await using var next = theStore.LightweightSession();
        var again = await next.Events.FetchForWriting<Bug6515Tally>(streamId);

        theCache.Hits.ShouldBe(1);
        again.CurrentVersion.ShouldBe(4);
        again.Aggregate.ShouldNotBeNull().Count.ShouldBe(1);

        // ...and the next round, which the projection does apply, still lands correctly on top of it
        again.AppendOne(new Bug6515Counted());
        await next.SaveChangesAsync();

        theCache.SingleEntry().Version.ShouldBe(5);
        ((Bug6515Tally)theCache.SingleEntry().Aggregate).Count.ShouldBe(2);

        await using var verify = theStore.LightweightSession();
        (await verify.LoadAsync<Bug6515Tally>(streamId)).ShouldNotBeNull().Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_projection_that_deletes_the_aggregate_drops_the_entry(bool identityMapForAggregates)
    {
        useCachedInlineTally(identityMapForAggregates);
        var streamId = await aTallyAsync();

        // Warm the cache, so the delete has an entry to drop
        await using (var warmUp = theStore.LightweightSession())
        {
            var stream = await warmUp.Events.FetchForWriting<Bug6515Tally>(streamId);
            stream.AppendOne(new Bug6515Counted());
            await warmUp.SaveChangesAsync();
        }

        theCache.SingleEntry().Version.ShouldBe(3);

        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Bug6515Tally>(streamId);
            theCache.Hits.ShouldBe(1);
            stream.AppendOne(new Bug6515Closed());
            await session.SaveChangesAsync();
        }

        theCache.Keys.ShouldBeEmpty();

        await using var next = theStore.LightweightSession();
        var again = await next.Events.FetchForWriting<Bug6515Tally>(streamId);
        again.CurrentVersion.ShouldBe(4);
        again.Aggregate.ShouldBeNull();
    }
}
