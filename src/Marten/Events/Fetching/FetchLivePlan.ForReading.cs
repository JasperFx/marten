using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Linq.QueryHandlers;
using Weasel.Postgresql;

namespace Marten.Events.Fetching;

internal partial class FetchLivePlan<TDoc, TId>
{
    public async ValueTask<TDoc?> FetchForReading(DocumentSessionBase session, TId id, CancellationToken cancellation)
    {
        // Optimization for having called FetchForWriting, then FetchLatest on same session in short order
        if (((IMartenSession)session).Options.Events.UseIdentityMapForAggregates)
        {
            if (session.TryGetAggregateFromIdentityMap<IEventStream<TDoc>, TId>(id, out var stream))
            {
                var starting = stream.Aggregate;
                var appendedEvents = stream.Events;

                // #5225: the fold below can land on the very instance FetchForWriting registered for write-back,
                // which would then hold events its registered version says it does not, and the next fetch
                // would fold them a second time
                if (_cache != null && appendedEvents.Count > 0)
                {
                    session.AggregateWriteCache.Discard(cacheKeyFor(session, id));
                }

                var aggregate = await _aggregator.BuildAsync(appendedEvents, session, starting, id, _documentStorage, cancellation).ConfigureAwait(false);

                var foldedOntoFetchedInstance = starting != null && appendedEvents.Count > 0;
                if (foldedOntoFetchedInstance)
                {
                    session.EjectAggregateFromIdentityMap<IEventStream<TDoc>, TId>(id);
                }

                return aggregate;
            }
        }

        return await readLatest(session, id, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    ///     Fold the stream's committed events, which is all a query session (#6330) can see.
    /// </summary>
    private async ValueTask<TDoc?> readLatest(QuerySession session, TId id, CancellationToken cancellation)
    {
        var selector = await _identityStrategy.EnsureEventStorageExists<TDoc>(session, cancellation)
            .ConfigureAwait(false);

        var builder = new BatchBuilder{TenantId = session.TenantId};

        var handler = _identityStrategy.BuildEventQueryHandler(IsGlobal, id, selector);
        handler.ConfigureCommand(builder, session);

        // The reader is closed before the fold, see StreamRead
        IReadOnlyList<IEvent> events;
        await using (var reader =
                         await session.ExecuteReaderAsync(builder.Compile(), cancellation).ConfigureAwait(false))
        {
            events = await handler.HandleAsync(reader, session, cancellation).ConfigureAwait(false);
        }

        return await _aggregator.BuildAsync(events, session, default, id, _documentStorage, cancellation).ConfigureAwait(false);
    }

    public async ValueTask<TDoc?> ProjectLatest(DocumentSessionBase session, TId id, CancellationToken cancellation)
    {
        session.TryGetAggregateFromIdentityMap<IEventStream<TDoc>, TId>(id, out var streamFoldedByRead);

        var snapshot = await FetchForReading(session, id, cancellation).ConfigureAwait(false);

        var pendingEvents = FetchPlanHelper.FindPendingEvents<TId>(session, id);
        if (pendingEvents is { Count: > 0 } && !ReferenceEquals(pendingEvents, streamFoldedByRead?.Events))
        {
            // #5225: as above, the snapshot can be the instance registered for write-back
            if (_cache != null)
            {
                session.AggregateWriteCache.Discard(cacheKeyFor(session, id));
            }

            snapshot = await _aggregator.BuildAsync(pendingEvents, session, snapshot, id, _documentStorage, cancellation)
                .ConfigureAwait(false);
        }

        return snapshot;
    }

    public Task<bool> StreamForReading(DocumentSessionBase session, TId id, Stream destination,
        CancellationToken cancellation)
        => StreamForReading((QuerySession)session, id, destination, cancellation);

    public async Task<bool> StreamForReading(QuerySession session, TId id, Stream destination, CancellationToken cancellation)
    {
        var aggregate = session is DocumentSessionBase documentSession
            ? await FetchForReading(documentSession, id, cancellation).ConfigureAwait(false)
            : await readLatest(session, id, cancellation).ConfigureAwait(false);
        if (aggregate == null) return false;

        // Direct UTF-8 serialization into a pooled buffer then a single async write to
        // the destination stream. Previously: ToJson → string → UTF-8 GetBytes → write
        // (three allocations + a UTF-16↔UTF-8 round-trip per AspNetCore stream endpoint
        // response). Now: one serializer pass, one snapshot, one write.
        using var buffer = new Services.PooledByteBufferWriter();
        session.Serializer.WriteTo(buffer, aggregate);
        await destination.WriteAsync(buffer.WrittenMemory, cancellation).ConfigureAwait(false);
        return true;
    }

    public IQueryHandler<TDoc?> BuildQueryHandler(QuerySession session, TId id)
    {
        return new ReadOnlyQueryHandler(this, id);
    }

    public class ReadOnlyQueryHandler: IQueryHandler<TDoc?>
    {
        private readonly FetchLivePlan<TDoc, TId> _parent;
        private readonly TId _id;
        private readonly IQueryHandler<IReadOnlyList<IEvent>> _handler;

        public ReadOnlyQueryHandler(FetchLivePlan<TDoc, TId> parent, TId id)
        {
            _parent = parent;
            _id = id;

            _handler = parent._identityStrategy.BuildEventQueryHandler(parent.IsGlobal, id);
        }

        public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
        {
            _handler.ConfigureCommand(builder, session);
        }

        public async Task<TDoc?> HandleAsync(DbDataReader reader, IStorageSession session, CancellationToken token)
        {
            var events = await _handler.HandleAsync(reader, session, token).ConfigureAwait(false);
            return await _parent._aggregator.BuildAsync(events, (QuerySession)session, default, _id, _parent._documentStorage, token).ConfigureAwait(false);
        }

        public Task<int> StreamJson(Stream stream, DbDataReader reader, CancellationToken token)
        {
            throw new NotSupportedException();
        }
    }
}
