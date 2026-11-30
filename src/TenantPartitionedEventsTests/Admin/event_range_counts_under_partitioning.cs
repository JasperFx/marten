using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Storage;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Admin;

/// <summary>
/// jasperfx#1312 (marten#6206). <c>CountEventsInRangesAsync</c> under <c>UseTenantPartitionedEvents</c>, which
/// the shared EventRangeCountCompliance suite cannot switch on. Every tenant draws seq_id from its own
/// sequence, so the same range covers a different set of events in each tenant's partition, and a tenant's
/// count must come from its own partition only.
/// </summary>
[Collection("guid-partitioned")]
public class event_range_counts_under_partitioning
{
    private readonly GuidPartitionedFixture _fixture;

    public event_range_counts_under_partitioning(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task each_tenant_counts_the_events_in_its_own_sequence()
    {
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        // alpha gets seq_id 1, 2 and 3; beta gets its own seq_id 1
        var alphaStream = await _fixture.AppendNEventsAsync(alpha, 3);
        var betaStream = await _fixture.AppendNEventsAsync(beta, 1);

        (await fetchAsync(alpha, alphaStream)).Select(x => x.Sequence).ShouldBe([1L, 2L, 3L]);
        (await fetchAsync(beta, betaStream)).Single().Sequence.ShouldBe(1L);

        var db = (MartenDatabase)_fixture.Store.Storage.Database;
        var counts = await db.CountEventsInRangesAsync([(alpha, 0, 3), (beta, 0, 3), (alpha, 1, 3), (beta, 1, 3), (alpha, 0, 3)]);

        counts.Select(x => (x.TenantId, x.After, x.UpTo))
            .ShouldBe([(alpha, 0L, 3L), (beta, 0L, 3L), (alpha, 1L, 3L), (beta, 1L, 3L), (alpha, 0L, 3L)]);

        // Both tenants hold a seq_id 1; beta's count is beta's own event, and alpha's 2 and 3 are not beta's
        counts.Select(x => x.Count).ShouldBe([3L, 1L, 2L, 0L, 3L]);
    }

    [Fact]
    public async Task archived_events_do_not_count_in_a_tenant_partition()
    {
        var alpha = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha);

        // seq_id 1 and 2 are archived, 3 is live
        var archived = await _fixture.AppendNEventsAsync(alpha, 2);
        await _fixture.AppendNEventsAsync(alpha, 1);

        await using (var session = _fixture.Store.LightweightSession(alpha))
        {
            session.Events.ArchiveStream(archived);
            await session.SaveChangesAsync();
        }

        var db = (MartenDatabase)_fixture.Store.Storage.Database;
        var counts = await db.CountEventsInRangesAsync([(alpha, 0, 3), (alpha, 0, 2)]);

        counts.Select(x => x.Count).ShouldBe([1L, 0L]);
    }

    private async Task<IReadOnlyList<IEvent>> fetchAsync(string tenantId, Guid streamId)
    {
        await using var query = _fixture.Store.QuerySession(tenantId);
        return await query.Events.FetchStreamAsync(streamId);
    }
}
