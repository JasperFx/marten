using System;
using System.Threading.Tasks;
using DaemonTests.Aggregations;
using DaemonTests.MultiTenancy;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Patching;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.EventProjections;

/// <summary>
/// #6361, the daemon half. A projection that opens a <c>Patch&lt;T&gt;()</c> and adds no action to it
/// queues an operation that writes nothing. The projection batch leaves it out, and the rest of the
/// batch is applied.
/// </summary>
public class an_empty_patch_in_an_async_projection: OneOffConfigurationsContext
{
    [Fact]
    public async Task the_empty_patch_is_skipped_and_the_rest_of_the_batch_applies()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(new EmptyPatchingLetterPatcher(), ProjectionLifecycle.Async);
        });

        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        theSession.Events.StartStream<SimpleAggregate>(id1, new StartAggregate(), new MTAEvent(), new MTBEvent(), new MTAEvent());
        theSession.Events.StartStream<SimpleAggregate>(id2, new StartAggregate(), new MTBEvent(), new MTBEvent());

        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(20.Seconds());

        var aggregate1 = await theSession.LoadAsync<SimpleAggregate>(id1, TestContext.Current.CancellationToken);
        aggregate1.ShouldNotBeNull();
        aggregate1.ACount.ShouldBe(2);
        aggregate1.BCount.ShouldBe(0);

        var aggregate2 = await theSession.LoadAsync<SimpleAggregate>(id2, TestContext.Current.CancellationToken);
        aggregate2.ShouldNotBeNull();
        aggregate2.BCount.ShouldBe(0);
    }
}

public partial class EmptyPatchingLetterPatcher: EventProjection
{
    public SimpleAggregate Transform(IEvent<StartAggregate> e) => new SimpleAggregate { Id = e.StreamId };

    public void Project(IEvent<MTAEvent> e, IDocumentOperations ops)
    {
        ops.Patch<SimpleAggregate>(e.StreamId).Increment(x => x.ACount);
    }

    public void Project(IEvent<MTBEvent> e, IDocumentOperations ops)
    {
        // Opened, never given an action
        ops.Patch<SimpleAggregate>(e.StreamId);
    }
}
