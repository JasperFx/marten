using System;
using System.Collections.Generic;
using JasperFx.Events.ComplianceTests;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Compliance;

/// <summary>
///     jasperfx#1091 / marten#5827. A compliance suite can never be left out of this assembly silently:
///     every leaf suite has a concrete subclass closed over Marten's fixture, or an excuse with a reason.
/// </summary>
public class compliance_suite_inventory
{
    [Fact]
    public void every_event_store_compliance_suite_is_enrolled_or_excused()
    {
        ComplianceSuiteInventory.AssertEnrolled(typeof(compliance_suite_inventory).Assembly,
            new MartenComplianceFixture(), new Dictionary<Type, string>
            {
                [typeof(BackfillCompliance<,,>)] =
                    "Marten does not run projection backfills yet (marten#5632): a version-bumped single-stream "
                    + "projection writes a new table, so Marten has to keep the old one for a projection that "
                    + "declares a backfill first. SupportsBackfills stays false until then",
                [typeof(CompositeKeepUnchangedMembersCompliance<,,>)] =
                    "New in JasperFx 3.15.0 (jasperfx#684). Marten does not keep unchanged composite members across "
                    + "a rebuild yet: its composite teardown still tears down every member rather than asking "
                    + "CompositeProjection.MembersToTearDownAsync, and its compliance builder does not implement "
                    + "KeepUnchangedMembers(). That is the adoption marten#5247 tracks; "
                    + "SupportsKeepingUnchangedCompositeMembers stays false until then",
                [typeof(ProjectionRolloutCompliance<,,>)] =
                    "New in JasperFx 3.40.0 (jasperfx#1504, StartWhenReleased). Marten's side is marten#6421, held "
                    + "until the KeepPriorVersion work is reviewed; until it lands Marten's projection graph keeps "
                    + "CanStoreRollouts false and refuses StartWhenReleased at startup. SupportsProjectionRollouts "
                    + "stays false until then"
            });
    }

    [Fact]
    public void every_document_compliance_suite_is_enrolled_or_excused()
    {
        ComplianceSuiteInventory.AssertEnrolled(typeof(compliance_suite_inventory).Assembly,
            new MartenDocumentComplianceFixture(), new Dictionary<Type, string>
            {
                [typeof(DocumentSearchCompliance<>)] =
                    "Enrolled in Marten.PgVector.Tests (pgvector_document_search_compliance), which has the "
                    + "pgvector image the suite needs; this assembly runs against plain PostgreSQL"
            });
    }
}
