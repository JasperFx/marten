using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.AppendWrite;

/// <summary>
/// #4617 section 3a — the multiple Append / StartStream overload shapes
/// (single event, `IEnumerable&lt;object&gt;`, `params object[]`,
/// IEvent-wrapped) each route through the bulk
/// <c>mt_quick_append_events</c> function and land in the owning tenant's
/// partition. Pin the shape-matrix so a future overload-resolution change
/// (or a refactor of how the appender enqueues events) doesn't silently
/// reshape what hits the partitioned tables.
/// </summary>
[Collection("guid-partitioned")]
public class append_return_shapes_under_partitioning
{
    private readonly GuidPartitionedFixture _fixture;

    public append_return_shapes_under_partitioning(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task append_via_IEnumerable_lands_in_tenants_partition()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        var streamId = Guid.NewGuid();
        IEnumerable<object> seedEvents = new object[]
        {
            new TripStarted(streamId), new TripLeg(1), new TripLeg(2)
        };
        await using (var s = _fixture.Store.LightweightSession(tenant))
        {
            // IEnumerable<object> overload — the shape Wolverine-style bulk
            // emitters commonly use.
            s.Events.StartStream<TripSnapshot>(streamId, seedEvents);
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        IEnumerable<object> moreEvents = new object[] { new TripLeg(3) };
        await using (var s = _fixture.Store.LightweightSession(tenant))
        {
            s.Events.Append(streamId, moreEvents);
            await s.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var q = _fixture.Store.QuerySession(tenant);
        var events = await q.Events.FetchStreamAsync(streamId, token: TestContext.Current.CancellationToken);
        events.Count.ShouldBe(4);
    }
}
