using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * jasperfx#1482: the rest of the daemon contract tests Marten, Polecat and Fisher each kept a copy of.
 *
 * - transient_batch_build_compliance covers DaemonTests' Resiliency/transient_batch_build_failures, except the
 *   facts about Marten's own pipeline API (ConfigureDaemonPolly, an empty pipeline) and the event projection that
 *   fails from projection code, which stay there.
 * - multi_database_daemon_compliance covers DaemonTests' MultiTenancy/multi_tenancy_by_database
 *   (run_projections_end_to_end, fail_when_trying_to_create_daemon_with_no_tenant); build_daemon_for_database's
 *   check of the Npgsql connection's database name stays.
 * - daemon_error_handling_compliance covers the paused-shard failure and the unreadable-event facts of
 *   Bugs/Progression/Bug_5048_shard_failure_progression_columns through the daemon; the progression-column facts
 *   stay, because they read mt_event_progression directly.
 * - ProjectionCoordinatorCompliance (already enrolled) gained stopping_the_coordinator_twice_is_quiet_and_safe,
 *   from Bugs/Lifecycle/Bug_5055_5056_coordinator_double_stop, and the overlapping stop / pause race.
 */

public class transient_batch_build_compliance
    : TransientBatchBuildCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class multi_database_daemon_compliance
    : MultiDatabaseDaemonCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class daemon_error_handling_compliance
    : DaemonErrorHandlingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
