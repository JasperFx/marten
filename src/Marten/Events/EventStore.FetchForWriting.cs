#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten.Events.Fetching;
using Marten.Events.Projections;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Internal.Storage;
using Marten.Storage;
using Marten.Linq.QueryHandlers;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Events;

[UnconditionalSuppressMessage("Trimming", "IL2090",
    Justification = "Class-level: generic class type-argument flow on the aggregator / storage instantiation. Types preserved at the projection-registration boundary.")]
internal partial class EventStore
{
    public Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
    {
        var plan = FindFetchPlan<T, TId>();
        return plan.FetchForWriting(_session, id, false, cancellation);
    }

    public Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, long expectedVersion,
        CancellationToken cancellation = default)
        where T : class where TId : notnull
    {
        var plan = FindFetchPlan<T, TId>();
        return plan.FetchForWriting(_session, id, expectedVersion, cancellation);
    }

    public Task<IEventStream<T>> FetchForExclusiveWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
    {
        var plan = FindFetchPlan<T, TId>();
        return plan.FetchForWriting(_session, id, true, cancellation);
    }

    public ValueTask<T?> FetchLatest<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
    {
        var plan = FindFetchPlan<T, TId>();
        return plan.FetchForReading(_session, id, cancellation);
    }

    // FetchForWriting<T> and FetchForExclusiveWriting<T> over a Guid or string id are EventOperationsBase's
    // (jasperfx#1047), reaching the fetch plan through FetchForWritingCore. The natural-key overloads above
    // stay here: they are where the stores differ in substance.

    public ValueTask<T?> FetchLatest<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, Guid>();
        return plan.FetchForReading(_session, id, cancellation);
    }

    public ValueTask<T?> FetchLatest<T>(string id, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, string>();
        return plan.FetchForReading(_session, id, cancellation);
    }

    public ValueTask<T?> ProjectLatest<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, Guid>();
        return plan.ProjectLatest(_session, id, cancellation);
    }

    public ValueTask<T?> ProjectLatest<T>(string id, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, string>();
        return plan.ProjectLatest(_session, id, cancellation);
    }

    public async ValueTask<T?> ProjectLatestForCommit<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, Guid>();
        if (_session.WorkTracker.TryFindStream(id, _store.Events.TenantToMatch(_session), out var stream))
        {
            prepareEventsAsTheCommitWill(stream);
        }

        return await plan.ProjectLatest(_session, id, cancellation).ConfigureAwait(false);
    }

    public async ValueTask<T?> ProjectLatestForCommit<T>(string id, CancellationToken cancellation = default) where T : class
    {
        if (IsNaturalKeyIdentity<T, string>(((IMartenSession)_session).Options))
        {
            throw new InvalidOperationException(
                $"ProjectLatestForCommit() takes the stream's id, and '{id}' is the natural key of {typeof(T).FullNameInCode()}, " +
                "which cannot be resolved to the stream's pending events before the session commits. Pass the stream's " +
                "id instead, such as the Id of the stream FetchForWriting() returned.");
        }

        var plan = FindFetchPlan<T, string>();
        if (_session.WorkTracker.TryFindStream(id, _store.Events.TenantToMatch(_session), out var stream))
        {
            prepareEventsAsTheCommitWill(stream);
        }

        return await plan.ProjectLatest(_session, id, cancellation).ConfigureAwait(false);
    }

    private static readonly long _postgresEpochTicks = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private void prepareEventsAsTheCommitWill(StreamAction stream)
    {
        if (stream.Events.Count == 0) return;

        var events = _store.Events;
        if (events.AppendMode == EventAppendMode.Quick)
        {
            throw new InvalidOperationException(
                $"ProjectLatestForCommit() cannot be used with {nameof(EventAppendMode)}.{nameof(EventAppendMode.Quick)}, " +
                "where the database assigns each event's timestamp when the session commits. Use " +
                $"{nameof(EventAppendMode)}.{nameof(EventAppendMode.QuickWithServerTimestamps)} or " +
                $"{nameof(EventAppendMode)}.{nameof(EventAppendMode.Rich)}, or ProjectLatest() if the event metadata is not needed.");
        }

        long currentVersion;
        if (stream.ActionType == StreamActionType.Start)
        {
            currentVersion = 0;
        }
        else if (stream.ExpectedVersionOnServer is { } expectedVersion)
        {
            currentVersion = expectedVersion;
        }
        else
        {
            throw new InvalidOperationException(
                $"ProjectLatestForCommit() cannot know the versions of the events pending for stream '{(object?)stream.Key ?? stream.Id}' " +
                "until the session commits. Use FetchForWriting(), StartStream(), or Append() with an expected version.");
        }

        // The commit prepares a ForTenant() session's events against the session SaveChangesAsync() runs on, and
        // its own PrepareEvents() keeps the versions, timestamps and metadata this one assigns
        var committing = _session;
        while (committing is NestedTenantSession nested)
        {
            committing = (DocumentSessionBase)nested.Parent;
        }

        stream.TenantId ??= committing.TenantId;

        // GlobalEventAppenderDecorator moves a global aggregate's stream to the default tenant before the appender
        // prepares it. Doing that here would also move the session's own lookup of the stream, so only the
        // metadata context it leads to is used
        var commitTenantId = events.EventAppender is GlobalEventAppenderDecorator global && global.Matches(stream)
            ? StorageConstants.DefaultTenantId
            : stream.TenantId;

        stream.PrepareEvents(currentVersion, events, new Queue<long>(),
            TenantPropagation.MetadataContextFor(committing, stream, commitTenantId));

        committing.WorkTracker.PinVersionForCommit(stream, currentVersion);

        foreach (var @event in stream.Events)
        {
            // Npgsql writes this as infinity and reads it back unchanged
            if (@event.Timestamp == DateTimeOffset.MaxValue) continue;

            // Npgsql writes a timestamptz as whole microseconds since 2000-01-01 by integer division, so the stored
            // value is truncated toward 2000, on either side of it
            @event.Timestamp = @event.Timestamp.AddTicks(-((@event.Timestamp.UtcTicks - _postgresEpochTicks) % 10));
        }
    }

}

public interface IAggregateFetchPlan<TDoc, in TId> where TDoc : notnull
{
    ProjectionLifecycle Lifecycle { get; }

    Task<IEventStream<TDoc>> FetchForWriting(DocumentSessionBase session, TId id, bool forUpdate,
        CancellationToken cancellation = default);

    Task<IEventStream<TDoc>> FetchForWriting(DocumentSessionBase session, TId id, long expectedStartingVersion,
        CancellationToken cancellation = default);

    ValueTask<TDoc?> FetchForReading(DocumentSessionBase session, TId id, CancellationToken cancellation);

    /// <summary>
    ///     Fetch the projected aggregate including any uncommitted events in the session.
    ///     Nothing is stored in the session.
    /// </summary>
    ValueTask<TDoc?> ProjectLatest(DocumentSessionBase session, TId id, CancellationToken cancellation);

    Task<bool> StreamForReading(DocumentSessionBase session, TId id, Stream destination, CancellationToken cancellation);

    /// <summary>
    ///     Write the latest aggregate's JSON to <paramref name="destination" /> from any session (#6330). A
    ///     query session has no pending events and nothing to write back, so that is the aggregate as the
    ///     committed events leave it.
    /// </summary>
    /// <remarks>
    ///     Marten's own plans implement this. The default, for a custom plan written before 10.4, hands a
    ///     document session to <see cref="StreamForReading(DocumentSessionBase, TId, Stream, CancellationToken)" />
    ///     and, for a query session, serializes what the plan's read-only
    ///     <see cref="BuildQueryHandler(QuerySession, TId)" /> returns.
    /// </remarks>
    Task<bool> StreamForReading(QuerySession session, TId id, Stream destination, CancellationToken cancellation)
    {
        return session is DocumentSessionBase documentSession
            ? StreamForReading(documentSession, id, destination, cancellation)
            : streamFromQuerySessionAsync(this, session, id, destination, cancellation);
    }

    private static async Task<bool> streamFromQuerySessionAsync(IAggregateFetchPlan<TDoc, TId> plan,
        QuerySession session, TId id, Stream destination, CancellationToken cancellation)
    {
        await session.Database.EnsureStorageExistsAsync(typeof(IEvent), cancellation).ConfigureAwait(false);
        if (plan.Lifecycle != ProjectionLifecycle.Live)
        {
            await session.Database.EnsureStorageExistsAsync(typeof(TDoc), cancellation).ConfigureAwait(false);
        }

        var aggregate = await session.ExecuteHandlerAsync(plan.BuildQueryHandler(session, id), cancellation)
            .ConfigureAwait(false);
        if (aggregate == null) return false;

        using var buffer = new Services.PooledByteBufferWriter();
        session.Serializer.WriteTo(buffer, aggregate);
        await destination.WriteAsync(buffer.WrittenMemory, cancellation).ConfigureAwait(false);
        return true;
    }

    // These two methods are for batching
    IQueryHandler<IEventStream<TDoc>> BuildQueryHandler(QuerySession session, TId id,
        long expectedStartingVersion);

    IQueryHandler<IEventStream<TDoc>> BuildQueryHandler(QuerySession session, TId id, bool forUpdate);

    IQueryHandler<TDoc?> BuildQueryHandler(QuerySession session, TId id);
}

public interface IEventIdentityStrategy<in TId>
{
    Task<IEventStorage> EnsureEventStorageExists<T>(DocumentSessionBase session, CancellationToken cancellation);

    /// <summary>
    ///     #6330: the same from any session, so a fetch plan can read from a query session. Marten's own strategy
    ///     implements it; the default only accepts a document session.
    /// </summary>
    Task<IEventStorage> EnsureEventStorageExists<T>(QuerySession session, CancellationToken cancellation)
    {
        return session is DocumentSessionBase documentSession
            ? EnsureEventStorageExists<T>(documentSession, cancellation)
            : throw new NotSupportedException(
                $"{GetType().FullNameInCode()} cannot read events from a query session. Implement EnsureEventStorageExists<T>(QuerySession, CancellationToken).");
    }

    void BuildCommandForReadingVersionForStream(bool isGlobal, ICommandBuilder builder, TId id, bool forUpdate);

    IEventStream<TDoc> StartStream<TDoc>(TDoc? document, DocumentSessionBase session, TId id,
        CancellationToken cancellation) where TDoc : class;

    IEventStream<TDoc> AppendToStream<TDoc>(TDoc? document, DocumentSessionBase session, TId id, long version,
        CancellationToken cancellation) where TDoc : class;

    IQueryHandler<IReadOnlyList<IEvent>> BuildEventQueryHandler(bool isGlobal, TId id, IEventStorage eventStorage,
        ISqlFragment? filter = null);

    IQueryHandler<IReadOnlyList<IEvent>> BuildEventQueryHandler(bool isGlobal, TId id,
        ISqlFragment? filter = null);
}
