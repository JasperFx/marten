using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;

namespace EventSourcingTests.Compliance;

/*
 * Wave 22 -- the CritterWatch DCB diagnostics reads (JasperFx 3.20). The DcbConcurrencyException details of
 * jasperfx#1316 (marten#6209) are facts of the existing DcbTagQueryAndConsistencyCompliance suite, gated by
 * SupportsDcbConflictDetails.
 */

/// <summary>
///     marten#6210 / jasperfx#1318. <c>EventQuery.IncludeTags</c> and <c>QueryByTagsAsync(query, includeTags: true)</c>:
///     every returned event carries all of its tags, and an empty list when it has none.
/// </summary>
public class event_tag_read_compliance
    : EventTagReadCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     jasperfx#1317. <c>MartenDatabase.FetchTagValuesAsync</c>: a tag type's values, keyset-paged by value, with their
///     event counts and sequence spans.
/// </summary>
public class tag_value_listing_compliance
    : TagValueListingCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;

/// <summary>
///     marten#6214 / jasperfx#1322. The store-agnostic <c>IEventStore.RebuildSingleStreamAsync</c> by document type
///     or projection name, forwarded to <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c> and its three paths.
/// </summary>
public class single_stream_rebuild_compliance
    : SingleStreamRebuildCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>;
