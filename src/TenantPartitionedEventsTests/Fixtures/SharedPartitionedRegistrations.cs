#nullable enable
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using TenantPartitionedEventsTests.Admin;
using TenantPartitionedEventsTests.Daemon;
using TenantPartitionedEventsTests.Dcb;
using TenantPartitionedEventsTests.Projections;
using TenantPartitionedEventsTests.Regressions;

namespace TenantPartitionedEventsTests.Fixtures;

/// <summary>
/// What each class on the <see cref="SharedPartitionedFixture"/> store used to register in its own
/// <c>PartitionedStoreContext.ConfigureStore</c>. Every type here belongs to the class named beside it, and
/// no other class appends its events, so the Inline projections below never run for another class's events.
/// </summary>
internal static class SharedPartitionedRegistrations
{
    public static void Apply(StoreOptions opts)
    {
        // dead_letter_under_partitioning: touch the events feature so MartenManagedTenantListPartitions
        // runs its applyPartitioning sweep over every doc mapping at schema-feature build time.
        opts.Events.AddEventType<DlqProbeEvent>();

        // dcb_tag_append_under_partitioning: one string-keyed tag, the simplest shape that exercises the tag
        // side-table column types (text) + the tenant_id PK column EventTagTable adds under conjoined tenancy.
        opts.Events.AddEventType<DcbOrderPlaced>();
        opts.Events.RegisterTagType<DcbOrderRef>("dcb_order_ref");

        // removing_a_tenant_with_tagged_events
        opts.Events.AddEventType<TaggedRemovalProbeEvent>();
        opts.Events.RegisterTagType<RemovalProbeTag>("removal_probe");

        // compacting_a_tagged_stream_under_partitioning
        opts.Events.AddEventType<TaggedCompactProbeEvent>();
        opts.Events.RegisterTagType<CompactProbeTag>("compact_probe");

        // dcb_cross_tenant_query_isolation_pin. It needs DcbStorageMode.TagTables, the broken-JOIN path, which
        // is the default this store keeps; the test asserts it.
        opts.Events.AddEventType<DcbXtPayment>();
        opts.Events.RegisterTagType<DcbXtCustomerId>("dcbxt_customer");

        // removing_a_tenant_with_natural_key_rows
        opts.Projections.Snapshot<RemovalCase>(SnapshotLifecycle.Inline);

        // removing_a_tenant_clears_its_projection_floors
        opts.Events.AddEventType<DelEvent>();

        // flat_table_projection_per_tenant: Inline so writes from a tenant session land synchronously in the
        // flat table, which keeps the assertions deterministic.
        opts.Events.AddEventType<FtCounterIncremented>();
        opts.Projections.Add(new FtCounterProjection(), ProjectionLifecycle.Inline);

        // raw_iprojection_per_tenant: Inline so the projection runs in the same session that's writing the
        // events, the tightest pin for "the IDocumentOperations passed in is tenant-scoped".
        opts.Events.AddEventType<TenantTouchEvent>();
        opts.Projections.Add(new TenantTouchProjection(), ProjectionLifecycle.Inline);

        // determine_action_async_per_tenant: Inline so the projection runs in the writing session.
        opts.Events.AddEventType<DetermineIncrementEvent>();
        opts.Events.AddEventType<DetermineResetEvent>();
        opts.Projections.Add<DetermineCounterProjection>(ProjectionLifecycle.Inline);

        // custom_aggregate_grouper_per_tenant: an Inline lookup (external-account-id -> customer-id), and an
        // Inline billing projection whose custom grouper fans ShippingLabelCreated out through it.
        opts.Events.AddEventType<CustomerRegistered>();
        opts.Events.AddEventType<CustomerLinkedToExternalAccount>();
        opts.Events.AddEventType<ShippingLabelCreated>();
        opts.Projections.Add<ExternalAccountLinkProjection>(ProjectionLifecycle.Inline);
        opts.Projections.Add<CustomerBillingProjection>(ProjectionLifecycle.Inline);

        // same_projection_lifecycle_equivalence: Inline materializes a TripSummary per stream as events are
        // appended, and live aggregation folds the same events on demand through the same Apply().
        opts.Events.AddEventType<TripStartedV2>();
        opts.Events.AddEventType<TripLegV2>();
        opts.Schema.For<TripSummary>().Identity(x => x.Id).DocumentAlias("p2c_trip_summary");
        opts.Projections.Add<TripSummaryInlineProjection>(ProjectionLifecycle.Inline);
        opts.Projections.LiveStreamAggregation<TripSummary>();

        // Bug_5234_mark_events_as_skipped_per_tenant. It needs event skipping on, which is the Marten default
        // this store keeps; the test asserts it.
        opts.Events.AddEventType<SkipProbeEvent>();

        // Bug_5234_cross_tenant_event_rewrites
        opts.Events.AddEventType<MaskProbeEvent>();
        opts.Events.AddEventType<CompactProbeEvent>();
        opts.Events.AddMaskingRuleForProtectedInformation<MaskProbeEvent>(x => x.Secret = "***");
        opts.Projections.Snapshot<CompactProbeAggregate>(SnapshotLifecycle.Inline);
    }
}
