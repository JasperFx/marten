using EventSourcingTests;
using EventSourcingTests.Bugs;
using EventSourcingTests.Explorer;
using JasperFx.Events;

namespace Marten.Testing.Harness;

/// <summary>
/// EventSourcingTests' additive registrations on the shared IntegrationContext stores (#6364). Everything here is
/// local to the test class named beside it, so it changes nothing for any other test. Do not add type policies on
/// shared types, inline projections, upcasters, tag types or store-wide settings: a class that needs those keeps a
/// store of its own.
/// </summary>
public partial class DefaultStoreFixture
{
    static partial void configureProjectRegistrations(StoreOptions opts, StorePermutation permutation)
    {
        // Bug_3851_should_use_document_mapping_from_store_options_for_id_member, in aggregation_shared_store_regressions
        opts.Schema.For<EntityWithoutConventionalId>().Identity(x => x.OtherId);

        // Bug_4778_overwrite_event_with_returning_upsert, in appending_events_shared_store_regressions
        opts.Schema.For<Bug4778Projection>().UseOptimisticConcurrency(true);

        // projection_replay_tests. Counter is Guid-identified, so a live aggregation of it only validates on the
        // Guid-stream stores.
        opts.Events.AddEventType<CounterIncremented>();
        opts.Events.AddEventType<CounterReset>();
        opts.Events.AddEventType<CounterErrors>();
        if (permutation.StreamIdentity() == StreamIdentity.AsGuid)
        {
            opts.Projections.LiveStreamAggregation<Counter>();
        }
    }
}
