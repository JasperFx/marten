#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.EventStorage;
using Marten.Events.Daemon.Parking;
using Marten.Events.Daemon.Rebuilds;
using Marten.Events.Operations;
using Marten.Events.Daemon.Progress;
using Marten.Internal.Sessions;
using Marten.Services;
using Marten.Storage;
using Microsoft.Extensions.Logging;

using Marten.Internal;

namespace Marten.Events.Daemon.Internals;

internal class ProjectionBatch: IProjectionBatch<IDocumentOperations, IQuerySession>
{
    private readonly DocumentSessionBase _session;
    private readonly ProjectionUpdateBatch _batch;
    private readonly ShardExecutionMode _mode;
    private readonly IEventStorage _eventStorage;

    public ProjectionBatch(DocumentSessionBase session, ProjectionUpdateBatch batch, ShardExecutionMode mode)
    {
        _session = session;
        _batch = batch;
        _mode = mode;
        _eventStorage = session.EventStorage();
    }

    public async ValueTask RecordProgress(EventRange range)
    {
        // jasperfx#1321: a page of a rebuild by identity holds some identities' whole history, not a stretch of the
        // sequence, so it moves no progression. The rebuild sets it to its ceiling once, at the end.
        if (!range.WritesProgression) return;

        if (range.SequenceFloor == 0)
        {
            // marten#6005: the first position of a shard with a range of the streams
            if (FenceUnslicedShard.IsNeededFor(range.ShardName))
            {
                var events = ((IMartenSession)_session).Options.EventGraph;
                await _batch.Queue.PostAsync(new FenceUnslicedShard(events, range.ShardName)).ConfigureAwait(false);
                await _batch.Queue.PostAsync(new AssertShardLayout(events, range.ShardName,
                    _mode == ShardExecutionMode.Rebuild)).ConfigureAwait(false);
            }

            await _batch.Queue.PostAsync(new InsertProjectionProgress(((IMartenSession)_session).Options.EventGraph, range)).ConfigureAwait(false);
        }
        else
        {
            await _batch.Queue.PostAsync(new UpdateProjectionProgress(((IMartenSession)_session).Options.EventGraph, range)).ConfigureAwait(false);
        }
    }

    // marten#6003: the parked row and the slice index rows ride the batch, so they commit with its progression

    public void ParkIdentity(ParkedIdentity parked)
    {
        ArgumentNullException.ThrowIfNull(parked);
        _batch.Queue.Post(new ParkIdentityOperation(((IMartenSession)_session).Options.EventGraph, parked));
    }

    public void UnparkIdentity(ParkedIdentityKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _batch.Queue.Post(new UnparkIdentityOperation(((IMartenSession)_session).Options.EventGraph, key));
    }

    public void AppendSliceIndex(SliceIndexRows rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Entries.Count == 0) return;

        _batch.Queue.Post(new AppendSliceIndexOperation(((IMartenSession)_session).Options.EventGraph, rows));
    }

    // marten#6518: a page of a rebuild by identity leaves the queue in the transaction that writes its documents
    public void CompleteRebuildIdentities(RebuildByIdentityPlan plan, IReadOnlyList<RebuildIdentityOutcome> outcomes)
    {
        _batch.Queue.Post(new CompleteRebuildIdentitiesOperation(((IMartenSession)_session).Options.EventGraph, plan,
            outcomes));
    }

    public async Task ExecuteAsync(CancellationToken token)
    {
        await _batch.WaitForCompletion().ConfigureAwait(false);
        await _session.ExecuteBatchAsync(_batch, token).ConfigureAwait(true);
    }

    // The events that a slice raises in a stream it started come here one by one, and UpdateStreamVersion always follows with
    // all of them, also for a single event. They wait for it, so that they all take the same way.
    public void QuickAppendEventWithVersion(StreamAction action, IEvent @event)
    {
    }

    // JasperFx.Events numbered the events from the count of events in the slice. But a slice leaves out the events its
    // projection doesn't take, skipped ones and those behind the page (marten#6549), so that count is thrown away and the
    // version comes from the stream's row.
    public void UpdateStreamVersion(StreamAction action)
    {
        // marten#6395: under UseTenantPartitionedEvents mt_quick_append_events draws the seq_id from the tenant's own sequence
        if (events.UseTenantPartitionedEvents)
        {
            action.ExpectedVersionOnServer = null;
            QuickAppendEvents(action);
            return;
        }

        appendOneByOne(action, events.UseArchivedStreamPartitioning && archives(action));
    }

    private void appendOneByOne(StreamAction action, bool archived)
    {
        foreach (var @event in action.Events)
        {
            // Not used, but the operation refuses an event without a version. JasperFx.Events only counts in a new stream.
            if (@event.Version == 0) @event.Version = 1;

            _batch.Queue.Post(((ClosedShapeEventDocumentStorage)_eventStorage).AppendRaisedEvent(action, @event));
        }

        // The insert of each event moved the stream's version already, but it doesn't write tags (marten#6553)
        EventTagOperations.QueueTagOperationsByEventId(events, action, action.TenantId ?? _session.TenantId,
            _batch.Queue.Post);

        moveDcbTagVersions(action);

        if (archived) warnOfArchivedEvents(action);
    }

    // marten#6555
    private void moveDcbTagVersions(StreamAction action)
        => EventTagOperations.CollectDcbVersionBumps(events, action, action.TenantId ?? _session.TenantId,
            _batch.CollectDcbVersionBump);

    private EventGraph events => ((IMartenSession)_session).Options.EventGraph;

    private bool archives(StreamAction action)
        => _batch.Archives(events.TenancyStyle == TenancyStyle.Conjoined ? action.TenantId ?? _session.TenantId : null,
            events.StreamIdentity == StreamIdentity.AsGuid ? action.Id : action.Key!);

    private int _warned;

    private void warnOfArchivedEvents(StreamAction action)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 1) return;

        var options = ((IMartenSession)_session).Options;
        var logger = options.DotNetLogger ?? options.LogFactory?.CreateLogger<ProjectionBatch>();
        logger?.LogWarning(
            "A projection raised {EventTypes} in a stream that the same page of events archives. With UseArchivedStreamPartitioning, such an event is stored as archived, so asynchronous projections and subscriptions don't get it. This is logged once per page",
            string.Join(", ", action.Events.Select(x => x.EventTypeName).Distinct()));
    }

    public void QuickAppendEvents(StreamAction action)
    {
        // marten#6554: mt_quick_append_events refuses an archived stream. But a projection may raise a last event in the
        // stream that its page archives, so those events go one by one, as in a stream that began in the page.
        if (archives(action))
        {
            appendOneByOne(action, events.UseArchivedStreamPartitioning);
            return;
        }

        var op = _eventStorage.QuickAppendEvents(action);

        // marten#6003: the quick append writes every registered tag type's column, and reads them from the event
        // graph, which QuickEventAppender sets and this path didn't. With any DCB tag type registered, a side
        // effect that appended events from an async projection failed the batch with a NullReferenceException.
        if (op is QuickAppendEventsOperationBase quickAppend)
        {
            quickAppend.Events ??= events;
        }

        _batch.Queue.Post(op);

        // The function takes one tag of each type per event in the tag tables, see #5265
        if (events.DcbStorageMode != DcbStorageMode.HStore)
        {
            EventTagOperations.QueueSurplusTagOperationsByEventId(events, action, action.TenantId ?? _session.TenantId,
                _batch.Queue.Post);
        }

        moveDcbTagVersions(action);
    }

    public async Task PublishMessageAsync(object message, string tenantId)
    {
        var batch = await _batch.CurrentMessageBatch(_session).ConfigureAwait(false);

        // TODO -- need to pass through the tenant id
        await batch.PublishAsync(message, tenantId).ConfigureAwait(false);
    }

    /// <summary>
    ///     Metadata-aware overload matching
    ///     <see cref="IProjectionBatch.PublishMessageAsync(object, MessageMetadata)"/>.
    ///     Forwards to the underlying <see cref="IMessageSink"/> implementation with
    ///     full metadata so downstream consumers (e.g. Wolverine's
    ///     MartenToWolverineMessageBatch) can map it to their native delivery
    ///     options (correlation id, causation id, headers, user name).
    /// </summary>
    public async Task PublishMessageAsync(object message, MessageMetadata metadata)
    {
        var batch = await _batch.CurrentMessageBatch(_session).ConfigureAwait(false);
        await batch.PublishAsync(message, metadata).ConfigureAwait(false);
    }

    public IDocumentOperations SessionForTenant(string tenantId)
    {
        if (tenantId.IsEmpty() || tenantId == StorageConstants.DefaultTenantId)
        {
            var sessionOptions = SessionOptions.ForDatabase(_session.Database);
            sessionOptions.Tracking = _session.TrackingMode;

            return new ProjectionDocumentSession((DocumentStore)_session.DocumentStore, _batch,
                sessionOptions, _mode);
        }

        var forDatabase = SessionOptions.ForDatabase(tenantId, _session.Database);
        forDatabase.Tracking = _session.TrackingMode;

        return new ProjectionDocumentSession((DocumentStore)_session.DocumentStore, _batch,
            forDatabase, _mode);
    }

    public IProjectionStorage<TDoc, TId> ProjectionStorageFor<TDoc, TId>(string tenantId) where TId : notnull where TDoc : notnull
    {
        var session = SessionForTenant(tenantId);
        var storage = _session.StorageFor<TDoc, TId>();
        return new ProjectionStorage<TDoc, TId>((DocumentSessionBase)session, storage);
    }

    public IProjectionStorage<TDoc, TId> ProjectionStorageFor<TDoc, TId>() where TDoc : notnull where TId : notnull
    {
        var storage = _session.StorageFor<TDoc, TId>();
        return new ProjectionStorage<TDoc, TId>(_session, storage);
    }

    private bool _wasDisposed;

    public async ValueTask DisposeAsync()
    {
        if (_wasDisposed) return;

        await _session.DisposeAsync().ConfigureAwait(false);
        await _batch.DisposeAsync().ConfigureAwait(false);

        _wasDisposed = true;
    }
}
