#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Linq;

namespace Marten.Events;

/// <summary>
/// Marten's read-side event-store API.
/// </summary>
/// <remarks>
/// Marten 9 dedupe pillar: the database-agnostic surface now lives in
/// <see cref="JasperFx.Events.IQueryEventStore"/>. This interface adds the
/// Marten-specific LINQ-returning methods (<c>QueryRawEventDataOnly</c>,
/// <c>QueryAllRawEvents</c>) that return <see cref="IMartenQueryable{T}"/>. The read-only
/// Dynamic Consistency Boundary tag queries (<c>EventsExistAsync</c>, <c>QueryByTagsAsync</c>,
/// <c>AggregateByTagsAsync</c>) are inherited from <see cref="JasperFx.Events.IQueryEventStore"/>
/// (jasperfx#1350, JasperFx 3.21.1, #6235), so a query session can read by tags as a document
/// session can.
/// </remarks>
public interface IQueryEventStore : JasperFx.Events.IQueryEventStore
{
    /// <summary>
    ///     Query directly against ONLY the raw event data. Use IQuerySession.Query() for aggregated documents!
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    IMartenQueryable<T> QueryRawEventDataOnly<T>() where T : notnull;

    /// <summary>
    ///     Query directly against the raw event data across all event types.
    /// </summary>
    /// <returns></returns>
    IMartenQueryable<IEvent> QueryAllRawEvents();

    /// <summary>
    ///     Stream the raw JSON of the latest projected aggregate T by id directly to a destination stream.
    ///     This avoids any deserialization/serialization round-trip when the aggregate is stored inline or
    ///     the async projection is caught up. Returns true if found, false if not found.
    /// </summary>
    /// <remarks>
    ///     #6330: available from a query session as well as a document session, so a read-only endpoint
    ///     can take <see cref="IQuerySession" />. A query session has no pending events, so it reads the
    ///     aggregate as the committed events leave it.
    /// </remarks>
    /// <returns>True if the aggregate was found and written to the destination stream</returns>
    Task<bool> StreamLatestJson<T>(Guid id, Stream destination, CancellationToken cancellation = default) where T : class;

    /// <summary>
    ///     Stream the raw JSON of the latest projected aggregate T by string id directly to a destination
    ///     stream. Returns true if found, false if not found. See
    ///     <see cref="StreamLatestJson{T}(Guid, Stream, CancellationToken)" />.
    /// </summary>
    Task<bool> StreamLatestJson<T>(string id, Stream destination, CancellationToken cancellation = default) where T : class;
}
