using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Rebuilding by identity from a projection's slice index (jasperfx#1571), and a whole composite projection stage by stage
 * (jasperfx#1573). JasperFx 3.44.
 */

/// <summary>jasperfx#1571: each member of a composite with <c>UseSliceIndex()</c> has a slice index table of its own.</summary>
public class composite_slice_index_compliance
    : CompositeSliceIndexCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>jasperfx#1571: the identities and their events are read from <c>mt_slice_index_*</c>.</summary>
public class rebuild_by_identity_from_slice_index_compliance
    : RebuildByIdentityFromSliceIndexCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>jasperfx#1571: a new version copies the rows of the version before it, from table to table.</summary>
public class slice_index_carry_over_compliance
    : SliceIndexCarryOverCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     jasperfx#1573: what the members hand to later stages is in <c>mt_rebuild_output</c> and <c>mt_rebuild_input</c>.
/// </summary>
public class composite_rebuild_by_identity_compliance
    : CompositeRebuildByIdentityCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>jasperfx#1573: the same under Marten's quick append mode.</summary>
public class quick_append_composite_rebuild_by_identity_compliance
    : CompositeRebuildByIdentityCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;
