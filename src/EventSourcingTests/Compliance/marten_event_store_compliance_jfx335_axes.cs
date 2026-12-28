using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

// jasperfx#1468: what only a tenant-partitioned store has. Replaces the store-agnostic half of
// TenantPartitionedEventsTests: per_tenant_sequence_independence, distributes_agents_per_tenant_gating,
// event_store_statistics_under_partitioning, daemon_in_depth_under_partitioning, per_tenant_rebuild_isolation,
// admin_api_tenant_overloads (the delete), read_your_writes_under_partitioning and Bug_4717_per_tenant_progression.
public class tenant_partitioned_events_compliance
    : TenantPartitionedEventsCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

#region QuickAppend axis (jasperfx#1467)

// Replaces Bug_3310_inline_projections_with_quick_append, Bug_6230_quick_append_inline_snapshot_version,
// dcb_quick_append_tests, fetch_latest_append_mode_matrix and Bug_3802_projection_rebuild_skips_document_in_quick_mode,
// each of which re-ran shared facts with Events.AppendMode = Quick.
public class quick_append_snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_fetch_latest_compliance
    : FetchLatestCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

public class quick_append_live_fetch_latest_compliance
    : LiveFetchLatestCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class quick_append_async_fetch_latest_compliance
    : AsyncFetchLatestCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.LiveAndAsyncFetchLatest);
    }
}

public class quick_append_fetch_for_writing_compliance
    : FetchForWritingCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_rebuild_and_catch_up_compliance
    : RebuildAndCatchUpCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_binary_event_serialization_compliance
    : BinaryEventSerializationCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_event_append_compliance
    : EventAppendCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class quick_append_event_metadata_compliance
    : EventMetadataCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion

#region HStore tag storage axis (jasperfx#1467)

// Replaces the hand-written hstore copies of the shared DCB suites: hstore_dcb_tag_tests,
// hstore_assign_tag_where_tests, hstore_conjoined_tenancy_dcb_tag_tests, hstore_tag_value_types_tests,
// hstore_auto_discover_tag_types_from_projections, event_query_tag_conditions_hstore_tests and
// hstore_dcb_quick_append_tests (the last over the HStore + QuickAppend fixture).
public class hstore_dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_quick_append_dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<MartenHStoreQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_append_condition_compliance
    : DcbAppendConditionCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_assign_tag_where_compliance
    : AssignTagWhereCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_tag_rule_compliance
    : DcbTagRuleCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_tag_attribute_compliance
    : DcbTagAttributeCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_has_tag_linq_compliance
    : DcbHasTagLinqCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_identity_from_tag_compliance
    : DcbIdentityFromTagCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_stream_identity_tag_compliance
    : DcbStreamIdentityTagCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_date_only_tag_compliance
    : DcbDateOnlyTagCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_event_tag_read_compliance
    : EventTagReadCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_tag_value_listing_compliance
    : TagValueListingCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_single_tag_projection_compliance
    : SingleTagProjectionCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<MartenHStoreComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion

#region Tenant-partitioned axis (jasperfx#1468)

// Replaces the "(partitioned fixture variant)" classes of TenantPartitionedEventsTests: start_and_append_basics_*,
// read_query_aggregation_*, append_return_shapes_under_partitioning, Optimistic_concurrency_under_partitioned_events_*,
// dcb_tag_append_under_partitioning, dcb_concurrency_replay_under_partitioning, dcb_diagnostics_under_partitioning,
// archive/unarchive_stream_under_partitioning, event_range_counts_under_partitioning,
// pending_event_ages_under_partitioning, per_tenant_subscription_starting_position,
// event_metadata_propagation_under_partitioning and same_projection_lifecycle_equivalence.
//
// EventRewriteCompliance is not enrolled here: its facts pin a store-wide ceiling and cursor (tenant null), and under
// partitioning a rewrite runs per tenant against each tenant's own sequence, so rewriting_stored_events_per_tenant
// stays until a per-tenant rewrite suite exists.
public class partitioned_conjoined_event_tenancy_compliance
    : ConjoinedEventTenancyCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_fetch_for_writing_compliance
    : FetchForWritingCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_fetch_latest_compliance
    : FetchLatestCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>
{
    // marten#6477: the facts Marten fails, skipped by name, see MartenComplianceKnownGaps
    public override async System.Threading.Tasks.ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(MartenComplianceKnownGaps.InlineFetchLatest);
    }
}

// marten#6501: the subscription-timeout fact waits for the shard by ComplianceShardNames.RunsAs since JasperFx 3.41.0
// (jasperfx#1553), so it finds the per-tenant shard here and runs like the rest.
public class partitioned_subscription_compliance
    : SubscriptionCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_dcb_append_condition_compliance
    : DcbAppendConditionCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_event_tag_read_compliance
    : EventTagReadCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_tag_value_listing_compliance
    : TagValueListingCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_stream_archiving_compliance
    : StreamArchivingCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_event_range_count_compliance
    : EventRangeCountCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_pending_event_age_compliance
    : PendingEventAgeCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_event_metadata_compliance
    : EventMetadataCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

public class partitioned_snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion

#region TagValue conflict scope axis (marten#6412 item 4, JasperFx 3.42)

// Replaces the TagValue rows of dcb_append_condition_exploration and Bug_6078. Only the two suites whose facts read the
// conflict scope: the other DCB suites assume the event-type-scoped check.
public class tag_value_scope_dcb_append_condition_compliance
    : DcbAppendConditionCompliance<MartenTagValueScopeComplianceFixture, IDocumentOperations, IQuerySession>;

public class tag_value_scope_dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<MartenTagValueScopeComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_tag_value_scope_dcb_append_condition_compliance
    : DcbAppendConditionCompliance<MartenHStoreTagValueScopeComplianceFixture, IDocumentOperations, IQuerySession>;

public class hstore_tag_value_scope_dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<MartenHStoreTagValueScopeComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion

#region Archived stream partitioning axis (marten#6412 item 5, JasperFx 3.42)

// The suites that archive, over Events.UseArchivedStreamPartitioning. Replaces the partitioned rows of
// Bug_5675.tag_queries_exclude_archived_events, aggregate_stream_stats_with_archived_partitioning (marten#6152) and
// event_range_counts_with_archived_stream_partitioning (marten#6206). The archivedPartitioning: true rows of
// Bug_6080.assign_tag_where_tags_only_the_session_tenants_events stay: they read the tag and version rows themselves,
// the storage half the shared fact leaves with the store.
public class archived_partitioning_stream_archiving_compliance
    : StreamArchivingCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_aggregate_stream_stats_compliance
    : AggregateStreamStatsCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_event_range_count_compliance
    : EventRangeCountCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_pending_event_age_compliance
    : PendingEventAgeCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_tag_value_listing_compliance
    : TagValueListingCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_stream_state_query_compliance
    : StreamStateQueryCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

public class archived_partitioning_event_data_masking_compliance
    : EventDataMaskingCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;

#endregion
