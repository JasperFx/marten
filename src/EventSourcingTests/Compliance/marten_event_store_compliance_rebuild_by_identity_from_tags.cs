using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Compliance;

/*
 * Rebuilding a projection by identity where an identity is a DCB tag value (JasperFx 3.44, jasperfx#1570, marten#6518).
 */

/// <summary>
///     marten#6518. An <c>IdentityFromTag</c> projection is rebuilt one tag value at a time, over the same plan and
///     queue as a projection of streams: the values and their events come from the <c>mt_event_tag_*</c> tables.
/// </summary>
public class rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenComplianceFixture>;

public class quick_append_rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenQuickAppendComplianceFixture>;

/// <summary>marten#6518: the same with the tags in the <c>mt_events.tags</c> hstore column.</summary>
public class hstore_rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenHStoreComplianceFixture>;

public class hstore_quick_append_rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenHStoreQuickAppendComplianceFixture>;

/// <summary>
///     marten#6518: over <c>UseArchivedStreamPartitioning</c>, where the tag tables are partitioned with
///     <c>mt_events</c>.
/// </summary>
public class archived_partitioning_rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenArchivedPartitioningComplianceFixture>;

public class hstore_archived_partitioning_rebuild_by_identity_from_tag_compliance
    : MartenRebuildByIdentityFromTagCompliance<MartenHStoreArchivedPartitioningComplianceFixture>;

// Not enrolled over MartenTenantPartitionedComplianceFixture, for the reason MartenRebuildByIdentityCompliance has: the
// suite's facts read the plan of the store-global shard. The fact below is what covers per-tenant partitioning.

/// <summary>
///     The shared suite, and what it has no fact for: tag values under per-tenant partitioning.
/// </summary>
public abstract class MartenRebuildByIdentityFromTagCompliance<TFixture>
    : RebuildByIdentityFromTagCompliance<TFixture, IDocumentOperations, IQuerySession>
    where TFixture : MartenComplianceFixture, new()
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private IEventStore<IDocumentOperations, IQuerySession> theEventStore
        => (IEventStore<IDocumentOperations, IQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private async Task tickForAsync(string tenantId, Guid tally, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await using var session = theEventStore.OpenSession(await theDatabaseAsync(), tenantId);
            var tagged = EventsFor(session).BuildEvent(new TallyTicked([]));
            tagged.WithTag(new TallyTag(tally));
            EventsFor(session).StartStream(Guid.NewGuid(), tagged);
            await SaveChangesAsync(session);
        }
    }

    private async Task<int?> amountForAsync(string tenantId, Guid tally)
    {
        await using var session = theEventStore.OpenSession(await theDatabaseAsync(), tenantId);
        return (await LoadDocumentAsync<ComplianceBalance>(session, tally))?.Amount;
    }

    /// <summary>
    ///     Every tenant numbers its own events, so the same sequences carry other values in the other tenant. Each
    ///     tenant's shard has its own plan of its own values, and reads its own events for them.
    /// </summary>
    [Fact]
    public async Task each_tenant_rebuilds_its_own_tag_values_under_tenant_partitioned_events_on_marten()
    {
        Assert.SkipUnless(theFixture.SupportsTenantPartitionedEvents,
            "Marten can't combine UseTenantPartitionedEvents with UseArchivedStreamPartitioning (marten#4596)");

        const string tallies = RebuildByTagTallyProjection.ProjectionName;
        await theFixture.ConfigureAsync(config =>
        {
            config.SchemaName = "compliance_rebuild_by_tag_partitioned";
            config.AddEventType<TallyTicked>();
            config.AddEventType<TallyPoisoned>();
            config.RegisterTagType<TallyTag>("tally");
            config.AddProjection(new RebuildByTagTallyProjection(), ProjectionLifecycle.Async);
            config.ConjoinedEventTenancy = true;
            config.TenantPartitionedEvents = true;
        });
        await theFixture.CleanEventDataAsync();

        var tenants = Enumerable.Range(0, 2).Select(_ => "rbt_" + Guid.NewGuid().ToString("N")[..12]).ToArray();
        await theFixture.RegisterTenantsAsync(tenants);

        var shared = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await tickForAsync(tenants[0], shared, 2);
        await tickForAsync(tenants[0], first, 3);
        await tickForAsync(tenants[1], second, 1);
        await tickForAsync(tenants[1], shared, 1);

        var daemon = await StartDaemonAsync();
        await WaitForTheDaemonToCatchUpAsync(daemon, _timeout);
        var database = await theDatabaseAsync();
        ShardName shardFor(string tenantId)
            => EventStore.RegisteredShardNames().Single(x => x.Name == tallies).ForTenant(tenantId);

        // One tenant alone, over documents that are wrong in both
        foreach (var tenant in tenants)
        {
            await using var session = theEventStore.OpenSession(database, tenant);
            StoreDocument(session, new ComplianceBalance { Id = shared, Amount = 999 });
            await SaveChangesAsync(session);
        }

        await daemon.RebuildProjectionAsync(tallies, tenants[0], _timeout, Cancellation);

        (await amountForAsync(tenants[0], shared)).ShouldBe(2);
        (await amountForAsync(tenants[0], first)).ShouldBe(3);
        (await amountForAsync(tenants[0], second)).ShouldBeNull();
        (await amountForAsync(tenants[1], shared)).ShouldBe(999);
        (await database.ReadRebuildByIdentityStatusAsync(shardFor(tenants[1]), Cancellation)).ShouldBeNull();

        // And all of them
        await daemon.RebuildProjectionAsync(tallies, _timeout, Cancellation);

        (await amountForAsync(tenants[0], shared)).ShouldBe(2);
        (await amountForAsync(tenants[1], shared)).ShouldBe(1);
        (await amountForAsync(tenants[1], second)).ShouldBe(1);
        (await amountForAsync(tenants[1], first)).ShouldBeNull();

        var one = (await database.ReadRebuildByIdentityStatusAsync(shardFor(tenants[0]), Cancellation)).ShouldNotBeNull();
        var two = (await database.ReadRebuildByIdentityStatusAsync(shardFor(tenants[1]), Cancellation)).ShouldNotBeNull();
        (one.State, one.Total, one.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 2, 5));
        (two.State, two.Total, two.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 2, 2));
    }
}
