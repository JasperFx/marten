using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6454. An Inline single-stream snapshot's insert reads the stream's version from mt_streams, but the
/// document's storage did not depend on the event tables, which are only created when a session holds a stream.
/// Storing a snapshot on an empty schema before any event was appended failed with 42P01.
/// </summary>
public partial class aggregation_projection_regressions
{
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6454_store_inline_snapshot_before_any_event.store_a_snapshot_before_any_event_is_appended")]
    public async Task store_a_snapshot_before_any_event_is_appended()
    {
        StoreOptions(opts => opts.Projections.Snapshot<SimpleAggregate>(SnapshotLifecycle.Inline));

        var snapshot = new SimpleAggregate { Id = Guid.NewGuid(), ACount = 3 };

        await using (var session = theStore.LightweightSession())
        {
            (await session.LoadAsync<SimpleAggregate>(snapshot.Id)).ShouldBeNull();

            session.Store(snapshot);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<SimpleAggregate>(snapshot.Id))!.ACount.ShouldBe(3);

        // and the event store works from there
        await using var appending = theStore.LightweightSession();
        appending.Events.StartStream<SimpleAggregate>(Guid.NewGuid(), new AEvent());
        await appending.SaveChangesAsync();
    }
}
