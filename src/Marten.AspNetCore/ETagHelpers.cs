using System;
using JasperFx.Events.AspNetCore;
using Microsoft.AspNetCore.Http;

namespace Marten.AspNetCore;

/// <summary>
/// Formatting and matching HTTP ETags for the streaming result types (<see cref="StreamOne{T}"/>,
/// <see cref="StreamAggregate{T}"/>, <see cref="StreamAggregateByKey{T, TKey}"/>). Since marten#6478 these forward to
/// the <see cref="HttpETags"/> Marten shares with Polecat and Fisher in JasperFx.Events.AspNetCore.
/// </summary>
internal static class ETagHelpers
{
    /// <summary>
    /// Format a Marten document's <c>mt_version</c> (a <see cref="Guid"/>) as a quoted
    /// strong ETag value, e.g. <c>"3f2504e0-4f89-11d3-9a0c-0305e82c3301"</c>.
    /// </summary>
    public static string Format(Guid version) => HttpETags.Format(version);

    /// <summary>
    /// Format an event stream's version (a <see cref="long"/>) as a quoted strong ETag
    /// value, e.g. <c>"17"</c>.
    /// </summary>
    public static string Format(long version) => HttpETags.Format(version);

    /// <summary>
    /// Checks whether the incoming request's <c>If-None-Match</c> header contains a value
    /// that matches <paramref name="etag"/>. Handles the wildcard (<c>*</c>), multiple
    /// comma-separated values, and weak (<c>W/</c> or <c>w/</c>) validators by comparing the underlying
    /// opaque tag. An empty tag never matches.
    /// </summary>
    public static bool IfNoneMatchMatches(HttpContext context, string etag) => HttpETags.IfNoneMatchMatches(context, etag);
}
