using System;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.MultiTenancy;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Xunit;

namespace DaemonTests.Bugs;

public partial class rebuild_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DaemonTests.Bugs.Bug_2597_rebuilding_a_projection_with_no_matching_events_but_other_non_matching_events.do_not_blow_up")]
    public async Task do_not_blow_up()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<UsesAEventOnly>(SnapshotLifecycle.Async);
            opts.Projections.Snapshot<OtherAggregate>(SnapshotLifecycle.Inline);
        });

        using (var session = theStore.LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), new MTBEvent(), new MTCEvent(), new MTDEvent());
            session.Events.Append(Guid.NewGuid(), new MTBEvent(), new MTCEvent(), new MTDEvent());
            session.Events.Append(Guid.NewGuid(), new MTBEvent(), new MTCEvent(), new MTDEvent());
            session.Events.Append(Guid.NewGuid(), new MTBEvent(), new MTCEvent(), new MTDEvent());
            session.Events.Append(Guid.NewGuid(), new MTBEvent(), new MTCEvent(), new MTDEvent());

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();

        await daemon.RebuildProjectionAsync<UsesAEventOnly>(CancellationToken.None);
    }

    [Fact(DisplayName = "DaemonTests.Bugs.Bug_2597_rebuilding_a_projection_with_no_matching_events_but_other_non_matching_events.Bug_2519_actually_finish_the_rebuild")]
    public async Task Bug_2519_actually_finish_the_rebuild()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Snapshot<UsesAEventOnly>(SnapshotLifecycle.Async);
            opts.Projections.Snapshot<OtherAggregate>(SnapshotLifecycle.Inline);
        });

        using var daemon = await theStore.BuildProjectionDaemonAsync();

        await daemon.RebuildProjectionAsync<UsesAEventOnly>(CancellationToken.None);
    }
}

public class UsesAEventOnly
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(MTAEvent e) => Count++;
}

public class OtherAggregate
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(MTAEvent e) => Count++;
    public void Apply(MTBEvent e) => Count++;
    public void Apply(MTCEvent e) => Count++;
}
