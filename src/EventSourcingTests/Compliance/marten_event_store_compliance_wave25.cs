using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 25 -- DCB stream-identity tags and single-tag projections (JasperFx 3.25, jasperfx#1419 / #1420).
 */

/// <summary>
///     jasperfx#1419. <c>RegisterTagType&lt;T&gt;().AsStreamIdentity()</c>: a DCB boundary appends an event to the stream its
///     stream-identity tag keys. Marten's boundary is the shared <c>EventBoundary&lt;T&gt;</c>, so the routing and the startup
///     validation come with the JasperFx bump.
/// </summary>
public class dcb_stream_identity_tag_compliance
    : DcbStreamIdentityTagCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     jasperfx#1420. Marten's <c>SingleTagProjection</c> in both identity forms, <c>[AggregateByTag]</c> documents and
///     <c>Advanced.RebuildSingleTagAsync&lt;T&gt;</c>. The identity-less facts skip: every Marten document needs an identity.
/// </summary>
public class single_tag_projection_compliance
    : SingleTagProjectionCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
