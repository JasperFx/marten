using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 23 -- DCB parity (JasperFx 3.21, jasperfx#1342 / #1343, marten#6225). Tag rules and [DcbTag] members now live
 * on JasperFx.Events' EventRegistry, and EventRegistry.ApplyEventTags is the one place every tag source is applied.
 */

/// <summary>
///     jasperfx#1343. <c>opts.Events.TagWith&lt;TEvent&gt;()</c> and <c>TagEventsBy()</c>, the shared rules Marten's
///     <c>IEventStoreOptions</c> forwards to, applied wherever an event is built.
/// </summary>
public class dcb_tag_rule_compliance
    : DcbTagRuleCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     jasperfx#1342. <c>[DcbTag]</c> members on event types, and the refusal of a tag of an unregistered type,
///     explicit or not (marten#6226).
/// </summary>
public class dcb_tag_attribute_compliance
    : DcbTagAttributeCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     <c>IdentityFromTag&lt;TTag&gt;()</c> multi-stream grouping inline, async and on a rebuild, and the startup
///     refusal of an unregistered tag type (marten#6226).
/// </summary>
public class dcb_identity_from_tag_compliance
    : DcbIdentityFromTagCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
