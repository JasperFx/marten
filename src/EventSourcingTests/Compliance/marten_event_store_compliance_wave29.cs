using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 29 -- projection versions that wait for a release (marten#6420).
 */

/// <summary>
///     marten#6420. <c>AsyncOptions.StartWhenReleased()</c> and <c>IEventStore.ProjectionRollouts</c>, over
///     <c>mt_event_projection_rollouts</c>.
/// </summary>
public class projection_rollout_compliance
    : ProjectionRolloutCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
