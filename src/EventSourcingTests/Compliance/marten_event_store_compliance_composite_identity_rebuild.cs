using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/// <summary>jasperfx#1573: one document of a composite's member is rebuilt while the composite runs.</summary>
public class composite_identity_rebuild_compliance
    : CompositeIdentityRebuildCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>jasperfx#1573: the same under Marten's quick append mode.</summary>
public class quick_append_composite_identity_rebuild_compliance
    : CompositeIdentityRebuildCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;
