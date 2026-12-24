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

/// <summary>
///     #6330: the fetch plans and the stream identity strategies live on the read-side event store, so a query
///     session can stream the latest aggregate (<see cref="StreamLatestJson{T}(Guid, Stream, CancellationToken)" />)
///     through the same plans a document session uses. A document session's <see cref="EventStore" /> inherits them.
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2090",
    Justification = "Class-level: generic class type-argument flow on the aggregator / storage instantiation. Types preserved at the projection-registration boundary.")]
internal partial class QueryEventStore: IEventIdentityStrategy<Guid>, IEventIdentityStrategy<string>
{
    // 9.0 (#4374): cache fetch plans by a small readonly struct key with stable
    // RuntimeTypeHandle-based hashing rather than a value tuple. The ImHashMap node
    // comparison would otherwise route through ValueTuple<,>.Equals which compares
    // Type references via object.Equals + boxes; this dedicated key uses reference
    // equality directly and combines the two RuntimeTypeHandle hashes for the lookup.
    private readonly struct AggregateFetchKey: IEquatable<AggregateFetchKey>
    {
        public readonly Type Aggregate;
        public readonly Type Id;

        public AggregateFetchKey(Type aggregate, Type id)
        {
            Aggregate = aggregate;
            Id = id;
        }

        public bool Equals(AggregateFetchKey other) => Aggregate == other.Aggregate && Id == other.Id;
        public override bool Equals(object? obj) => obj is AggregateFetchKey other && Equals(other);
        public override int GetHashCode() =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Aggregate),
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Id));
    }

    private ImHashMap<AggregateFetchKey, object> _fetchStrategies = ImHashMap<AggregateFetchKey, object>.Empty;

    Task<IEventStorage> IEventIdentityStrategy<Guid>.EnsureEventStorageExists<T>(
        DocumentSessionBase session, CancellationToken cancellation)
        => ((IEventIdentityStrategy<Guid>)this).EnsureEventStorageExists<T>((QuerySession)session, cancellation);

    async Task<IEventStorage> IEventIdentityStrategy<Guid>.EnsureEventStorageExists<T>(
        QuerySession session, CancellationToken cancellation)
    {
        var selector = _store.Events.EnsureAsGuidStorage(_session);
        await session.Database.EnsureStorageExistsAsync(typeof(IEvent), cancellation).ConfigureAwait(false);

        return selector;
    }

    IEventStream<TDoc> IEventIdentityStrategy<Guid>.StartStream<TDoc>(TDoc? document, DocumentSessionBase session,
        Guid id, CancellationToken cancellation) where TDoc : class
    {
        // #6094: a stream this session already started (an earlier fetch of the same new stream, or a refused
        // batch the caller is retrying) gets the same action, or the session would start it twice
        if (!session.WorkTracker.TryFindStream(id, _store.Events.TenantToMatch(session), out var action)
            || action.ActionType != StreamActionType.Start)
        {
            action = _store.Events.StartEmptyStream(session, id);
        }

        action.AggregateType = typeof(TDoc);
        action.ExpectedVersionOnServer = 0;

        return new EventStream<TDoc>(session, _store.Events, id, document, cancellation, action);
    }

    IEventStream<TDoc> IEventIdentityStrategy<Guid>.AppendToStream<TDoc>(TDoc? document, DocumentSessionBase session,
        Guid id, long version, CancellationToken cancellation) where TDoc : class
    {
        var action = session.Events.Append(id);
        action.ExpectedVersionOnServer = version;
        return new EventStream<TDoc>(session, _store.Events, id, document, cancellation, action);
    }

    IQueryHandler<IReadOnlyList<IEvent>> IEventIdentityStrategy<Guid>.BuildEventQueryHandler(bool isGlobal, Guid id,
        IEventStorage selector, ISqlFragment? filter = null)
    {
        var statement = new EventStatement(selector, _store.Options.EventGraph) { StreamId = id, TenantId = isGlobal ? StorageConstants.DefaultTenantId : _tenant.TenantId};
        if (filter != null)
        {
            statement.Filters = [filter];
        }

        return new ListQueryHandler<IEvent>(statement, selector);
    }

    IQueryHandler<IReadOnlyList<IEvent>> IEventIdentityStrategy<Guid>.BuildEventQueryHandler(bool isGlobal, Guid id,
        ISqlFragment? filter)
    {
        var selector = _store.Events.EnsureAsGuidStorage(_session);
        var statement = new EventStatement(selector, _store.Options.EventGraph) { StreamId = id, TenantId = isGlobal ? StorageConstants.DefaultTenantId : _tenant.TenantId };
        if (filter != null)
        {
            statement.Filters = [filter];
        }

        return new ListQueryHandler<IEvent>(statement, selector);
    }

    IQueryHandler<IReadOnlyList<IEvent>> IEventIdentityStrategy<string>.BuildEventQueryHandler(bool isGlobal, string id,
        ISqlFragment? filter)
    {
        var selector = _store.Events.EnsureAsStringStorage(_session);
        var statement = new EventStatement(selector, _store.Options.EventGraph) { StreamKey = id, TenantId = isGlobal ? StorageConstants.DefaultTenantId : _tenant.TenantId };
        if (filter != null)
        {
            statement.Filters = [filter];
        }

        return new ListQueryHandler<IEvent>(statement, selector);
    }

    Task<IEventStorage> IEventIdentityStrategy<string>.EnsureEventStorageExists<T>(
        DocumentSessionBase session, CancellationToken cancellation)
        => ((IEventIdentityStrategy<string>)this).EnsureEventStorageExists<T>((QuerySession)session, cancellation);

    async Task<IEventStorage> IEventIdentityStrategy<string>.EnsureEventStorageExists<T>(
        QuerySession session, CancellationToken cancellation)
    {
        var selector = _store.Events.EnsureAsStringStorage(_session);
        await session.Database.EnsureStorageExistsAsync(typeof(IEvent), cancellation).ConfigureAwait(false);

        return selector;
    }

    IEventStream<TDoc> IEventIdentityStrategy<string>.StartStream<TDoc>(TDoc? document, DocumentSessionBase session,
        string id, CancellationToken cancellation) where TDoc : class
    {
        // #6094: see the Guid overload
        if (!session.WorkTracker.TryFindStream(id, _store.Events.TenantToMatch(session), out var action)
            || action.ActionType != StreamActionType.Start)
        {
            action = _store.Events.StartEmptyStream(session, id);
        }

        action.AggregateType = typeof(TDoc);
        action.ExpectedVersionOnServer = 0;

        return new EventStream<TDoc>(session, _store.Events, id, document, cancellation, action);
    }

    IEventStream<TDoc> IEventIdentityStrategy<string>.AppendToStream<TDoc>(TDoc? document,
        DocumentSessionBase session, string id, long version, CancellationToken cancellation) where TDoc : class
    {
        var action = session.Events.Append(id);
        action.ExpectedVersionOnServer = version;
        return new EventStream<TDoc>(session, _store.Events, id, document, cancellation, action);
    }

    IQueryHandler<IReadOnlyList<IEvent>> IEventIdentityStrategy<string>.BuildEventQueryHandler(bool isGlobal, string id,
        IEventStorage selector, ISqlFragment? filter = null)
    {
        var statement = new EventStatement(selector, _store.Options.EventGraph) { StreamKey = id, TenantId = isGlobal ? StorageConstants.DefaultTenantId : _tenant.TenantId };
        if (filter != null)
        {
            statement.Filters = [filter];
        }

        return new ListQueryHandler<IEvent>(statement, selector);
    }

    public Task<bool> StreamLatestJson<T>(Guid id, Stream destination, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, Guid>();
        return plan.StreamForReading(_session, id, destination, cancellation);
    }

    public Task<bool> StreamLatestJson<T>(string id, Stream destination, CancellationToken cancellation = default) where T : class
    {
        var plan = FindFetchPlan<T, string>();
        return plan.StreamForReading(_session, id, destination, cancellation);
    }

    /// <summary>
    ///     GH-6322: stream the raw JSON of the latest aggregate by any key <c>FetchLatest&lt;T, TId&gt;</c> takes: a
    ///     stream id, a strong-typed identifier wrapping one, or a natural key. Returns false when the key names no
    ///     stream. Used by Marten.AspNetCore's <c>WriteLatest&lt;T, TKey&gt;</c>.
    /// </summary>
    internal Task<bool> StreamLatestJson<T, TKey>(TKey key, Stream destination, CancellationToken cancellation = default)
        where T : class where TKey : notnull
    {
        var plan = FindFetchPlan<T, TKey>();
        return plan.StreamForReading(_session, key, destination, cancellation);
    }

    /// <summary>
    ///     GH-6322: the stream a key addresses and its version, or null when the key names no stream, for
    ///     Marten.AspNetCore's <c>StreamAggregate&lt;T, TKey&gt;</c> to derive its ETag from.
    /// </summary>
    internal async Task<ResolvedStream?> ResolveStreamAsync<T, TKey>(TKey key, CancellationToken cancellation = default)
        where T : class where TKey : notnull
    {
        if (FindFetchPlan<T, TKey>() is IResolvesStreamByKey<TKey> resolver)
        {
            return await resolver.ResolveStreamAsync(_session, key, cancellation).ConfigureAwait(false);
        }

        // Otherwise the key is the stream id itself
        var state = key switch
        {
            Guid id => await FetchStreamStateAsync(id, cancellation).ConfigureAwait(false),
            string id => await FetchStreamStateAsync(id, cancellation).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(key),
                $"{typeof(TKey).FullNameInCode()} does not identify a stream of {typeof(T).FullNameInCode()}")
        };

        return state == null ? null : new ResolvedStream(key, state.Version);
    }

    internal IAggregateFetchPlan<TDoc, TId> FindFetchPlan<TDoc, TId>() where TDoc : class where TId : notnull
    {
        var options = ((IMartenSession)_session).Options;

        // #5344: only assert the store's stream identity when TId is actually being used to address
        // a *stream*. A [NaturalKey] whose type happens to be Guid or string is not a stream id, and
        // asserting here refused a primitive `string` natural key on a Guid-identity store outright
        // (EventGraph.GuidIdentityMismatchMessage) before any planner got a look at it. A wrapped
        // natural key never hit this because it is neither Guid
        // nor string, which is why only the primitive case was broken.
        if (!IsNaturalKeyIdentity<TDoc, TId>(options))
        {
            if (typeof(TId) == typeof(Guid))
            {
                options.EventGraph.EnsureAsGuidStorage(_session);
            }
            else if (typeof(TId) == typeof(string))
            {
                options.EventGraph.EnsureAsStringStorage(_session);
            }
            // else: natural key type — event storage initialization deferred to the plan
        }

        // Use (TDoc, TId) as cache key to support both stream id and natural key lookups
        var cacheKey = new AggregateFetchKey(typeof(TDoc), typeof(TId));
        if (_fetchStrategies.TryFind(cacheKey, out var stored))
        {
            return (IAggregateFetchPlan<TDoc, TId>)stored;
        }

        var plan = determineFetchPlan<TDoc, TId>(options);

        _fetchStrategies = _fetchStrategies.AddOrUpdate(cacheKey, plan);

        return plan;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "ValueTypeInfo.UnWrapper<TOuter, TInner>() uses FastExpressionCompiler only when dynamic code is supported. Under Native AOT it takes a reflective fallback, and its own warning message calls the warning conservative.")]
    private IAggregateFetchPlan<TDoc, TId> determineFetchPlan<TDoc, TId>(StoreOptions options) where TDoc : class where TId : notnull
    {
        // Every fetch API comes through here, session and batch alike. A null key can never match a
        // stream, and the caller already knows when it has one, so TKey? is refused rather than quietly
        // treated as TKey. The notnull constraint only warns for Nullable<T>.
        if (Nullable.GetUnderlyingType(typeof(TId)) is { } underlying)
        {
            throw new ArgumentException(
                $"{typeof(TDoc).FullNameInCode()} cannot be fetched by {typeof(TId).FullNameInCode()}. Fetch by {underlying.FullNameInCode()} instead, and handle a null value before fetching.");
        }

        // For natural key types, try natural key planners first before attempting the cast to
        // IEventIdentityStrategy<TId>. #5344: a natural key is usually a wrapper (neither Guid nor
        // string), but it can also be a primitive `string` on a Guid-identity store — in which case
        // it still is not a stream identifier, so it belongs on this branch too.
        if (IsNaturalKeyIdentity<TDoc, TId>(options) ||
            (typeof(TId) != typeof(Guid) && typeof(TId) != typeof(string)))
        {
            // Auto-discover natural key from [NaturalKey] attribute on the aggregate type
            // BEFORE iterating planners, so the projection is registered and available
            tryAutoRegisterNaturalKeyProjection<TDoc, TId>(options, _session.Database);

            foreach (var planner in options.Projections.allPlanners())
            {
                // Pass null identity - natural key planners don't use it
                if (planner.TryMatch<TDoc, TId>(null!, options, _session.Providers, out var naturalKeyPlan))
                {
                    return naturalKeyPlan;
                }
            }

            // #5144: not a natural key, but possibly a strong-typed identifier wrapping the stream
            // identity -- PaymentId(Guid), InvoiceId(string) and friends. That *is* the stream id,
            // so unwrap it and reuse the plan for the underlying type rather than inventing a
            // parallel one. Only Guid and string backings can address a stream.
            var valueType = options.TryFindValueType(typeof(TId));
            if (valueType != null)
            {
                if (valueType.SimpleType == typeof(Guid))
                {
                    return new UnwrappedIdentityFetchPlan<TDoc, TId, Guid>(
                        FindFetchPlan<TDoc, Guid>(), valueType.UnWrapper<TId, Guid>());
                }

                if (valueType.SimpleType == typeof(string))
                {
                    return new UnwrappedIdentityFetchPlan<TDoc, TId, string>(
                        FindFetchPlan<TDoc, string>(), valueType.UnWrapper<TId, string>());
                }

                throw new InvalidOperationException(
                    $"The strong-typed identifier {typeof(TId).FullNameInCode()} wraps {valueType.SimpleType.FullNameInCode()}, which cannot identify an event stream. Only Guid and string backed identifiers are supported here.");
            }
        }
        else
        {
            foreach (var planner in options.Projections.allPlanners())
            {
                if (planner.TryMatch<TDoc, TId>((IEventIdentityStrategy<TId>)this, options, _session.Providers, out var plan))
                {
                    return plan;
                }
            }
        }

        throw new InvalidOperationException(
            $"Unable to determine a fetch plan for aggregate {typeof(TDoc).FullNameInCode()}. Is there a valid single stream aggregation projection for this type?");
    }

    /// <summary>
    /// #5344: is <typeparamref name="TId"/> the aggregate's <em>natural</em> key rather than its
    /// stream identifier?
    /// </summary>
    /// <remarks>
    /// The store's own stream identity always wins, so on a string-identity store
    /// <c>FetchLatest&lt;T, string&gt;(value)</c> addresses the stream and never the natural key,
    /// exactly as it did before. What this adds is the other half: on a Guid-identity store a
    /// <c>string</c> cannot possibly name a stream, so a <c>[NaturalKey] string</c> is the only
    /// thing it can mean. Falls back to probing the attribute directly because the natural key
    /// projection may not be registered yet — <see cref="tryAutoRegisterNaturalKeyProjection{TDoc,TId}"/>
    /// runs later, inside <see cref="determineFetchPlan{TDoc,TId}"/>.
    /// </remarks>
    internal static bool IsNaturalKeyIdentity<TDoc, TId>(StoreOptions options)
        where TDoc : class where TId : notnull
    {
        var streamIdentityType = options.EventGraph.StreamIdentity == StreamIdentity.AsGuid
            ? typeof(Guid)
            : typeof(string);

        if (typeof(TId) == streamIdentityType)
        {
            return false;
        }

        if (options.Projections.TryFindAggregate(typeof(TDoc), out var projection))
        {
            return NaturalKeyFetchPlanner.FindNaturalKey(projection, typeof(TId)) != null;
        }

        // The aggregate may declare its key as TKey?, which is the TKey key
        return FindNaturalKeyProperty<TDoc>() is { } property &&
               NaturalKeyDefinition.KeyTypeOf(property.PropertyType) == typeof(TId);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Aggregate types reaching the fetch planners are preserved at the projection-registration boundary.")]
    private static PropertyInfo? FindNaturalKeyProperty<TDoc>() =>
        typeof(TDoc).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => p.GetCustomAttribute<NaturalKeyAttribute>() is { SourceProjection: null });

    /// <summary>
    /// Auto-discovers a natural key from [NaturalKey] attribute on the aggregate type
    /// and registers an Inline snapshot projection if no projection exists yet.
    /// This enables FetchForWriting with natural keys on self-aggregating types
    /// without requiring explicit projection registration.
    /// </summary>
    /// <returns>True if a projection was newly registered</returns>
    private static bool tryAutoRegisterNaturalKeyProjection<TDoc, TId>(StoreOptions options, IMartenDatabase database)
        where TDoc : class where TId : notnull
    {
        // Skip if a projection is already registered for this aggregate type
        if (options.Projections.TryFindAggregate(typeof(TDoc), out _))
        {
            // #6404: another fetch registered it at runtime and may still be inside the lock, between publishing the
            // projection and resetting the schema checks. Until that reset the IEvent check still says the storage
            // exists, so this fetch would query the natural key table before anything created it (42P01). Taking
            // the lock waits for that registration to finish; the schema itself is then created (or waited for,
            // behind Weasel's migration lock) by this fetch's own EnsureStorageExistsAsync(typeof(IEvent)).
            if (options.Projections.WasRegisteredAtRuntime(typeof(TDoc)))
            {
                lock (options.Projections.RuntimeRegistrationLock)
                {
                }
            }

            return false;
        }

        var naturalKeyProp = FindNaturalKeyProperty<TDoc>();

        // A TKey? property is the TKey key
        if (naturalKeyProp == null ||
            NaturalKeyDefinition.KeyTypeOf(naturalKeyProp.PropertyType) != typeof(TId))
        {
            return false;
        }

        // #6298: the check and the registration are one step, so two concurrent first fetches register one
        // projection between them. The registration publishes a new Projections.All (appendProjectionSource), which
        // readers on other threads pick up without a lock, and the next save rebuilds the inline projections from it.
        lock (options.Projections.RuntimeRegistrationLock)
        {
            if (options.Projections.TryFindAggregate(typeof(TDoc), out _))
            {
                return false;
            }

            // #6404: marked before the projection is published, so a fetch that sees the projection sees this too
            options.Projections.MarkRegisteredAtRuntime(typeof(TDoc));

            // Register an Inline snapshot projection so the natural key infrastructure
            // (natural key table, inline projection, NaturalKeyFetchPlanner) all activate
            options.Projections.Snapshot<TDoc>(SnapshotLifecycle.Inline);

            options.Projections.AfterRuntimeRegistrationForTesting?.Invoke(typeof(TDoc));

            // The projection adds a NaturalKeyTable to the IEvent feature schema. Reset the schema existence checks
            // so EnsureStorageExistsAsync(typeof(IEvent)) re-evaluates and creates the natural key table. #6404: inside
            // the lock, so a fetch that found the projection waits for this before it can query the table.
            if (database is MartenDatabase martenDb)
            {
                martenDb.ResetSchemaExistenceChecks();
            }

            return true;
        }
    }
    public void BuildCommandForReadingVersionForStream(bool isGlobal, ICommandBuilder builder, Guid streamId,
        bool forUpdate)
    {
        builder.Append("select version from ");
        builder.Append(_store.Events.DatabaseSchemaName);
        builder.Append('.');
        builder.Append("mt_streams where id = ");
        builder.AppendParameter(streamId);

        if (_store.Events.TenancyStyle == TenancyStyle.Conjoined && !isGlobal)
        {
            builder.Append(" and tenant_id = ");
            builder.AppendParameter(builder.TenantId);
        }

        if (forUpdate)
        {
            builder.Append(" for update");
        }
    }

    public void BuildCommandForReadingVersionForStream(bool isGlobal, ICommandBuilder builder, string streamKey,
        bool forUpdate)
    {
        builder.Append("select version from ");
        builder.Append(_store.Events.DatabaseSchemaName);
        builder.Append('.');
        builder.Append("mt_streams where id = ");
        builder.AppendParameter(streamKey);

        if (_store.Events.TenancyStyle == TenancyStyle.Conjoined && !isGlobal)
        {
            builder.Append(" and tenant_id = ");
            builder.AppendParameter(builder.TenantId);
        }

        if (forUpdate)
        {
            builder.Append(" for update");
        }
    }
}
