using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * JasperFx 3.35.0 (jasperfx#1469) -- the failure categories ComplianceExceptionKind declared and no running fact
 * asserted: a non-existent stream (AppendOptimistic / AppendExclusive), an unknown event type, an unreadable
 * event and a locked stream. Replaces the Marten-only assertions in append_events_with_optimistic_or_exclusive_locks
 * (the Guid-identity sad paths), fetching_live_aggregates_for_writing.fetch_existing_stream_for_writing_Guid_identifier_sad_path
 * and Bug_1019_event_type_not_found_bad_exception_message once this enrolment lands.
 */
public class event_failure_category_compliance
    : EventFailureCategoryCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
