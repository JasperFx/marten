#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Internal.Sessions;

namespace Marten.Events;

/// <summary>
///     How many streams and events a unit of work holds. #6470 / #6455: <c>SaveChangesAsync()</c> prepares the session's
///     events and queues their operations once, so an event appended after that point (by an inline projection, or by a
///     before-save listener) is never prepared: it was lost, or written without its timestamp and metadata. Comparing
///     the count before and after the code that runs there finds such an append, whichever call made it.
/// </summary>
internal readonly record struct PendingEventCount(int Streams, int Events)
{
    public static PendingEventCount Of(List<StreamAction> streams)
    {
        var events = 0;
        foreach (var stream in streams) events += stream.Events.Count;
        return new PendingEventCount(streams.Count, events);
    }

    /// <summary>
    ///     Apply the inline projections one at a time, and refuse the save when one of them appended events or started a
    ///     stream (#6470)
    /// </summary>
    public static async Task ApplyInlineProjectionsAsync(DocumentSessionBase session,
        IInlineProjection<IDocumentOperations>[] inlineProjections, CancellationToken token)
    {
        if (inlineProjections.Length == 0) return;

        // Issue #4481: only pass streams that actually have events. One array for every projection: the list cannot
        // change between them without the check below refusing the save, and an append from a projection is refused
        // with a message that says why rather than breaking an enumeration with "Collection was modified".
        var streams = session.WorkTracker.Streams.Where(x => x.Events.Count > 0).ToArray();
        var before = Of(session.WorkTracker.Streams);

        foreach (var projection in inlineProjections)
        {
            await projection.ApplyAsync(session, streams, token).ConfigureAwait(false);

            if (Of(session.WorkTracker.Streams) != before)
            {
                throw new InvalidOperationException(
                    $"Inline projection {describe(projection)} appended events or started an event stream while SaveChangesAsync() applied it. Marten prepares and writes a unit of work's events before it runs the inline projections, so events added by an inline projection would be lost (marten#6470). Append those events before calling SaveChangesAsync(), or run the projection Async and append them from RaiseSideEffects().");
            }
        }
    }

    private static string describe(object projection)
    {
        return projection is ProjectionBase { Name: { Length: > 0 } name }
            ? $"'{name}' ({projection.GetType().FullNameInCode()})"
            : projection.GetType().FullNameInCode();
    }
}
