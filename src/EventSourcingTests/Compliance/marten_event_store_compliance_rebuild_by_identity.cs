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
 * Rebuilding a projection by identity (JasperFx 3.44, jasperfx#1321, marten#6518).
 */

/// <summary>
///     marten#6518. A projection whose identities are streams is rebuilt one stream at a time: the queue is seeded from
///     <c>mt_events</c> into <c>mt_rebuild_queue</c>, each page's documents commit with its queue rows, and the plan in
///     <c>mt_rebuild_plan</c> is what a resume, a restart and a monitor read.
/// </summary>
public class rebuild_by_identity_compliance: MartenRebuildByIdentityCompliance<MartenComplianceFixture>;

/// <summary>marten#6518: the same under Marten's quick append mode.</summary>
public class quick_append_rebuild_by_identity_compliance
    : MartenRebuildByIdentityCompliance<MartenQuickAppendComplianceFixture>;

// Not enrolled over MartenTenantPartitionedComplianceFixture. The suite's facts read the plan and the progression of
// the store-global shard, and with every configuration partitioned by tenant there is none: each tenant's shard has
// its own. The suite's own partitioned fact, and its copy below, are what cover per-tenant partitioning.

/// <summary>
///     marten#6518: the same over <c>UseArchivedStreamPartitioning</c>, where an archived stream's events are in the
///     archived partition of <c>mt_events</c>.
/// </summary>
public class archived_partitioning_rebuild_by_identity_compliance
    : MartenRebuildByIdentityCompliance<MartenArchivedPartitioningComplianceFixture>;

/// <summary>
///     The shared suite, less one fact that can't pass on a store with real per-tenant sequences, and with that fact
///     again as Marten's own.
/// </summary>
public abstract class MartenRebuildByIdentityCompliance<TFixture>
    : RebuildByIdentityCompliance<TFixture, IDocumentOperations, IQuerySession>
    where TFixture : MartenComplianceFixture, new()
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    // The shared fact waits with WaitForTheDaemonToCatchUpAsync, which holds every running shard against the highest
    // sequence of the whole database. Under per-tenant partitioning each tenant numbers its own events, and the fact
    // gives its two tenants 3 and 2 of them on purpose, so the second tenant's shards can never get to 3 and the
    // fact times out before it rebuilds anything. The in-memory store skips the fact, so this never ran.
    // To be fixed in JasperFx.Events.ComplianceTests; the fact below is the same one with a wait that can end.
    private const string WaitsOnADatabaseWideSequence =
        "the shared fact waits for every tenant's shard to reach the database's highest sequence, which a tenant with fewer events never does (a defect of the JasperFx 3.44 suite's WaitForTheDaemonToCatchUpAsync under per-tenant sequences, reported with marten#6518). Marten runs the same fact as each_tenant_has_its_own_plan_under_tenant_partitioned_events_on_marten.";

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        if (TestContext.Current.TestMethod?.MethodName ==
            nameof(each_tenant_has_its_own_plan_under_tenant_partitioned_events))
        {
            Assert.Skip($"Known defect of the shared suite: {WaitsOnADatabaseWideSequence}");
        }
    }

    private IEventStore<IDocumentOperations, IQuerySession> theEventStore
        => (IEventStore<IDocumentOperations, IQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private ShardName shardFor(string projectionName, string tenantId = null)
        => EventStore.RegisteredShardNames().Single(x => x.Name == projectionName).ForTenant(tenantId);

    private async Task<Guid> aStreamForAsync(string tenantId, int count)
    {
        var id = Guid.NewGuid();
        await using var session = theEventStore.OpenSession(await theDatabaseAsync(), tenantId);
        EventsFor(session).StartStream<ComplianceWatchtower>(id,
            Enumerable.Range(0, count).Select(_ => (object)new CounterTicked()).ToArray());
        await SaveChangesAsync(session);
        return id;
    }

    private async Task<int?> ticksForAsync(string tenantId, Guid id)
    {
        await using var session = theEventStore.OpenSession(await theDatabaseAsync(), tenantId);
        return (await LoadDocumentAsync<ComplianceWatchtower>(session, id))?.Ticks;
    }

    // The suite's own partitioned configuration, which is private to it
    private async Task<string[]> twoPartitionedTenantsAsync()
    {
        Assert.SkipWhen(theFixture.ArchivedStreamPartitioningAxis,
            "Marten can't combine UseTenantPartitionedEvents with UseArchivedStreamPartitioning (marten#4596)");

        await theFixture.ConfigureAsync(config =>
        {
            config.SchemaName = "compliance_rebuild_by_identity_partitioned";

            config.AddEventType<CounterTicked>();
            config.AddEventType<CounterPoisoned>();
            config.AddEventType<CounterClosed>();
            config.AddEventType<CounterNoted>();

            config.AddProjection(new RebuildByIdentityCounterProjection(), ProjectionLifecycle.Async);
            config.AddProjection(new RebuildByIdentityBalanceProjection(), ProjectionLifecycle.Async);

            config.ConjoinedEventTenancy = true;
            config.TenantPartitionedEvents = true;
        });
        await theFixture.CleanEventDataAsync();
        theEventStore.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        theEventStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;

        var tenants = Enumerable.Range(0, 2).Select(_ => "rbi_" + Guid.NewGuid().ToString("N")[..12]).ToArray();
        await theFixture.RegisterTenantsAsync(tenants);
        return tenants;
    }

    /// <summary>
    ///     Under per-tenant partitioning one tenant's rebuild is interrupted, refuses to start and is resumed, and the
    ///     other tenant's shard is not touched by any of it.
    /// </summary>
    [Fact]
    public async Task a_tenant_resumes_its_own_rebuild_under_tenant_partitioned_events_on_marten()
    {
        const string counter = RebuildByIdentityCounterProjection.ProjectionName;
        var tenants = await twoPartitionedTenantsAsync();

        // Newest first in pages of two: the two newest are done when the third fails
        var oldest = await aStreamForAsync(tenants[0], 2);
        var older = await aStreamForAsync(tenants[0], 1);
        var failing = Guid.NewGuid();
        await using (var session = theEventStore.OpenSession(await theDatabaseAsync(), tenants[0]))
        {
            EventsFor(session).StartStream<ComplianceWatchtower>(failing, new CounterTicked(), new CounterPoisoned(),
                new CounterTicked());
            await SaveChangesAsync(session);
        }

        var newer = await aStreamForAsync(tenants[0], 3);
        var newest = await aStreamForAsync(tenants[0], 1);
        var neighbour = await aStreamForAsync(tenants[1], 2);

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var database = await theDatabaseAsync();
        var mine = shardFor(counter, tenants[0]);
        var theirs = shardFor(counter, tenants[1]);

        RebuildByIdentityCounterProjection.Poisoned[failing] = true;
        try
        {
            await Should.ThrowAsync<Exception>(() =>
                daemon.RebuildProjectionAsync(counter, tenants[0], _timeout, Cancellation));
        }
        finally
        {
            RebuildByIdentityCounterProjection.Poisoned.TryRemove(failing, out _);
        }

        var interrupted = (await database.ReadRebuildByIdentityStatusAsync(mine, Cancellation)).ShouldNotBeNull();
        (interrupted.State, interrupted.Total, interrupted.Completed).ShouldBe((RebuildByIdentityState.Rebuilding, 5, 2));
        interrupted.Ceiling.ShouldBe(10);
        (await database.ProjectionProgressFor(mine, Cancellation)).ShouldBe(0);
        (await ticksForAsync(tenants[0], newest)).ShouldBe(1);
        (await ticksForAsync(tenants[0], newer)).ShouldBe(3);
        (await ticksForAsync(tenants[0], older)).ShouldBeNull();

        // The other tenant has no plan, and its documents and progress are as they were
        (await database.ReadRebuildByIdentityStatusAsync(theirs, Cancellation)).ShouldBeNull();
        (await ticksForAsync(tenants[1], neighbour)).ShouldBe(2);
        (await database.ProjectionProgressFor(theirs, Cancellation)).ShouldBe(2);

        // Another daemon, as after a restart: the tenant's shard is refused, by name too
        await StopDaemonAsync();
        daemon = await StartDaemonAsync();
        daemon.CurrentAgents().ShouldNotContain(x => x.Name.Identity == mine.Identity);
        daemon.CurrentAgents().ShouldContain(x => x.Name.Identity == theirs.Identity);
        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(mine, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        await daemon.ResumeRebuildAsync(counter, tenants[0], _timeout, Cancellation);

        var finished = (await database.ReadRebuildByIdentityStatusAsync(mine, Cancellation)).ShouldNotBeNull();
        (finished.State, finished.Total, finished.Completed).ShouldBe((RebuildByIdentityState.Completed, 5, 5));
        finished.StartedAt.ShouldBe(interrupted.StartedAt);
        (await database.ProjectionProgressFor(mine, Cancellation)).ShouldBe(10);

        (await ticksForAsync(tenants[0], oldest)).ShouldBe(2);
        (await ticksForAsync(tenants[0], older)).ShouldBe(1);
        (await ticksForAsync(tenants[0], failing)).ShouldBe(3);
        (await ticksForAsync(tenants[0], newer)).ShouldBe(3);
        (await ticksForAsync(tenants[0], newest)).ShouldBe(1);
        (await ticksForAsync(tenants[1], neighbour)).ShouldBe(2);
    }

    /// <summary>
    ///     <c>each_tenant_has_its_own_plan_under_tenant_partitioned_events</c> of the shared suite, statement for
    ///     statement, except that it waits for the stored progression to catch up and not for every shard to reach one
    ///     database-wide sequence.
    /// </summary>
    [Fact]
    public async Task each_tenant_has_its_own_plan_under_tenant_partitioned_events_on_marten()
    {
        const string counter = RebuildByIdentityCounterProjection.ProjectionName;
        var tenants = await twoPartitionedTenantsAsync();

        // Each tenant numbers its events from 1, so the two ceilings differ
        var first = await aStreamForAsync(tenants[0], 3);
        var second = await aStreamForAsync(tenants[1], 1);
        await aStreamForAsync(tenants[1], 1);

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var database = await theDatabaseAsync();

        // One tenant alone
        await daemon.RebuildProjectionAsync(counter, tenants[0], _timeout, Cancellation);
        (await ticksForAsync(tenants[0], first)).ShouldBe(3);
        (await database.ReadRebuildByIdentityStatusAsync(shardFor(counter, tenants[0]), Cancellation))
            .ShouldNotBeNull().Total.ShouldBe(1);
        (await database.ReadRebuildByIdentityStatusAsync(shardFor(counter, tenants[1]), Cancellation)).ShouldBeNull();

        // And all of them
        await daemon.RebuildProjectionAsync(counter, _timeout, Cancellation);
        (await ticksForAsync(tenants[0], first)).ShouldBe(3);
        (await ticksForAsync(tenants[1], second)).ShouldBe(1);

        var one = (await database.ReadRebuildByIdentityStatusAsync(shardFor(counter, tenants[0]), Cancellation))
            .ShouldNotBeNull();
        var two = (await database.ReadRebuildByIdentityStatusAsync(shardFor(counter, tenants[1]), Cancellation))
            .ShouldNotBeNull();
        (one.State, one.Total, one.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 1, 3));
        (two.State, two.Total, two.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 2, 2));
        (await database.ProjectionProgressFor(shardFor(counter, tenants[0]), Cancellation)).ShouldBe(3);
        (await database.ProjectionProgressFor(shardFor(counter, tenants[1]), Cancellation)).ShouldBe(2);
        (await database.ReadRebuildByIdentityStatusAsync(shardFor(counter), Cancellation)).ShouldBeNull();
    }
}
