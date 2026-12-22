using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Compliance;

/*
 * JasperFx 3.35.0 (jasperfx#1474, jasperfx#1471): document suites ported from tests Marten, Polecat and Fisher each
 * kept by hand. Each pins its own schema and shares the collection for the same reason as the rest: every suite
 * wipes document data before each test. The OR-predicate facts for soft deletes and conjoined tenancy ride in the
 * existing soft_delete_compliance and document_conjoined_tenancy_compliance enrolments.
 */

/// <summary>
/// jasperfx#1474. Replaces most of PatchingTests.Patching.patching_api and Bug_6361_an_empty_patch_is_a_no_op; the facts
/// that hold docs samples or assert Marten-only behaviour stay there.
/// </summary>
[Collection(DocumentComplianceCollection.Name)]
public class patching_compliance: PatchingCompliance<MartenDocumentComplianceFixture>
{
    private static readonly Dictionary<string, string> KnownGaps = new()
    {
        // marten#6383: Remove with the default RemoveFirst removes every match in a primitive array
        [nameof(remove_takes_the_first_match_by_default)] = "marten#6383",
        // marten#6384: Insert into a member absent from the stored JSON leaves it absent
        [nameof(insert_into_an_absent_member)] = "marten#6384"
    };

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(KnownGaps);
    }
}

/// <summary>
/// jasperfx#1471. Replaces the non-nullable-id classes in ValueTypeTests.StrongTypedId (int, long and string), apart
/// from their identity-map, dirty-checking, bulk-insert, IsOneOf and wrong-type facts. The nullable-id classes and
/// check_exists_with_strong_typed_ids stay: Marten has a separate path for nullable ids.
/// </summary>
[Collection(DocumentComplianceCollection.Name)]
public class strong_typed_document_id_compliance: StrongTypedDocumentIdCompliance<MartenDocumentComplianceFixture>
{
    // marten#6382: Contains over an array of int- or string-backed strong-typed ids throws InvalidCastException
    private static readonly Dictionary<string, string> KnownGaps = new()
    {
        [nameof(an_int_backed_identity_in_a_captured_collection)] = "marten#6382",
        [nameof(a_string_backed_identity_in_a_captured_collection)] = "marten#6382"
    };

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        MartenComplianceKnownGaps.SkipIfKnownGap(KnownGaps);
    }
}

/// <summary>jasperfx#1471. Overlaps CombGuidIdGenerationTests and hilo_tests.</summary>
[Collection(DocumentComplianceCollection.Name)]
public class document_identity_assignment_compliance: DocumentIdentityAssignmentCompliance<MartenDocumentComplianceFixture>;

/// <summary>
/// jasperfx#1471. Replaces DocumentDbTests.HierarchicalStorage.delete_by_where_for_hierarchy_Tests, most of
/// Bug_1484_store_overloads_Tests and LinqTests.Bugs.Bug_997. persist_and_load_for_hierarchy_Tests stays for its
/// identity-map assertions.
/// </summary>
[Collection(DocumentComplianceCollection.Name)]
public class document_hierarchy_compliance: DocumentHierarchyCompliance<MartenDocumentComplianceFixture>;
