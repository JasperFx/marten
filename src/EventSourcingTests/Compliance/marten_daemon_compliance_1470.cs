using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * jasperfx#1470: the daemon contract tests Marten, Polecat and Fisher each kept a copy of, moved up into shared suites.
 *
 * - extended_progression_compliance replaces DaemonTests' Bug_5001_running_on_node_persisted (both facts),
 *   extended_progression_batch_write (all but the lock-convoy and xmin facts, which read Postgres internals),
 *   Bugs/Bug_6127_failure_before_the_first_commit (all but the two from-present subscription facts) and
 *   rebuild_mode_start_resumes_after_a_failure.
 * - high_water_advance_compliance replaces DaemonTests' Internals/high_water_advance_contract_tests (all but the
 *   Advanced overload fact).
 * - read_your_writes_compliance replaces DaemonTests' read_your_writes (all but the append-mode theory and the
 *   EventStorePosition text round trip).
 *
 * The Marten copies stay until JasperFx 3.35.0 ships and this enrolment has run green in CI.
 */

public class extended_progression_compliance
    : ExtendedProgressionCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class high_water_advance_compliance
    : HighWaterAdvanceCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

public class read_your_writes_compliance
    : ReadYourWritesCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
