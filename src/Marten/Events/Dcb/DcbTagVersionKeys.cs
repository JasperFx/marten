#nullable enable
using JasperFx;
using Marten.Storage;

namespace Marten.Events.Dcb;

/// <summary>
/// #5887: the <c>mt_dcb_tag_version.tag_table</c> discriminator for a per-event-type version.
/// </summary>
/// <remarks>
/// A tag value's versions share one table: the tag type's table suffix keys the version every
/// event carrying the value moves, and <c>{suffix}:{event type name}</c> keys the one only events
/// of that type move. Tag table suffixes are SQL identifiers and never contain a colon, so the two
/// can never collide, and no schema change is needed for the second kind.
/// </remarks>
internal static class DcbTagVersionKeys
{
    public static string ForEventType(string tagTableSuffix, string eventTypeName)
        => tagTableSuffix + ":" + eventTypeName;

    /// <summary>
    /// #6485: the <c>mt_dcb_tag_version.tenant_id</c> of a tag version. Under conjoined tenancy it is the tenant
    /// the events are stored under. Otherwise the events are not divided by tenant, and a tag read returns the
    /// same events whatever tenant the session was opened for, so every version row is <c>*DEFAULT*</c>'s.
    /// Keying them by the session's tenant let two sessions of different tenant ids read the same events
    /// through a boundary, append, and both commit.
    /// </summary>
    /// <remarks>
    /// A store written before #6485 has rows under other tenant ids. They are no longer read or moved. A
    /// boundary that finds no <c>*DEFAULT*</c> row captures "no row", and an append from this release creates
    /// the row, so the boundary still conflicts with it. During a rolling deployment an append from a node on
    /// the previous release moves only its own tenant id's row, and a boundary on a new node does not see it.
    /// </remarks>
    public static string TenantFor(EventGraph events, string tenantId)
        => events.TenancyStyle == TenancyStyle.Conjoined ? tenantId : StorageConstants.DefaultTenantId;
}
