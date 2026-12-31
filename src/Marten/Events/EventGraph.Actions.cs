using System;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Marten.Events.Daemon.Internals;
using Marten.Internal.Sessions;

namespace Marten.Events;

public partial class EventGraph
{
    /// <summary>
    ///     #6031: the tenant a pending stream has to belong to before an append in this session joins it.
    ///     Under conjoined tenancy two tenants can each own a stream with the same id, and
    ///     <c>ForTenant()</c> shares the parent session's work tracker, so matching on the id alone put one
    ///     tenant's events in the other's stream. Null, matching any tenant, otherwise.
    /// </summary>
    internal string? TenantToMatch(DocumentSessionBase session)
    {
        return TenancyStyle == TenancyStyle.Conjoined ? session.TenantId : null;
    }

    /// <summary>
    ///     The slices of a daemon's page run side by side, and their projection code can append through
    ///     <c>operations.Events</c> into one batch. Its streams are guarded then; a session's are not (marten#6557).
    /// </summary>
    private static object? streamLockOf(DocumentSessionBase session)
        => session.WorkTracker is ProjectionUpdateBatch batch ? batch.StreamLock : null;

    private static void addStream(DocumentSessionBase session, StreamAction stream)
    {
        var gate = streamLockOf(session);
        if (gate == null)
        {
            session.WorkTracker.Streams.Add(stream);
            return;
        }

        lock (gate)
        {
            session.WorkTracker.Streams.Add(stream);
        }
    }

    internal StreamAction Append(DocumentSessionBase session, Guid stream, params object[] events)
    {
        EnsureAsGuidStorage(session);

        if (stream == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(stream), "Cannot use an empty Guid as the stream id");
        }

        // 9.0 (#4375): manual loop avoids the Select/iterator + per-call closure allocation
        // (the previous lambda captured `stream` so the closure object was created per Append).
        var wrapped = new IEvent[events.Length];
        for (var i = 0; i < events.Length; i++)
        {
            var e = BuildEvent(events[i]);
            e.StreamId = stream;
            wrapped[i] = e;
        }

        var gate = streamLockOf(session);
        if (gate == null) return appendTo(session, stream, wrapped);

        lock (gate)
        {
            return appendTo(session, stream, wrapped);
        }
    }

    private StreamAction appendTo(DocumentSessionBase session, Guid stream, IEvent[] wrapped)
    {
        if (session.WorkTracker.TryFindStream(stream, TenantToMatch(session), out var eventStream))
        {
            eventStream.AddEvents(wrapped);
        }
        else
        {
            eventStream = StreamAction.Append(stream, wrapped);
            eventStream.TenantId = session.TenantId;

            session.WorkTracker.Streams.Add(eventStream);
        }

        return eventStream;
    }

    internal StreamAction Append(DocumentSessionBase session, string stream, params object[] events)
    {
        EnsureAsStringStorage(session);

        if (stream.IsEmpty())
        {
            throw new ArgumentOutOfRangeException(nameof(stream), "The stream key cannot be null or empty");
        }

        // 9.0 (#4375): see EventGraph.Append(Guid …) above — manual loop, no Select/closure.
        var wrapped = new IEvent[events.Length];
        for (var i = 0; i < events.Length; i++)
        {
            var e = BuildEvent(events[i]);
            e.StreamKey = stream;
            wrapped[i] = e;
        }

        var gate = streamLockOf(session);
        if (gate == null) return appendTo(session, stream, wrapped);

        lock (gate)
        {
            return appendTo(session, stream, wrapped);
        }
    }

    private StreamAction appendTo(DocumentSessionBase session, string stream, IEvent[] wrapped)
    {
        if (session.WorkTracker.TryFindStream(stream, TenantToMatch(session), out var eventStream))
        {
            eventStream.AddEvents(wrapped);
        }
        else
        {
            eventStream = StreamAction.Append(stream, wrapped);
            eventStream.TenantId = session.TenantId;
            session.WorkTracker.Streams.Add(eventStream);
        }

        return eventStream;
    }

    internal StreamAction StartStream(DocumentSessionBase session, Type? aggregateType, Guid id, params object[] events)
    {
        EnsureAsGuidStorage(session);

        if (id == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "Cannot use an empty Guid as the stream id");
        }


        var stream = StreamAction.Start(this, id, events);
        stream.TenantId = session.TenantId;
        stream.AggregateType = aggregateType;
        addStream(session, stream);

        return stream;
    }

    internal StreamAction StartEmptyStream(DocumentSessionBase session, Guid id, params object[] events)
    {
        EnsureAsGuidStorage(session);

        if (id == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "Cannot use an empty Guid as the stream id");
        }

        var stream = new StreamAction(id, StreamActionType.Start) { TenantId = session.TenantId };

        addStream(session, stream);

        return stream;
    }

    internal StreamAction StartEmptyStream(DocumentSessionBase session, string key, params object[] events)
    {
        EnsureAsStringStorage(session);

        if (key.IsEmpty())
        {
            throw new ArgumentOutOfRangeException(nameof(key), "Cannot use an empty or null string as the stream key");
        }


        var stream = new StreamAction(key, StreamActionType.Start) { TenantId = session.TenantId };

        addStream(session, stream);

        return stream;
    }

    internal StreamAction StartStream(DocumentSessionBase session, string streamKey, Type? aggregateType,
        params object[] events)
    {
        EnsureAsStringStorage(session);

        if (streamKey.IsEmpty())
        {
            throw new ArgumentOutOfRangeException(nameof(streamKey), "The stream key cannot be null or empty");
        }


        var stream = StreamAction.Start(this, streamKey, events);
        stream.AggregateType = aggregateType;
        stream.TenantId = session.TenantId;

        addStream(session, stream);

        return stream;
    }
}
