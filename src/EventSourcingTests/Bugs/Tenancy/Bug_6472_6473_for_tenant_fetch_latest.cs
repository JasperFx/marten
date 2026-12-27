using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx.Events.Projections;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6472: after a refused <c>SaveChangesAsync</c>, <c>FetchLatest</c> answered from the identity map with the
///     aggregate of the refused events, for a stream that was never stored. #6473: with single tenancy, the snapshot one
///     <c>ForTenant()</c> session stored in a save stayed stale in another <c>ForTenant()</c> session of the same root.
/// </summary>
public class Bug_6472_6473_for_tenant_fetch_latest: OneOffConfigurationsContext
{
    private async Task<Target> storeTarget()
    {
        var target = Target.Random();
        await using var session = theStore.LightweightSession();
        session.Store(target);
        await session.SaveChangesAsync();
        return target;
    }

    [Fact]
    public async Task fetch_latest_after_a_refused_save_reads_the_database()
    {
        StoreOptions(opts => opts.Projections.Snapshot<SimpleAggregate>(SnapshotLifecycle.Inline));
        var existing = await storeTarget();

        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<SimpleAggregate>(id, new AEvent());

        // the server refuses the save: that id is already stored
        session.Insert(existing);
        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());

        (await session.Events.FetchLatest<SimpleAggregate>(id)).ShouldBeNull();
    }

    [Fact]
    public async Task fetch_latest_through_for_tenant_after_a_refused_save_reads_the_database()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Projections.Snapshot<SimpleAggregate>(SnapshotLifecycle.Inline).MultiTenanted();
        });
        var existing = await storeTarget();

        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.ForTenant("red").Events.StartStream<SimpleAggregate>(id, new AEvent());

        session.Insert(existing);
        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());

        (await session.ForTenant("red").Events.FetchLatest<SimpleAggregate>(id)).ShouldBeNull();
    }

    [Fact]
    public async Task fetch_latest_through_a_second_for_tenant_session_after_a_save_is_current()
    {
        StoreOptions(opts => opts.Projections.Snapshot<SimpleAggregate>(SnapshotLifecycle.Inline));

        var id = Guid.NewGuid();
        // Started through ForTenant("red"): the append below goes out under the tenant of the first session to touch
        // the stream, and the append function refuses a tenant id other than the stream's
        await using (var setup = theStore.LightweightSession())
        {
            setup.ForTenant("red").Events.StartStream<SimpleAggregate>(id, new AEvent(), new AEvent());
            await setup.SaveChangesAsync();
        }

        await using var session = theStore.LightweightSession();

        var red = await session.ForTenant("red").Events.FetchForWriting<SimpleAggregate>(id);
        red.AppendOne(new BEvent());

        var blue = await session.ForTenant("blue").Events.FetchForWriting<SimpleAggregate>(id);
        blue.AppendMany(new BEvent(), new BEvent());

        await session.SaveChangesAsync();

        var aggregate = await session.ForTenant("blue").Events.FetchLatest<SimpleAggregate>(id);
        aggregate.ShouldNotBeNull();
        aggregate.Version.ShouldBe(5);
        aggregate.BCount.ShouldBe(3);
    }
}
