using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using JasperFx.Events;
using Marten.Exceptions;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.AppendWrite;

/// <summary>
/// #4617 section 3a — foundational write-path semantics under
/// <c>UseTenantPartitionedEvents</c> for the guid stream-identity flavor.
/// Covers plain <c>StartStream</c> + plain <c>Append</c> happy paths, per-tenant
/// sequence + version contiguity, same-stream-id-cross-tenant isolation (the
/// silent-split that's correct under partitioning), archived-stream rejection
/// (MT001 → <see cref="ArchivedStreamException"/>), and the
/// duplicate-id-within-tenant collision shape. String identity parallel lives
/// in <see cref="start_and_append_basics_string"/>.
/// </summary>
[Collection("guid-partitioned")]
public class start_and_append_basics_guid
{
    private readonly GuidPartitionedFixture _fixture;

    public start_and_append_basics_guid(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task StartStream_duplicate_id_within_tenant_collides()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        var streamId = Guid.NewGuid();
        await using (var first = _fixture.Store.LightweightSession(tenant))
        {
            first.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId));
            await first.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Same id, same tenant — the second StartStream lands in the same
        // partition as the first. Under #4614, StartStream is routed through the
        // bulk mt_quick_append_events function with expected_version = 0 (the
        // StartStream contract — "this is a new stream"). The stream already
        // exists at version 1, so the function raises MT003, which TryTransform
        // surfaces as EventStreamUnexpectedMaxEventIdException — semantically a
        // ConcurrencyException about the "starting" version, not the
        // non-partitioned path's ExistingStreamIdCollisionException. Pin the
        // partitioned-path divergence so a future contract-unification gets
        // intentional review rather than accidental drift.
        await using (var second = _fixture.Store.LightweightSession(tenant))
        {
            second.Events.StartStream<TripSnapshot>(streamId, new TripStarted(streamId));
            await Should.ThrowAsync<EventStreamUnexpectedMaxEventIdException>(async () => await second.SaveChangesAsync());
        }
    }
}
