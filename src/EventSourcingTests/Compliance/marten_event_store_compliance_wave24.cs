using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 24 -- the shared projection-lag health check (JasperFx 3.22, jasperfx#1359 / #1360, marten#6247).
 */

/// <summary>
///     jasperfx#1359. <c>AddMartenAsyncDaemonHealthCheck</c> registers JasperFx's <c>ProjectionLagHealthCheck</c>: healthy
///     while caught up, unhealthy at the lag, the <c>maxSameLagTime</c> clock, and one tracker per registration.
///     Marten's own overloads, names and tags stay in Marten.AspNetCore.Testing and
///     DaemonTests.ManualOnly/HealthChecks.
/// </summary>
public class projection_lag_health_check_compliance
    : ProjectionLagHealthCheckCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
