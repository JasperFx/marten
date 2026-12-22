using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * JasperFx 3.35.0 (jasperfx#1472): the new event suites from the Marten test inventory.
 */

/// <summary>
///     Replaces start_stream_should_enforce_that_it_is_a_new_stream, cannot_start_a_stream_with_zero_events, the
///     missing-stream and optimistic-race facts of append_events_with_optimistic_or_exclusive_locks, and
///     event_store_with_string_identifiers_for_stream.store_on_multiple_streams_at_a_time.
/// </summary>
public class event_append_compliance
    : EventAppendCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     Replaces the non-bulk-insert facts of empty_stream_identity_is_not_a_wildcard.
/// </summary>
public class stream_identity_guard_compliance
    : StreamIdentityGuardCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     Replaces no_prior_registration_of_the_event_types, SchemaChange/NamespaceChange and
///     Bug_1019_event_type_not_found_bad_exception_message.
/// </summary>
public class event_type_mapping_compliance
    : EventTypeMappingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     Replaces Bug_2528_projections_should_handle_each_event_once, Bug_2666_create_or_apply_but_not_both_should_apply,
///     Bug_jasperfx_733_event_constructor_create_with_should_delete, aggregation_with_event_type_hierarchy, the
///     self-aggregating half of setting_version_number_on_aggregate and
///     using_event_filtering_within_inline_aggregations.completely_ignore_event_that_does_not_apply_with_conventional_apply.
/// </summary>
public class aggregation_convention_compliance
    : AggregationConventionCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     Replaces cannot_register_duplicate_projections_by_name and the non-composite facts of
///     refusing_subscribe_from_prior_version_mark.
/// </summary>
public class projection_validation_compliance
    : ProjectionValidationCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     Replaces the live-fold facts of marking_events_as_skipped_as_Guid_identified and
///     marking_events_as_skipped_as_string_identified.
/// </summary>
public class event_skipping_compliance
    : EventSkippingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
