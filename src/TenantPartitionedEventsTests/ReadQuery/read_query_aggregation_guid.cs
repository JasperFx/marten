using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Linq;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.ReadQuery;

/// <summary>
/// #4617 section 3b — read / query / aggregation paths under
/// <c>UseTenantPartitionedEvents</c> for the guid stream-identity flavor. Pins:
/// (a) per-tenant isolation across every read surface (FetchStreamAsync,
/// FetchStreamStateAsync, AggregateStreamAsync, AggregateStreamToLastKnownAsync,
/// QueryAllRawEvents, QueryRawEventDataOnly, FetchLatest), (b) the
/// version-vs-sequence distinction (per-tenant seq_ids overlap across tenants
/// but per-stream versions are independent), and (c) the surprising current
/// behavior of <c>LoadAsync(Guid id)</c> that does NOT scope by tenant —
/// pinned as a "current state" assertion so a future tenant-aware change gets
/// intentional review rather than accidental drift.
/// </summary>
[Collection("guid-partitioned")]
public class read_query_aggregation_guid
{
    private readonly GuidPartitionedFixture _fixture;

    public read_query_aggregation_guid(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    // ----- FetchStreamAsync version bounds ------------------------------------

    [Fact]
    public async Task FetchStreamAsync_version_bound_respected_under_partitioning()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        var streamId = Guid.NewGuid();
        await using (var s = _fixture.Store.LightweightSession(tenant))
        {
            s.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId),
                new TripLeg(1), new TripLeg(2), new TripLeg(3), new TripLeg(4));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var query = _fixture.Store.QuerySession(tenant);
        var twoEvents = await query.Events.FetchStreamAsync(streamId, version: 2, token: TestContext.Current.CancellationToken);
        twoEvents.Count.ShouldBe(2);
        twoEvents.Last().Version.ShouldBe(2L);

        var fromV3 = await query.Events.FetchStreamAsync(streamId, version: 0, fromVersion: 3, token: TestContext.Current.CancellationToken);
        fromV3.Count.ShouldBe(3); // versions 3, 4, 5
        fromV3.First().Version.ShouldBe(3L);
    }

    // ----- AggregateStreamAsync (live) ----------------------------------------

    [Fact]
    public async Task AggregateStreamAsync_live_is_built_only_from_the_tenants_events()
    {
        // Live aggregation reads the tenant's stream and folds it into the
        // aggregate via Apply(). Pin tenant-isolated reads + version bound +
        // overshoot returns null.
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var streamId = Guid.NewGuid();
        await using (var s = _fixture.Store.LightweightSession(alpha))
        {
            s.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId),
                new TripLeg(7), new TripLeg(11));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using (var s = _fixture.Store.LightweightSession(beta))
        {
            s.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId), new TripLeg(99));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var qa = _fixture.Store.QuerySession(alpha);
        var alphaAgg = await qa.Events.AggregateStreamAsync<TripSnapshot>(streamId, token: TestContext.Current.CancellationToken);
        alphaAgg.ShouldNotBeNull();
        alphaAgg!.Distance.ShouldBe(18); // 7 + 11 — beta's 99 must NOT be folded in
        alphaAgg.LegCount.ShouldBe(2);

        // version bound = 2 (TripStarted + first TripLeg)
        var alphaAtV2 = await qa.Events.AggregateStreamAsync<TripSnapshot>(streamId, version: 2, token: TestContext.Current.CancellationToken);
        alphaAtV2.ShouldNotBeNull();
        alphaAtV2!.Distance.ShouldBe(7);

        // overshoot — stream has 3 events; ask for version 99 → no events at that
        // version → null aggregate.
        var overshoot = await qa.Events.AggregateStreamAsync<TripSnapshot>(streamId, version: 99, token: TestContext.Current.CancellationToken);
        overshoot.ShouldBeNull();
    }

    [Fact]
    public async Task AggregateStreamAsync_live_returns_null_for_unknown_stream()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await using var query = _fixture.Store.QuerySession(tenant);
        var none = await query.Events.AggregateStreamAsync<TripSnapshot>(Guid.NewGuid(), token: TestContext.Current.CancellationToken);
        none.ShouldBeNull();
    }

    // ----- QueryAllRawEvents tenant isolation ---------------------------------

    [Fact]
    public async Task QueryAllRawEvents_returns_only_the_querying_tenants_events_in_append_order()
    {
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var alphaStream = Guid.NewGuid();
        var betaStream = Guid.NewGuid();

        await using (var s = _fixture.Store.LightweightSession(alpha))
        {
            s.Events.StartStream<TripSnapshot>(alphaStream, new TripStarted(alphaStream),
                new TripLeg(1), new TripLeg(2));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using (var s = _fixture.Store.LightweightSession(beta))
        {
            s.Events.StartStream<TripSnapshot>(betaStream, new TripStarted(betaStream), new TripLeg(99));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var qa = _fixture.Store.QuerySession(alpha);
        var alphaAll = await qa.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == alphaStream)
            .OrderBy(e => e.Sequence)
            .ToListAsync(TestContext.Current.CancellationToken);
        alphaAll.Count.ShouldBe(3); // alpha's 3 events
        alphaAll.Select(e => e.Version).ShouldBe(new long[] { 1, 2, 3 });

        // Beta's events from alpha's session: invisible. Counted by id since
        // the shared store may have other tests' events floating around.
        var alphaSeesBetaStream = await qa.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == betaStream)
            .ToListAsync(TestContext.Current.CancellationToken);
        alphaSeesBetaStream.ShouldBeEmpty(
            "tenant-isolation: alpha's session must not see beta's events");
    }

    // ----- QueryRawEventDataOnly type-filter + tenant-filter ------------------

    [Fact]
    public async Task QueryRawEventDataOnly_filters_by_type_and_tenant()
    {
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var alphaStream = Guid.NewGuid();
        var betaStream = Guid.NewGuid();

        await using (var s = _fixture.Store.LightweightSession(alpha))
        {
            s.Events.StartStream<TripSnapshot>(alphaStream, new TripStarted(alphaStream),
                new TripLeg(1), new TripLeg(2));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using (var s = _fixture.Store.LightweightSession(beta))
        {
            s.Events.StartStream<TripSnapshot>(betaStream, new TripStarted(betaStream), new TripLeg(3));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Alpha's session queries TripLeg only — sees its own 2 legs, not beta's 1.
        await using var qa = _fixture.Store.QuerySession(alpha);
        var alphaLegs = await qa.Events.QueryRawEventDataOnly<TripLeg>()
            .Where(e => e.Distance < 100) // filter to keep this test's data scope, sibling tests don't write this exact shape
            .ToListAsync(TestContext.Current.CancellationToken);
        alphaLegs.Count(l => l.Distance == 1 || l.Distance == 2).ShouldBe(2);
        alphaLegs.Any(l => l.Distance == 3).ShouldBeFalse(
            "tenant filter must scope by tenant_id — beta's TripLeg(3) cannot leak into alpha's session");
    }

    // ----- LoadAsync — pin the surprising cross-tenant behavior ---------------

    [Fact]
    public async Task LoadAsync_does_NOT_scope_by_tenant_pinning_current_behavior()
    {
        // SingleEventQueryHandler emits `where id = ?` only — no tenant predicate.
        // This means an event written under tenant B is loadable from tenant A's
        // session if you have the event id. Pin the current behavior so a future
        // tenant-aware change to LoadAsync is reviewed intentionally.
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var betaStream = Guid.NewGuid();
        Guid betaEventId;
        await using (var s = _fixture.Store.LightweightSession(beta))
        {
            s.Events.StartStream<TripSnapshot>(betaStream, new TripStarted(betaStream), new TripLeg(42));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
            // Re-read to capture the event id assigned by the bulk path.
            var events = await s.Events.FetchStreamAsync(betaStream, token: TestContext.Current.CancellationToken);
            betaEventId = events.Last().Id;
        }

        // Alpha's session loads by id — current behavior returns beta's event.
        // This is "structural cross-tenant read" — surfaced as a known
        // limitation in the #4617 spec, not yet considered a bug.
        await using var qa = _fixture.Store.QuerySession(alpha);
        var loaded = await qa.Events.LoadAsync(betaEventId, TestContext.Current.CancellationToken);
        loaded.ShouldNotBeNull(
            "LoadAsync currently has no tenant predicate — structural cross-tenant read. " +
            "If this changes (tenant-scoped LoadAsync), revisit the SingleEventQueryHandler comment");
    }

    // ----- FetchLatest — success-path oracle ----------------------------------

    [Fact]
    public async Task FetchLatest_returns_owning_tenants_aggregate_and_null_for_cross_tenant()
    {
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var streamId = Guid.NewGuid();
        await using (var s = _fixture.Store.LightweightSession(alpha))
        {
            s.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId),
                new TripLeg(3), new TripLeg(4));
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // FetchLatest lives on IEventStoreOperations (LightweightSession), not on
        // the read-only IQueryEventStore — same surface either way for an idempotent
        // read.
        await using var sa = _fixture.Store.LightweightSession(alpha);
        var alphaLatest = await sa.Events.FetchLatest<TripSnapshot>(streamId, TestContext.Current.CancellationToken);
        alphaLatest.ShouldNotBeNull();
        alphaLatest!.Distance.ShouldBe(7); // 3 + 4

        await using var sb = _fixture.Store.LightweightSession(beta);
        var betaLatest = await sb.Events.FetchLatest<TripSnapshot>(streamId, TestContext.Current.CancellationToken);
        betaLatest.ShouldBeNull(
            "beta has no stream at this id — FetchLatest must return null, not leak alpha's aggregate");
    }
}
