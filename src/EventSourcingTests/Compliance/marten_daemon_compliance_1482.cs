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
 *
 * jasperfx#1493, the facts that needed a fixture seam, all in suites already enrolled:
 * - ProjectionCoordinatorCompliance: a mode that hosts nothing, a second HotCold node taking over, the daemon
 *   registered twice (Bug_5055_5056's two add_async_daemon_twice facts moved here), an ancillary store's coordinator
 *   running its own projections, and a paused shard restarted by the coordinator.
 * - ExtendedProgressionCompliance: the failure read back through AllProjectionProgress (Bug_5048's
 *   rehydrates_the_failure_on_the_read_side and a_healthy_shard_reports_no_failure moved here), the parked count, and
 *   the from-present subscription that fails before its first commit (Bugs/Bug_6127_failure_before_the_first_commit
 *   moved here whole).
 * - TransientBatchBuildCompliance: a permanent native database error from projection code.
 */

public class transient_batch_build_compliance
    : TransientBatchBuildCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class multi_database_daemon_compliance
    : MultiDatabaseDaemonCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class daemon_error_handling_compliance
    : DaemonErrorHandlingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
