using System;
using System.Threading.Tasks;
using EventSourcingTests.FetchForWriting;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Services;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: the natural key of a stream is the same for both versions, and the document it leads to is not
/// </summary>
public class fetching_by_natural_key_with_two_versions: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    [Fact]
    public async Task each_session_gets_the_document_of_its_own_version()
    {
        StoreOptions(opts => opts.Projections.Add(new CouponProjection("release 1", 1, null), ProjectionLifecycle.Async));
        await Append(_stream, new CouponIssued("ABC"), new CouponUsed());
        await CatchUp();

        NextRelease(opts => opts.Projections.Add(new CouponProjection("release 2", 2, 1), ProjectionLifecycle.Async));
        await CatchUp();

        (await fetch()).ShouldBe("release 1");
        (await fetch(ProjectionVersionSelector.New("Coupon"))).ShouldBe("release 2");

        // Only the documents are built again. The keys are the ones the prior version uses too
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync("Coupon", default);
        }

        (await fetch()).ShouldBe("release 1");
        (await fetch(ProjectionVersionSelector.New("Coupon"))).ShouldBe("release 2");
    }

    // The cache is about an aggregate, and doesn't know which version of the projection made it
    [Fact]
    public async Task the_write_cache_is_only_for_the_version_that_is_served()
    {
        var cache = new MartenTestAggregateWriteCache();

        void cached(StoreOptions opts, CouponProjection projection)
        {
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
            opts.Events.AggregateWriteCaching.Cache = cache;
            opts.Events.CacheAggregatesForWriting<Coupon>();
        }

        StoreOptions(opts => cached(opts, new CouponProjection("release 1", 1, null)));
        await Append(_stream, new CouponIssued("ABC"));
        await CatchUp();
        NextRelease(opts => cached(opts, new CouponProjection("release 2", 2, 1)));
        await CatchUp();

        // Puts the coupon of release 1 in the cache
        await using (var session = theStore.LightweightSession())
        {
            (await session.Events.FetchForWriting<Coupon, CouponCode>(new CouponCode("ABC"))).AppendOne(new CouponUsed());
            await session.SaveChangesAsync();
        }

        await CatchUp();

        // The code of release 2 writes the documents of both versions by now, so only the cache can tell
        var hits = cache.Hits;
        await fetch(ProjectionVersionSelector.New("Coupon"));
        cache.Hits.ShouldBe(hits);
        await fetch();
        cache.Hits.ShouldBeGreaterThan(hits);
    }

    private async Task<string> fetch(params ProjectionVersionSelector[] versions)
    {
        await using var session = theStore.LightweightSession(Reading(versions));
        var single = await session.Events.FetchForWriting<Coupon, CouponCode>(new CouponCode("ABC"));
        var latest = await session.Events.FetchLatest<Coupon, CouponCode>(new CouponCode("ABC"));

        var batch = session.CreateBatchQuery();
        var batched = batch.Events.FetchForWriting<Coupon>(_stream);
        await batch.Execute();

        latest.WrittenBy.ShouldBe(single.Aggregate.WrittenBy);
        (await batched).Aggregate.WrittenBy.ShouldBe(single.Aggregate.WrittenBy);
        single.Aggregate.Uses.ShouldBe(1);
        return single.Aggregate.WrittenBy;
    }
}

public record CouponCode(string Value);

public record CouponIssued(string Code);

public record CouponUsed;

public class Coupon
{
    public Guid Id { get; set; }

    [NaturalKey]
    public CouponCode Code { get; set; }

    public int Uses { get; set; }
    public string WrittenBy { get; set; }

    [NaturalKeySource]
    public static CouponCode KeyOf(CouponIssued e) => new(e.Code);
}

public partial class CouponProjection: SingleStreamProjection<Coupon, Guid>
{
    private readonly string _release;

    public CouponProjection(string release, uint version, uint? prior)
    {
        _release = release;
        Name = "Coupon";
        Version = version;
        if (prior.HasValue) KeepPriorVersion(prior.Value);
    }

    public override Coupon Evolve(Coupon snapshot, Guid id, IEvent e)
    {
        snapshot ??= new Coupon { Id = id };
        if (e.Data is CouponIssued issued) snapshot.Code = new CouponCode(issued.Code);
        if (e.Data is CouponUsed) snapshot.Uses++;
        snapshot.WrittenBy = _release;
        return snapshot;
    }
}
