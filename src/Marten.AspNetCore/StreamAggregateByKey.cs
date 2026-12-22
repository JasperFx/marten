using System;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;

namespace Marten.AspNetCore;

/// <summary>
/// Minimal-API / Wolverine.Http endpoint return value that streams the latest projected JSON of an
/// event-sourced aggregate, found by any key <c>FetchLatest&lt;T, TKey&gt;</c> takes, directly to the
/// <see cref="HttpContext.Response"/> (GH-6322). The key can be a natural key (<c>[NaturalKey]</c>),
/// a strong-typed identifier wrapping the stream id, or the stream id itself, and is resolved to its stream
/// exactly as <c>FetchLatest&lt;T, TKey&gt;</c> resolves it, including the session's tenant. Uses
/// <see cref="QueryableExtensions.WriteLatest{T, TKey}(Marten.Events.IQueryEventStore, TKey, HttpContext, string, int)"/>
/// under the hood.
/// <para>
/// Returns HTTP <c>404</c> if no live stream has the key (a null key included),
/// <see cref="OnFoundStatus"/> (default 200) if one does.
/// </para>
/// <para>
/// Use <see cref="StreamAggregate{T}"/> when the endpoint has the <c>Guid</c> or <c>string</c> stream id. This
/// form behaves the same way, ETag and <c>If-None-Match</c> included.
/// </para>
/// </summary>
/// <typeparam name="T">The aggregate type.</typeparam>
/// <typeparam name="TKey">The key type: a natural key, a strong-typed identifier, or <c>Guid</c> / <c>string</c>.</typeparam>
public sealed class StreamAggregate<T, TKey> : IResult, IEndpointMetadataProvider where T : class where TKey : notnull
{
    private readonly IQuerySession _session;
    private readonly TKey _key;

    /// <summary>
    /// Stream the latest aggregate state of type <typeparamref name="T"/> for the stream that
    /// <paramref name="key"/> names. Takes an <see cref="IQuerySession"/> or an <see cref="IDocumentSession"/>.
    /// </summary>
    public StreamAggregate(IQuerySession session, TKey key)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _key = key;
    }

    /// <summary>
    /// Status code written when the aggregate is found. Defaults to 200.
    /// </summary>
    public int OnFoundStatus { get; init; } = StatusCodes.Status200OK;

    /// <summary>
    /// Response content type. Defaults to <c>application/json</c>.
    /// </summary>
    public string ContentType { get; init; } = "application/json";

    /// <summary>
    /// Whether to emit an <c>ETag</c> response header derived from the version of the event stream the key
    /// names, and honor an incoming <c>If-None-Match</c> request header by responding <c>304 Not Modified</c>
    /// with an empty body when it matches. The key is resolved to its stream and that stream's version in one
    /// read before the aggregate is fetched, so a cache hit skips the aggregate work entirely, and the aggregate
    /// written is the one of the stream the ETag describes. Defaults to <c>true</c>.
    /// </summary>
    public bool EmitETag { get; init; } = true;

    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        if (httpContext == null) throw new ArgumentNullException(nameof(httpContext));

        if (!EmitETag)
        {
            await _session.Events.WriteLatest<T, TKey>(_key, httpContext, ContentType, OnFoundStatus)
                .ConfigureAwait(false);
            return;
        }

        var stream = await _session.Events.AsMartenEventStore()
            .ResolveStreamAsync<T, TKey>(_key, httpContext.RequestAborted).ConfigureAwait(false);

        if (stream == null)
        {
            httpContext.Response.StatusCode = 404;
            httpContext.Response.ContentLength = 0;
            return;
        }

        var etag = ETagHelpers.Format(stream.Value.Version);

        if (ETagHelpers.IfNoneMatchMatches(httpContext, etag))
        {
            httpContext.Response.StatusCode = StatusCodes.Status304NotModified;
            httpContext.Response.Headers["ETag"] = etag;
            httpContext.Response.ContentLength = 0;
            return;
        }

        httpContext.Response.Headers["ETag"] = etag;

        // The stream the ETag describes, by its id, rather than resolving the key a second time
        await (stream.Value.StreamId is Guid id
            ? _session.Events.WriteLatest<T>(id, httpContext, ContentType, OnFoundStatus)
            : _session.Events.WriteLatest<T>((string)stream.Value.StreamId, httpContext, ContentType, OnFoundStatus))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Populates endpoint metadata so OpenAPI correctly advertises a
    /// <c>200: T</c>, <c>304</c>, and <c>404</c> response for this endpoint.
    /// </summary>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));

        builder.Metadata.Add(new ProducesResponseTypeMetadata(
            StatusCodes.Status200OK, typeof(T), new[] { "application/json" }));
        builder.Metadata.Add(new ProducesResponseTypeMetadata(
            StatusCodes.Status304NotModified, typeof(void), Array.Empty<string>()));
        builder.Metadata.Add(new ProducesResponseTypeMetadata(
            StatusCodes.Status404NotFound, typeof(void), Array.Empty<string>()));
    }
}
