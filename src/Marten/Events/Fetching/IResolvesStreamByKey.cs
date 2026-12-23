#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Marten.Internal.Sessions;

namespace Marten.Events.Fetching;

/// <summary>
/// GH-6322: the stream a key that is not itself a <c>Guid</c> or <c>string</c> stream id names, with that stream's
/// version. Lets Marten.AspNetCore's <c>StreamAggregate&lt;T, TKey&gt;</c> derive its ETag from the same stream it
/// then writes.
/// </summary>
/// <param name="StreamId">The stream's <c>Guid</c> id or <c>string</c> key</param>
/// <param name="Version">The stream's current version</param>
internal readonly record struct ResolvedStream(object StreamId, long Version);

/// <summary>
/// GH-6322: a fetch plan addressed by a natural key or a strong-typed identifier, which can say which stream the key
/// names without reading the aggregate.
/// </summary>
internal interface IResolvesStreamByKey<in TKey> where TKey : notnull
{
    /// <summary>
    /// The live stream <paramref name="key"/> names in the session's tenant, or null when it names none.
    /// </summary>
    Task<ResolvedStream?> ResolveStreamAsync(QuerySession session, TKey key, CancellationToken cancellation);
}
