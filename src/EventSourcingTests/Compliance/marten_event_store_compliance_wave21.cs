using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 21 -- counting the events in sequence ranges (JasperFx 3.19, jasperfx#1312, marten#6206).
 */

/// <summary>
///     marten#6206. <c>MartenDatabase.CountEventsInRangesAsync</c>: the number of non-archived events with
///     <c>After &lt; seq_id &lt;= UpTo</c> for each range, one answer per range in the order asked, narrowed to
///     a tenant under conjoined tenancy. Per-tenant partitioned events are covered in
///     TenantPartitionedEventsTests.Admin.event_range_counts_under_partitioning, and archived-stream
///     partitioning in EventSourcingTests.Archiving.event_range_counts_with_archived_stream_partitioning.
/// </summary>
public class event_range_count_compliance
    : EventRangeCountCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
