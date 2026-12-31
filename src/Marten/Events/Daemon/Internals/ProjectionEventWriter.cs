#nullable enable
using System;
using System.Linq;
using System.Threading;
using JasperFx.Events;
using Marten.EventStorage;
using Marten.Events.Operations;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Storage;
using Microsoft.Extensions.Logging;

namespace Marten.Events.Daemon.Internals;

/// <summary>
/// Stores the events that the daemon's page appends: those a projection raises through side effects, and those that a
/// projection or subscription appends through <c>operations.Events</c> (marten#6557, marten#6558). Both take one way, with
/// the stream's version from its row, tags, tag versions, the tenant's sequence and a stream that the page archives.
/// </summary>
internal class ProjectionEventWriter
{
    private readonly DocumentSessionBase _session;
    private readonly ProjectionUpdateBatch _batch;
    private readonly IEventStorage _eventStorage;
    private int _warned;

    public ProjectionEventWriter(DocumentSessionBase session, ProjectionUpdateBatch batch)
    {
        _session = session;
        _batch = batch;
        _eventStorage = session.EventStorage();
    }

    private EventGraph events => ((IMartenSession)_session).Options.EventGraph;

    private string tenantOf(StreamAction action) => action.TenantId ?? _session.TenantId;

    // JasperFx.Events numbered the events from the count of events in the slice. But a slice leaves out the events its
    // projection doesn't take, skipped ones and those behind the page (marten#6549), so that count is thrown away and the
    // version comes from the stream's row.
    public void AppendBehindTheStream(StreamAction action, Action<Weasel.Storage.IStorageOperation> post)
    {
        // marten#6395: under UseTenantPartitionedEvents mt_quick_append_events draws the seq_id from the tenant's own sequence
        if (events.UseTenantPartitionedEvents)
        {
            action.ExpectedVersionOnServer = null;
            QuickAppendEvents(action, post);
            return;
        }

        appendOneByOne(action, events.UseArchivedStreamPartitioning && archives(action), post);
    }

    /// <summary>
    /// marten#6557: a stream that a projection or a subscription starts with <c>operations.Events.StartStream()</c>. Its
    /// row is inserted with version 0, so that an id that exists already fails as in a session, and the events go
    /// behind it like any other.
    /// </summary>
    public void StartStream(StreamAction action, Action<Weasel.Storage.IStorageOperation> post)
    {
        action.Version = 0;
        post(_eventStorage.InsertStream(action));
        AppendBehindTheStream(action, post);
    }

    private void appendOneByOne(StreamAction action, bool archived, Action<Weasel.Storage.IStorageOperation> post)
    {
        foreach (var @event in action.Events)
        {
            // Not used, but the operation refuses an event without a version. JasperFx.Events only counts in a new stream.
            if (@event.Version == 0) @event.Version = 1;

            post(((ClosedShapeEventDocumentStorage)_eventStorage).AppendRaisedEvent(action, @event));
        }

        // The insert of each event moved the stream's version already, but it doesn't write tags (marten#6553)
        EventTagOperations.QueueTagOperationsByEventId(events, action, tenantOf(action), post);

        moveDcbTagVersions(action);

        if (archived) warnOfArchivedEvents(action);
    }

    // marten#6555
    private void moveDcbTagVersions(StreamAction action)
        => EventTagOperations.CollectDcbVersionBumps(events, action, tenantOf(action), _batch.CollectDcbVersionBump);

    private bool archives(StreamAction action)
        => _batch.Archives(events.TenancyStyle == TenancyStyle.Conjoined ? tenantOf(action) : null,
            events.StreamIdentity == StreamIdentity.AsGuid ? action.Id : action.Key!);

    private void warnOfArchivedEvents(StreamAction action)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 1) return;

        var options = ((IMartenSession)_session).Options;
        var logger = options.DotNetLogger ?? options.LogFactory?.CreateLogger<ProjectionBatch>();
        logger?.LogWarning(
            "A projection raised {EventTypes} in a stream that the same page of events archives. With UseArchivedStreamPartitioning, such an event is stored as archived, so asynchronous projections and subscriptions don't get it. This is logged once per page",
            string.Join(", ", action.Events.Select(x => x.EventTypeName).Distinct()));
    }

    public void QuickAppendEvents(StreamAction action, Action<Weasel.Storage.IStorageOperation> post)
    {
        // marten#6554: mt_quick_append_events refuses an archived stream. But a projection may raise a last event in the
        // stream that its page archives, so those events go one by one, as in a stream that began in the page.
        if (archives(action))
        {
            appendOneByOne(action, events.UseArchivedStreamPartitioning, post);
            return;
        }

        var op = _eventStorage.QuickAppendEvents(action);

        // marten#6003, marten#6558: the quick append writes every registered tag type's column, and reads them from the
        // event graph, which QuickEventAppender sets and the daemon didn't. With any DCB tag type registered, an append
        // from an async projection failed the batch with a NullReferenceException.
        if (op is QuickAppendEventsOperationBase quickAppend)
        {
            quickAppend.Events ??= events;
        }

        post(op);

        // The function takes one tag of each type per event in the tag tables, see #5265
        if (events.DcbStorageMode != DcbStorageMode.HStore)
        {
            EventTagOperations.QueueSurplusTagOperationsByEventId(events, action, tenantOf(action), post);
        }

        moveDcbTagVersions(action);
    }
}
