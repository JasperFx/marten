using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Building a projection's tables a second time and switching to them (JasperFx 3.44, marten#6519).
 */

/// <summary>
///     marten#6519. The new tables are in the shadow schema, and <c>ALTER TABLE ... SET SCHEMA</c> on both sides in one
///     transaction is the switch. Called directly, without a daemon.
/// </summary>
public class projection_copy_storage_compliance
    : ProjectionCopyStorageCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>marten#6519: the same with <c>UseTenantPartitionedEvents</c>, where a shard has a progression row for each tenant.</summary>
public class tenant_partitioned_projection_copy_storage_compliance
    : ProjectionCopyStorageCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>marten#6519: every event counts once, and has its side effects once, across a switch and the way back.</summary>
public class projection_switchover_compliance
    : ProjectionSwitchoverCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>marten#6519: the same with an agent and a position for each tenant.</summary>
public class tenant_partitioned_projection_switchover_compliance
    : ProjectionSwitchoverCompliance<MartenTenantPartitionedComplianceFixture, IDocumentOperations, IQuerySession>;
