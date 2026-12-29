using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * One projection as several shards (JasperFx 3.44, marten#6005).
 */

/// <summary>
///     marten#6005. The shards of a projection share the events of <c>mt_events</c> by a hash of the stream id in their
///     loaders' queries, and each has its own row in <c>mt_event_progression</c>.
/// </summary>
public class shard_count_compliance
    : ShardCountCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     marten#6005: the same over <c>UseArchivedStreamPartitioning</c>, where the loader's query prunes the archived
///     partitions.
/// </summary>
public class archived_partitioning_shard_count_compliance
    : ShardCountCompliance<MartenArchivedPartitioningComplianceFixture, IDocumentOperations, IQuerySession>;
