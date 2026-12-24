using System;
using System.Collections.Generic;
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
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Marten.Internal;
using Marten.Events.Aggregation;
using Marten.Events.Fetching;
using Marten.Internal.OpenTelemetry;
using Marten.Schema;
using Marten.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Events.Projections;

/// <summary>
///     Used to register projections with Marten
/// </summary>
public class ProjectionOptions: ProjectionGraph<IProjection, IDocumentOperations, IQuerySession>
{
    internal readonly IFetchPlanner[] _builtInPlanners =
        [new NaturalKeyFetchPlanner(), new InlineFetchPlanner(), new AsyncFetchPlanner(), new LiveFetchPlanner()];

    private readonly StoreOptions _options;

    /// <summary>
    ///     #6420: whether the rollout state of any projection or subscription of this store is ever stored.
    /// </summary>
    internal bool UsesRollouts => HasAnyWaitingForRelease() || KeepsAnyPriorVersion();

    /// <summary>
    ///     Register session listeners that will ONLY be applied within the asynchronous daemon updates.
    /// </summary>
    public readonly List<IChangeListener> AsyncListeners = new();

    internal ProjectionOptions(StoreOptions options): base(options.EventGraph, "marten")
    {
        _options = options;

        ActivitySource = MartenTracing.ActivitySource;

        // marten#6003 (10.0): a failing identity of an async projection parks instead of being skipped. Where it
        // can't park -- a multi-stream projection whose identities can only be found by scanning, an event or
        // flat-table projection, a composite -- the shard pauses instead. StoreOptions.RestoreV9Defaults() puts
        // skip back. JasperFx's own default stays skip, so this is Marten's choice, not the library's.
        Errors.ApplyErrors = ProjectionErrorAction.Park;
        Errors.SerializationErrors = ProjectionErrorAction.Park;
    }

    /// <summary>
    ///     The store these projections run in. Null until the <see cref="DocumentStore" /> is built.
    /// </summary>
    internal IEventStore<IDocumentOperations, IQuerySession>? EventStore { get; set; }

    /// <summary>
    ///     #6420: every async shard except those of versions that wait for their release, as far as this process has
    ///     seen. This, not <c>AllShards()</c>, is what runs and what can be waited for.
    /// </summary>
    internal IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> StartableShards()
        => EventStore?.StartableShards() ?? AllShards();

    /// <summary>
    ///     <see cref="StartableShards" />, including what another process has released in the meantime.
    /// </summary>
    internal async Task<IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>>> FetchStartableShardsAsync(
        CancellationToken token)
    {
        if (EventStore?.ProjectionRollouts is { } rollouts)
        {
            await rollouts.RefreshAsync(token).ConfigureAwait(false);
        }

        return StartableShards();
    }

    /// <summary>
    ///     Any custom or extended <see cref="IFetchPlanner" /> strategies for customizing
    ///     <c>FetchForWriting()</c> / <c>FetchLatest()</c> behavior.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Marten asks every planner in this list — in registration order — for a plan before falling back to
    ///     its four built-in planners (natural key, <c>Inline</c>, <c>Async</c>, <c>Live</c>). The first planner
    ///     whose <see cref="IFetchPlanner.TryMatch{TDoc,TId}" /> returns <see langword="true" /> wins, so a
    ///     custom planner can either handle an aggregate type the built-ins would not, or take one over from
    ///     them. Returning <see langword="false" /> for everything you do not recognize leaves Marten's
    ///     behavior completely unchanged.
    ///     </para>
    ///     <para>
    ///     The resolved plan is cached per <c>(TDoc, TId)</c> pair, so <see cref="IFetchPlanner.TryMatch{TDoc,TId}" />
    ///     is called once per aggregate type rather than once per fetch. Register planners during
    ///     <c>AddMarten()</c> configuration; adding one after the store is built has no effect on types that
    ///     have already been resolved.
    ///     </para>
    /// </remarks>
    public List<IFetchPlanner> FetchPlanners { get; } = new();

    /// <summary>
    ///     #4953: when true (the default), the async daemon's high water detection consults PostgreSQL
    ///     transaction evidence (pg_locks on the mt_events tables, open transactions in pg_stat_activity,
    ///     and pg_current_snapshot's in-progress list) before skipping a stale sequence gap, and holds
    ///     while a transaction that could still fill the gap appears to be alive — a slow concurrent
    ///     append is then waited out instead of having its events silently skipped. Set false to restore
    ///     the pre-#4953 wall-clock-only skipping.
    /// </summary>
    public bool UseTransactionEvidenceForGapSkipping { get; set; } = true;

    /// <summary>
    ///     #4953: escape hatch for the transaction-evidence hold above. When set, a stale sequence gap is
    ///     skipped once it has been stuck this long even if evidence says a transaction that could fill it
    ///     is still alive — trading potential event loss for guaranteed projection progress (e.g. against
    ///     leaked idle-in-transaction sessions). Null (the default) never knowingly skips past a live
    ///     appender; PostgreSQL's own idle_in_transaction_session_timeout is the recommended backstop.
    /// </summary>
    public TimeSpan? SkipStaleGapsDespiteLiveTransactionsAfter { get; set; }

    /// <summary>
    ///     #6309: opt in to late event detection, the async daemon's check of the sequence ranges the high water mark
    ///     skipped for events that commit there afterwards. Off by default. The skips are recorded in
    ///     <c>mt_high_water_skips</c> either way.
    /// </summary>
    /// <remarks>
    ///     When this is on, the node that runs the database's lead shard (the first of the store's async shards by
    ///     identity) checks the recorded gaps of every open skip once per <see cref="LateEventProbeInterval" />, at an
    ///     offset within the interval that differs per database, for <see cref="LateEventDetectionWindow" /> after the
    ///     skip. A late event is recorded in <c>mt_high_water_late_events</c>, logged as a warning, counted in the
    ///     <c>marten.daemon.late_events</c> metric, and folded into the async single-stream projections that handle it.
    ///     Stream compaction also waits for an open skip that could still hold a late event of the stream. With it off,
    ///     projections and subscriptions that were already past a late event never see it, as in 9.x. Requires
    ///     <c>Events.EnableAdvancedAsyncTracking</c>.
    /// </remarks>
    public bool EnableLateEventDetection { get; set; }

    /// <summary>
    ///     #6007: how long the async daemon keeps checking a sequence range the high water mark skipped for events
    ///     that commit late. Such an event is recorded in <c>mt_high_water_late_events</c>, logged as a warning and
    ///     counted in the <c>marten.daemon.late_events</c> metric, and the async single-stream projections that
    ///     handle it rebuild its stream. A range that is still empty after this long is not checked again.
    ///     Requires <see cref="EnableLateEventDetection" /> and <c>Events.EnableAdvancedAsyncTracking</c>. Default is
    ///     one hour.
    /// </summary>
    public TimeSpan LateEventDetectionWindow { get; set; } = 1.Hours();

    /// <summary>
    ///     #6007: how often the async daemon checks the skipped ranges described in
    ///     <see cref="LateEventDetectionWindow" /> when <see cref="EnableLateEventDetection" /> is on. Each database is
    ///     checked at its own offset within the interval. Default is 10 seconds.
    /// </summary>
    public TimeSpan LateEventProbeInterval { get; set; } = 10.Seconds();

    private TimeSpan? _highWaterSkipRetention = 7.Days();

    /// <summary>
    ///     #6312: how long the rows of <c>mt_high_water_skips</c> and <c>mt_high_water_late_events</c> are kept. Default
    ///     is 7 days. Set it to null to keep every row, as before 10.2.
    /// </summary>
    /// <remarks>
    ///     The node that runs the database's lead shard (the same node that owns late event detection) deletes, about
    ///     once an hour:
    ///     <list type="bullet">
    ///         <item>the skips closed longer ago than this. With <see cref="EnableLateEventDetection" /> off nothing
    ///         ever closes a skip or reads an open one, so skips recorded longer ago than this go too;</item>
    ///         <item>the late events detected longer ago than this, once every async single-stream projection of the
    ///         store has taken them in, and while no open skip still covers them.</item>
    ///     </list>
    ///     An open skip is never deleted while detection is on, so the compaction guard and the probe always see it.
    ///     A retention shorter than <see cref="LateEventDetectionWindow" /> is treated as the window. Requires
    ///     <c>Events.EnableAdvancedAsyncTracking</c>, without which nothing is recorded.
    /// </remarks>
    public TimeSpan? HighWaterSkipRetention
    {
        get => _highWaterSkipRetention;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    "HighWaterSkipRetention must be positive, or null to keep every row.");
            }

            _highWaterSkipRetention = value;
        }
    }

    private readonly List<long> _ignoredGapDetectionLockKeys = new();

    /// <summary>
    ///     #5791: tell the async daemon's gap detection that a session holding this advisory lock key only holds
    ///     the lock and never appends events, so it is not a possible reserver of a sequence gap. Use this for a
    ///     connection that sits "idle in transaction" holding a transaction-scoped advisory lock, like Wolverine's
    ///     transaction-scoped durability pass lock. Without it, gap detection holds behind that session until it
    ///     ends. A session that has written anything is never ruled out, whatever lock it holds.
    /// </summary>
    /// <param name="lockKey">
    ///     The full 64-bit advisory lock key, exactly as passed to <c>pg_advisory_xact_lock(bigint)</c>. A negative
    ///     <c>int</c> key is the same negative <c>long</c>.
    /// </param>
    public void IgnoreAdvisoryLockHoldersForGapDetection(long lockKey)
    {
        if (!_ignoredGapDetectionLockKeys.Contains(lockKey))
        {
            _ignoredGapDetectionLockKeys.Add(lockKey);
        }
    }

    /// <summary>
    ///     #5791: the advisory lock keys registered through <see cref="IgnoreAdvisoryLockHoldersForGapDetection" />
    /// </summary>
    public IReadOnlyList<long> IgnoredAdvisoryLockKeysForGapDetection => _ignoredGapDetectionLockKeys;

    /// <summary>
    ///     Opt into a performance optimization that directs Marten to always use the identity map for an
    ///     Inline single stream projection's aggregate type when FetchForWriting() is called. Default is true since Marten 9.0.
    ///     Do not use this if you manually alter the fetched aggregate from FetchForWriting() outside of Marten
    /// </summary>
    public bool UseIdentityMapForAggregates
    {
        get => _options.Events.UseIdentityMapForAggregates;
        set => _options.Events.UseIdentityMapForAggregates = value;
    }

    /// <summary>
    ///     Controls whether DocumentStore construction scans loaded assemblies for
    ///     <c>[GeneratedEvolverAttribute]</c> markers emitted by Marten's source generator
    ///     (Lens 1 cold-start optimization for #4294). Default is <see langword="true"/>;
    ///     apps that do not use source-generated aggregate evolvers can set this to
    ///     <see langword="false"/> to skip the discovery walk and the AppDomain
    ///     assembly enumeration that drives it. Has no effect on runtime behavior
    ///     (evolver dispatch is unrelated); only affects construction-time cost.
    /// </summary>
    public bool DiscoverGeneratedEvolversOnStartup { get; set; } = true;

    /// <summary>
    ///     <para>
    ///     Experimental opt-in for #4685 (rebuild write-side performance): when a projection
    ///     <b>rebuild</b> batch's document writes are pure inserts (user projection code calling
    ///     <c>IDocumentOperations.Insert(...)</c>, e.g. an event-to-row transform projection),
    ///     Marten buffers those inserts and flushes them through PostgreSQL's binary
    ///     <c>COPY</c> protocol (the same BulkWriter machinery behind
    ///     <c>IDocumentStore.BulkInsertAsync</c>) instead of the per-row INSERT command path.
    ///     Binary COPY is typically several times faster for bulk loads.
    ///     </para>
    ///     <para>
    ///     Safety: the COPY dispatch degrades gracefully. If any non-insert document operation
    ///     (update, upsert, patch, delete, ad-hoc SQL) arrives in the same batch, the buffered
    ///     inserts drain back onto the ordinary per-row command path in their original order and
    ///     the batch executes exactly as it would without this flag. Continuous (non-rebuild)
    ///     projection execution is never affected. Everything still commits in the one batch
    ///     transaction, so a failed rebuild cannot leak partially-copied rows.
    ///     </para>
    ///     <para>Default is <see langword="false"/>.</para>
    /// </summary>
    public bool RebuildWithBulkCopy { get; set; }

    // Snapshot of AppDomain.CurrentDomain.GetAssemblies() taken on first construction
    // of any DocumentStore in the process. The audit row #4294/Lens-1/#1 calls this out
    // as a top-fix candidate — multiple DocumentStore instances (multi-database tenancy)
    // each pay for re-enumerating the full loaded-assembly set otherwise. Trade-off:
    // assemblies loaded *after* the first DocumentStore construction won't be scanned
    // for evolvers; in practice the loaded-assembly set is stable once host startup
    // completes, so this matches typical evolver-discovery semantics. Race on first
    // assignment is benign (both racers get a valid array; the late writer's array
    // is discarded).
    private static Assembly[]? _cachedLoadedAssemblies;

    internal static Assembly[] CachedLoadedAssemblies =>
        _cachedLoadedAssemblies ??= AppDomain.CurrentDomain.GetAssemblies();

    protected override bool CanKeepPriorVersions => true;

    protected override void onAddProjection(object projection)
    {
        if (projection is IAggregateProjection { Lifecycle: ProjectionLifecycle.Live } aggregateProjection)
        {
            _options.Storage.MappingFor(aggregateProjection.AggregateType).SkipSchemaGeneration = true;
        }
    }

    internal IEnumerable<IFetchPlanner> allPlanners()
    {
        foreach (var planner in FetchPlanners) yield return planner;

        foreach (var planner in _builtInPlanners) yield return planner;
    }

    internal void AttachServiceProvider(IServiceProvider services)
    {
        foreach (var composite in All.OfType<CompositeProjection>())
        {
            composite.AttachServiceProvider(services);
        }
    }

    /// <summary>
    ///     #6298: the inline projections of one published <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.All" />,
    ///     read once so the list can't change underneath the build.
    /// </summary>
    internal IInlineProjection<IDocumentOperations>[] BuildInlineProjections(
        IReadOnlyList<IProjectionSource<IDocumentOperations, IQuerySession>> all)
    {
        var projections = all
            .Where(x => x.Lifecycle == ProjectionLifecycle.Inline)
            .Select(x => x.BuildForInline())
            .ToList();

        // Auto-register NaturalKeyProjection for any aggregate that has a NaturalKeyDefinition
        foreach (var aggregate in all.OfType<IAggregateProjection>())
        {
            if (aggregate.NaturalKeyDefinition != null)
            {
                projections.Add(new NaturalKeyProjection(_options.EventGraph, aggregate.NaturalKeyDefinition));
            }
        }

        return projections.ToArray();
    }

    /// <summary>
    ///     Register live stream aggregation. It's needed for pre-building generated types
    ///     (Read more in https://martendb.io/configuration/prebuilding.html).
    ///     You don't need to call this method if you registered Snapshot for this entity type.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="asyncConfiguration">Use it to define behaviour during projection rebuilds</param>
    /// <returns>The extended storage configuration for entity T</returns>
    public MartenRegistry.DocumentMappingExpression<T> LiveStreamAggregation<T>(
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        var expression = SingleStreamProjection<T>(ProjectionLifecycle.Live, null, asyncConfiguration);

        // Hack to address https://github.com/JasperFx/marten/issues/2610
        _options.Storage.MappingFor(typeof(T)).SkipSchemaGeneration = true;

        return expression;
    }

    /// <summary>
    ///     Register live stream aggregation, naming the aggregate's identity type so nothing has to be
    ///     closed at runtime. The overload without <typeparamref name="TId" /> infers it from the
    ///     document mapping, which a Native AOT build cannot do.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <typeparam name="TId"></typeparam>
    /// <param name="asyncConfiguration">Use it to define behaviour during projection rebuilds</param>
    /// <returns>The extended storage configuration for entity T</returns>
    public MartenRegistry.DocumentMappingExpression<T> LiveStreamAggregation<T, TId>(
        Action<AsyncOptions>? asyncConfiguration = null
    ) where T : notnull where TId : notnull
    {
        var expression = register<T>(new SingleStreamProjection<T, TId>(), ProjectionLifecycle.Live, null,
            asyncConfiguration);

        // Hack to address https://github.com/JasperFx/marten/issues/2610
        _options.Storage.MappingFor(typeof(T)).SkipSchemaGeneration = true;

        return expression;
    }

    /// <summary>
    ///     Perform automated snapshot on each event for selected entity type, naming the aggregate's
    ///     identity type so nothing has to be closed at runtime. The overload without
    ///     <typeparamref name="TId" /> infers it from the document mapping, which a Native AOT build
    ///     cannot do.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <typeparam name="TId"></typeparam>
    /// <param name="lifecycle">Override the snapshot lifecycle. The default is Inline</param>
    /// <param name="configureProjection">Use it to further customize the projection.</param>
    /// <param name="asyncConfiguration">
    ///     Optional configuration including teardown instructions for the usage of this
    ///     projection within the async projection daemon
    /// </param>
    /// <returns>The extended storage configuration for document T</returns>
    public MartenRegistry.DocumentMappingExpression<T> Snapshot<T, TId>(
        SnapshotLifecycle lifecycle,
        Action<ProjectionBase>? configureProjection = null,
        Action<AsyncOptions>? asyncConfiguration = null
    ) where T : notnull where TId : notnull
    {
        // jasperfx#1420: a document keyed by a DCB tag folds every event carrying the tag, not one stream's
        if (AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag)
        {
            _options.Schema.For<T>();
            return register<T>(AggregateByTagProjections.Build(typeof(T), byTag.TagType, typeof(TId)),
                lifecycle.Map(), configureProjection, asyncConfiguration);
        }

        return register<T>(new SingleStreamProjection<T, TId>(), lifecycle.Map(), configureProjection,
            asyncConfiguration);
    }

    /// <summary>
    ///     Perform automated snapshot on each event for selected entity type
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="lifecycle">Override the snapshot lifecycle. The default is Inline</param>
    /// <param name="asyncConfiguration">
    ///     Optional configuration including teardown instructions for the usage of this
    ///     projection within the async projection daemon
    /// </param>
    /// <returns>The extended storage configuration for document T</returns>
    public MartenRegistry.DocumentMappingExpression<T> Snapshot<T>(
        SnapshotLifecycle lifecycle,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        return SingleStreamProjection<T>(lifecycle.Map(), null, asyncConfiguration);
    }

    /// <summary>
    ///     Perform automated snapshot on each event for selected entity type
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="lifecycle">Override the snapshot lifecycle. The default is Inline</param>
    /// <param name="configureProjection">Use it to further customize the projection.</param>
    /// <param name="asyncConfiguration">
    ///     Optional configuration including teardown instructions for the usage of this
    ///     projection within the async projection daemon
    /// </param>
    /// <returns>The extended storage configuration for document T</returns>
    public MartenRegistry.DocumentMappingExpression<T> Snapshot<T>(
        SnapshotLifecycle lifecycle,
        Action<ProjectionBase> configureProjection,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        return SingleStreamProjection<T>(lifecycle.Map(), configureProjection, asyncConfiguration);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal MartenRegistry.DocumentMappingExpression<T> SingleStreamProjection<T>(
        ProjectionLifecycle lifecycle,
        Action<ProjectionBase>? configureProjection = null,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        if (typeof(T).CanBeCastTo<ProjectionBase>())
        {
            throw new InvalidOperationException(
                $"This registration mechanism can only be used for an aggregate type that is 'self-aggregating'. Please use the Projections.Add() API instead to register {typeof(T).FullNameInCode()}");
        }

        // Make sure there's a DocumentMapping for the aggregate before its identity is read off one
        _options.Schema.For<T>();

        var identityType = new DocumentMapping(typeof(T), _options).IdType;

        // jasperfx#1420: an [AggregateByTag] document is a single-tag projection over its identity member
        var source = AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag
            ? AggregateByTagProjections.Build(typeof(T), byTag.TagType, identityType)
            : typeof(SingleStreamProjection<,>).CloseAndBuildAs<ProjectionBase>(typeof(T), identityType);

        return register<T>(source, lifecycle, configureProjection, asyncConfiguration);
    }

    private MartenRegistry.DocumentMappingExpression<T> register<T>(
        ProjectionBase source,
        ProjectionLifecycle lifecycle,
        Action<ProjectionBase>? configureProjection,
        Action<AsyncOptions>? asyncConfiguration
    )
    {
        // Make sure there's a DocumentMapping for the aggregate
        var expression = _options.Schema.For<T>();

        source.Lifecycle = lifecycle;

        configureProjection?.Invoke(source);

        asyncConfiguration?.Invoke(source.Options);

        source.AssembleAndAssertValidity();

        // #6298: published as a new All rather than appended in place, because the natural-key auto-registration
        // (EventStore.tryAutoRegisterNaturalKeyProjection) reaches this after the store is built, while other
        // threads read All (jasperfx#1413)
        appendProjectionSource((IProjectionSource<IDocumentOperations, IQuerySession>)source);

        return expression;
    }

    /// <summary>
    ///     #6298: taken by a registration made after the store is built (the natural-key auto-registration), so two
    ///     first fetches can't both find no projection and both register one.
    /// </summary>
    internal readonly System.Threading.Lock RuntimeRegistrationLock = new();

    // #6404: the aggregate types registered after the store was built. Swapped with a full fence BEFORE the
    // registration publishes the projection, so a fetch that finds the projection and then reads this (after a fence
    // of its own) knows another thread registered it and may still be inside RuntimeRegistrationLock.
    private ImHashMap<Type, bool> _runtimeRegisteredAggregates = ImHashMap<Type, bool>.Empty;

    internal void MarkRegisteredAtRuntime(Type aggregateType)
    {
        System.Threading.Interlocked.Exchange(ref _runtimeRegisteredAggregates,
            _runtimeRegisteredAggregates.AddOrUpdate(aggregateType, true));
    }

    internal bool WasRegisteredAtRuntime(Type aggregateType)
    {
        System.Threading.Interlocked.MemoryBarrier();
        return _runtimeRegisteredAggregates.TryFind(aggregateType, out _);
    }

    /// <summary>
    ///     #6404: called inside <see cref="RuntimeRegistrationLock" /> after a runtime registration publishes its
    ///     projection and before the schema checks are reset. Lets a test hold a registration at the one point where
    ///     another fetch can already see the projection but its table may not exist yet.
    /// </summary>
    internal Action<Type>? AfterRuntimeRegistrationForTesting { get; set; }


    /// <summary>
    ///     Add a new event subscription to this store with the option to configure the filtering
    ///     and async daemon behavior
    /// </summary>
    /// <param name="subscription"></param>
    /// <param name="configure"></param>
    public void Subscribe(ISubscription subscription, Action<ISubscriptionOptions>? configure = null)
    {
        var source = subscription as ISubscriptionSource<IDocumentOperations, IQuerySession> ??
                     new SubscriptionWrapper(subscription);

        if (source is ISubscriptionOptions options)
        {
            configure?.Invoke(options);
        }
        else if (configure != null)
        {
            throw new InvalidOperationException("Unable to apply subscription options to " + subscription);
        }

        registerSubscription(source);
    }

    /// <summary>
    ///     Register a subscription resolved from the container per page of events, through the shared
    ///     <see cref="JasperFx.Events.Subscriptions.ScopedSubscriptionServiceWrapper{T, TOperations, TQuerySession, TSubscription}"/>
    ///     (jasperfx#1050), which is not itself one of Marten's <see cref="ISubscription"/> types.
    /// </summary>
    internal void SubscribeScoped<T>(
        JasperFx.Events.Subscriptions.ScopedSubscriptionServiceWrapper<T, IDocumentOperations, IQuerySession, ISubscription> subscription,
        Action<ISubscriptionOptions>? configure) where T : notnull, ISubscription
    {
        configure?.Invoke(subscription);
        registerSubscription(subscription);
    }

    /// <summary>
    /// Adds a single stream projection to this Marten application and marks the aggregate type
    /// as being globally tenanted. Use this option *if* you have an otherwise multi-tenanted event store,
    /// but a particular type of stream and aggregate should be stored globally (single tenanted).
    ///
    /// This will force Marten to append any events that it knows are related to this projection type
    /// to the default tenant id regardless of how the session is opened or the current tenant id
    /// </summary>
    /// <param name="lifecycle"></param>
    /// <param name="asyncConfiguration"></param>
    /// <typeparam name="T"></typeparam>
    public void AddGlobalProjection<TDoc, TId>(SingleStreamProjection<TDoc, TId> projection, ProjectionLifecycle lifecycle)
    {
        _options.EventGraph.GlobalAggregates.Add(typeof(TDoc));
        Add(projection, lifecycle);
        projection.IsGlobalWithinConjoinedTenancy = true;

        // Override the tenancy here
        _options.Schema.For<TDoc>().SingleTenanted();
    }

    /// <summary>
    /// Find an existing CompositeProjection with the supplied name (case insensitive search!)
    /// This method will create a new projection with this name if one does not already exist
    /// </summary>
    /// <param name="name"></param>
    /// <param name="configure">Optionally configure the CompositeProjection</param>
    /// <returns></returns>
    public void CompositeProjectionFor(string name, Action<CompositeProjection>? configure = null)
    {
        var projection = All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(name));
        if (projection != null && projection is not CompositeProjection)
        {
            throw new ArgumentOutOfRangeException(nameof(name),
                "Conflicts with a registered projection of type " + projection.GetType().FullNameInCode());
        }

        var composite = projection as CompositeProjection;
        if (composite == null)
        {
            composite = new CompositeProjection(name, _options, this);
            Add(composite, ProjectionLifecycle.Async);
        }

        configure?.Invoke(composite);

        foreach (var projectionSource in composite.AllProjections())
        {
            projectionSource.OverwriteVersion(composite.Version);
        }
    }

    internal void AttachLogging(ILoggerFactory loggerFactory)
    {
        foreach (var hasLogger in All.OfType<IHasLogger>())
        {
            hasLogger.AttachLogger(loggerFactory);
        }
    }

    /// <summary>
    /// A mapped natural key reads its source's lookup table, which is tenanted the way the source aggregate
    /// is. Both aggregates project the same stream, so one global and the other not cannot both be right.
    /// Runs after <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.AssertValidity{T}"/>
    /// has resolved each mapped key's source.
    /// </summary>
    internal void AssertMappedNaturalKeysAgreeOnGlobalTenancy()
    {
        var globals = _options.EventGraph.GlobalAggregates;
        var messages = AllAggregateProjections()
            .SelectMany(aggregate => aggregate.MappedNaturalKeyDefinitions
                .Where(x => x.SourceProjectionDefinition != null)
                .Where(x => globals.Contains(aggregate.AggregateType) !=
                            globals.Contains(x.SourceProjectionDefinition!.AggregateType))
                .Select(x =>
                    $"Mapped natural key {aggregate.AggregateType.FullNameInCode()}.{x.Member.Name} reads the lookup of {x.SourceProjectionDefinition!.AggregateType.FullNameInCode()}, but only one of the two is a global aggregate. Make both global or neither."))
            .ToArray();

        if (messages.Length > 0)
        {
            throw new InvalidProjectionException(messages);
        }
    }

    /// <summary>
    /// A natural key of the store's own stream identity type, a bare <c>string</c> on a string-identity store,
    /// can never be fetched by: <c>FetchForWriting&lt;T, string&gt;</c> and the other fetches by <c>string</c>
    /// are fetches by stream key there (see <c>EventStore.IsNaturalKeyIdentity</c>), which would silently find
    /// nothing, or start a new stream named after the key. A bare
    /// <c>string</c> key on a Guid-identity store is unaffected (#5344).
    /// </summary>
    internal void AssertNaturalKeysAreNotStreamIdentities()
    {
        var streamIdentityType = _options.EventGraph.StreamIdentity == StreamIdentity.AsGuid
            ? typeof(Guid)
            : typeof(string);

        var messages = AllAggregateProjections()
            .SelectMany(aggregate => new[] { aggregate.NaturalKeyDefinition }
                .Concat(aggregate.MappedNaturalKeyDefinitions)
                .OfType<NaturalKeyDefinition>()
                .Where(x => x.OuterType == streamIdentityType)
                .Select(x =>
                    $"Natural key {aggregate.AggregateType.FullNameInCode()}.{x.Member.Name} has type {streamIdentityType.FullNameInCode()}, the same type as this store's stream identity ({_options.EventGraph.StreamIdentity}), so fetching by it would fetch by stream identity instead. Wrap it in a strong-typed identifier, such as a record struct with a single Value property."))
            .ToArray();

        if (messages.Length > 0)
        {
            throw new InvalidProjectionException(messages);
        }
    }

    /// <summary>
    /// marten#6420: the projections that keep their prior version.
    /// </summary>
    internal IEnumerable<KeptProjection> KeptProjections()
    {
        foreach (var source in All)
        {
            if (source.PriorVersion is not { } prior) continue;

            if (source is CompositeProjection composite)
            {
                var members = composite.AllProjections().Concat(composite.PriorProjections()).Distinct().ToArray();
                yield return new KeptProjection(source.Name, source.Version, prior,
                    members.SelectMany(DocumentTypesOf).Distinct().ToArray())
                {
                    MemberNames = members.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                };
            }
            else
            {
                yield return new KeptProjection(source.Name, source.Version, prior, DocumentTypesOf(source).ToArray());
            }
        }
    }

    internal static IEnumerable<Type> DocumentTypesOf(IProjectionSource<IDocumentOperations, IQuerySession> source) =>
        source is IAggregateProjection aggregate && aggregate.AggregateType != typeof(void)
            ? [aggregate.AggregateType]
            : source.PublishedTypes();

    /// <summary>
    ///     marten#6420: what a mapping of a document that is written by a projection is about
    /// </summary>
    /// <param name="Projection">Null for a document that no aggregate projection writes</param>
    /// <param name="Version">The version of the projection</param>
    /// <param name="HasVersionInTableName"></param>
    /// <param name="TableOf">
    ///     For a document of the prior version of a composite that has another document type in its place now: that type
    /// </param>
    internal readonly record struct ProjectedVersion(IProjectionSource<IDocumentOperations, IQuerySession>? Projection,
        uint Version, bool HasVersionInTableName, Type? TableOf = null);

    /// <summary>
    ///     marten#6420: the projection, and the version of it, that a mapping has the table of
    /// </summary>
    internal ProjectedVersion VersionFor(DocumentMapping mapping)
    {
        var documentType = mapping.DocumentType;
        if (FindKeptDocument(documentType) is { } kept)
        {
            var isNew = kept.Prior == null || mapping.StoreOptions.Storage.IsBuildingNewVersionOf(documentType);
            var projection = isNew ? kept.Current : kept.Prior;
            var version = isNew ? kept.Version : kept.PriorVersion;

            return new ProjectedVersion(projection, version,
                isAggregateOf(projection, documentType)
                    ? version > 1
                    : (kept.Registration as CompositeProjection)?.HasOwnTableFor(documentType, version) == true,
                kept.Current == null && kept.Replacement is IAggregateProjection replacement &&
                replacement.AggregateType != typeof(void)
                    ? replacement.AggregateType
                    : null);
        }

        if (TryFindAggregate(documentType, out var aggregate))
        {
            return new ProjectedVersion(aggregate as IProjectionSource<IDocumentOperations, IQuerySession>,
                aggregate.Version, aggregate.Version > 1);
        }

        foreach (var composite in All.OfType<CompositeProjection>())
        {
            if (composite.HasOwnTableFor(documentType, composite.Version))
            {
                return new ProjectedVersion(null, composite.Version, true);
            }
        }

        return default;
    }

    private static bool isAggregateOf(IProjectionSource<IDocumentOperations, IQuerySession>? projection,
        Type documentType) => projection is IAggregateProjection aggregate && aggregate.AggregateType == documentType;

    /// <summary>
    ///     marten#6420: a prior version needs tables that Marten manages, next to the ones of the new version
    /// </summary>
    internal void AssertPriorVersionsCanBeKept()
    {
        var messages = new List<string>();
        foreach (var kept in KeptProjections())
        {
            var subject = $"Projection '{kept.Name}' keeps prior version {kept.PriorVersion}, but";

            messages.AddRange(kept.DocumentTypes
                .Where(x => _options.CustomProjectionStorageProviders.ContainsKey(x))
                .Select(x =>
                    $"{subject} {x.FullNameInCode()} is stored outside of the document tables of Marten. KeepPriorVersion() is not supported there."));

            // The mapping of a document that is asked for before its projection is registered has one table, and both
            // versions would write to it
            messages.AddRange(kept.DocumentTypes
                .Where(x => _options.Storage.IsMappedWithoutVersions(x))
                .Select(x =>
                    $"{subject} the storage of {x.FullNameInCode()} was configured before the projection was registered, so it has no table for version {kept.Version}. Register the projection first."));
        }

        foreach (var composite in All.OfType<CompositeProjection>().Where(x => x.PriorVersion.HasValue || x.KeepsServedVersion))
        {
            messages.AddRange(findSharedStorage(composite));
        }

        // Without a number there may be nothing to keep yet, or nothing in this environment. What would be refused as soon as
        // the version is raised is refused now, everywhere, and not for the first time in production
        foreach (var source in All.Where(x => x is { KeepsServedVersion: true, PriorVersion: null }))
        {
            var members = source is CompositeProjection composite ? composite.AllProjections() : [source];
            messages.AddRange(members.SelectMany(DocumentTypesOf).Distinct()
                .Where(x => _options.CustomProjectionStorageProviders.ContainsKey(x))
                .Select(x =>
                    $"Projection '{source.Name}' keeps its prior version, but {x.FullNameInCode()} is stored outside of the document tables of Marten. KeepPriorVersion() is not supported there."));
        }

        if (messages.Count > 0) throw new InvalidProjectionException(messages.ToArray());
    }

    // The documents of an aggregate have a table for each version. Whatever else a member writes is only separate when
    // the configuration says so, and otherwise the version that is built would write over the version that is served.
    private static IEnumerable<string> findSharedStorage(CompositeProjection composite)
    {
        var current = composite.AllProjections();
        if (composite.PriorVersion is { } priorVersion)
        {
            var subject = $"Composite projection '{composite.Name}' keeps prior version {priorVersion}, but both versions";
            var difference = composite.KeepsServedVersion
                ? $"UpToVersion({priorVersion}, prior => prior.Replace<...>(...))"
                : $"KeepPriorVersion({priorVersion}, prior => prior.Replace<...>(...))";
            var prior = composite.PriorProjections();

            foreach (var documentType in documentsBesidesAggregates(current).Intersect(documentsBesidesAggregates(prior)))
            {
                if (composite.HasOwnTableFor(documentType, composite.Version)) continue;

                yield return composite.IsVersioned(documentType)
                    ? $"{subject} would write {documentType.FullNameInCode()} to the same table, because VersionDocument<{documentType.NameInCode()}>() says that a table for each version starts later than version {composite.Version}."
                    : $"{subject} would write {documentType.FullNameInCode()} to the same table, because it is not the document of an aggregate projection. Give it a table for each version from now on with VersionDocument<{documentType.NameInCode()}>({composite.Version}) on the composite, and keep that in the configuration.";
            }

            foreach (var table in tablesOf(current).Intersect(tablesOf(prior), StringComparer.OrdinalIgnoreCase))
            {
                yield return
                    $"{subject} would write to the table {table}. Give the projection of version {composite.Version} another table, and use {difference} for the projection with the table of version {priorVersion}.";
            }

            foreach (var member in current.Where(x => writesUnknown(x) && prior.Any(other => runsTheSame(x, other))))
            {
                yield return
                    $"{subject} would run '{member.Name}', and that does not say what it writes. Both versions may write to the same place. Declare its document types, with RegisterPublishedType() or with Options.DeleteViewTypeOnTeardown(), or use {difference} to say what the prior version runs instead.";
            }

            yield break;
        }

        // There is nothing to keep yet, or nothing in this environment. What the version before this one or the one after it
        // could not have next to it is refused now, everywhere, and not for the first time where that matters
        foreach (var documentType in documentsBesidesAggregates(current).Where(x => !composite.HasOwnTableFor(x, composite.Version + 1)))
        {
            yield return
                $"Composite projection '{composite.Name}' keeps its prior version when there is one, but both versions would write {documentType.FullNameInCode()} to the same table, because it is not the document of an aggregate projection. Give it a table for each version with VersionDocument<{documentType.NameInCode()}>({composite.Version + 1}) on the composite, or {composite.Version} if this release raises the version, and keep that in the configuration.";
        }

        if (composite.Version == 1) yield break;

        var before = composite.PriorProjectionsOf(composite.Version - 1);
        foreach (var member in current.Where(x => before.Any(other => ReferenceEquals(x, other)) &&
                                                  (TablesOf(x).Any() || writesUnknown(x))))
        {
            yield return
                $"Composite projection '{composite.Name}' keeps its prior version when there is one, but both versions would run '{member.Name}', and Marten can't give what it writes a table for each version. Give the table another name in version {composite.Version}, and use UpToVersion({composite.Version - 1}, prior => prior.Replace<...>(...)) for the projection with the table before that.";
        }
    }

    private static IEnumerable<Type> documentsBesidesAggregates(
        IEnumerable<IProjectionSource<IDocumentOperations, IQuerySession>> members) =>
        members.SelectMany(member => member.PublishedTypes().Concat(member.Options.StorageTypes)
            .Where(x => !isAggregateOf(member, x))).Distinct();

    private static IEnumerable<string> tablesOf(
        IEnumerable<IProjectionSource<IDocumentOperations, IQuerySession>> members) =>
        members.SelectMany(TablesOf);

    /// <summary>
    ///     The tables besides those of documents that a projection has of its own
    /// </summary>
    internal static IEnumerable<string> TablesOf(IProjectionSource<IDocumentOperations, IQuerySession> member) =>
        schemaObjectsOf(member).OfType<Weasel.Core.ITable>().Select(x => x.Identifier.QualifiedName);

    private static IEnumerable<Weasel.Core.ISchemaObject> schemaObjectsOf(
        IProjectionSource<IDocumentOperations, IQuerySession> member) => member switch
    {
        Flattened.FlatTableProjection flat => [flat.Table],
        EventProjection events => events.SchemaObjects,
        _ => []
    };

    private static bool writesUnknown(IProjectionSource<IDocumentOperations, IQuerySession> member) =>
        !(member is IAggregateProjection aggregate && aggregate.AggregateType != typeof(void)) &&
        !member.PublishedTypes().Any() && member.Options.StorageTypes.Count == 0 && !schemaObjectsOf(member).Any();

    private static bool runsTheSame(IProjectionSource<IDocumentOperations, IQuerySession> one,
        IProjectionSource<IDocumentOperations, IQuerySession> other) =>
        ReferenceEquals(one, other) || one.Name == other.Name && one.ImplementationType == other.ImplementationType;

    /// <summary>
    ///     The aggregator for a session with these providers: of the version that is served, or of the new version when
    ///     the session uses that one.
    /// </summary>
    internal IAggregator<T, IQuerySession> AggregatorFor<T>(IProviderGraph providers) where T : class =>
        providers is NewProjectionVersionProviders newVersion && newVersion.Uses(typeof(T))
            ? NewVersionAggregatorFor<T>()
            : AggregatorFor<T>();

    /// <summary>
    /// #6186: <c>SubscribeFromPriorVersionMark()</c> starts a new projection version where the prior version left
    /// off, on the understanding that a backfill of the same name applies the events up to that mark. Marten runs
    /// no projection backfills (#5632, <c>SupportsBackfills</c> is false), and a new <c>Version</c> of a
    /// single-stream or multi-stream projection writes to a new, empty table, so every document it built would be
    /// missing its history. Refuse that at startup rather than build those documents silently.
    /// </summary>
    internal void AssertNoPriorVersionMarkOnVersionedAggregates()
    {
        var messages = new List<string>();

        foreach (var aggregate in All.OfType<IAggregateProjection>())
        {
            if (aggregate.Lifecycle != ProjectionLifecycle.Async || aggregate.Version <= 1) continue;
            if (!aggregate.Options.StartsFromPriorVersionMark) continue;

            messages.Add(priorVersionMarkMessage(
                $"Aggregate projection for {aggregate.AggregateType.FullNameInCode()}", aggregate.Version));
        }

        foreach (var composite in All.OfType<CompositeProjection>())
        {
            if (composite.Version <= 1 || !composite.Options.StartsFromPriorVersionMark) continue;

            var aggregates = aggregatesIn(composite).Select(x => x.AggregateType.FullNameInCode()).ToArray();
            if (aggregates.Length == 0) continue;

            messages.Add(priorVersionMarkMessage(
                $"Composite projection '{composite.Name}', which projects {aggregates.Join(", ")},",
                composite.Version));
        }

        if (messages.Count > 0)
        {
            throw new InvalidProjectionException(messages.ToArray());
        }
    }

    private static string priorVersionMarkMessage(string subject, uint version) =>
        $"{subject} is at Version {version} and calls Options.SubscribeFromPriorVersionMark(). A new version of an aggregate projection writes its documents to a new, empty table, and Marten does not run projection backfills (https://github.com/JasperFx/marten/issues/5632), so the events before the prior version's mark would never be applied and every document would be built without its history. Remove SubscribeFromPriorVersionMark() to let the new version catch up over the whole event history, or rebuild it.";

    private static IEnumerable<IAggregateProjection> aggregatesIn(
        JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentOperations, IQuerySession> composite)
    {
        foreach (var member in composite.AllProjections())
        {
            if (member is IAggregateProjection aggregate) yield return aggregate;

            if (member is JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentOperations, IQuerySession>
                nested)
            {
                foreach (var inner in aggregatesIn(nested)) yield return inner;
            }
        }
    }

    /// <summary>
    /// Find a registered natural key definition for the given aggregate type, if any.
    /// </summary>
    public NaturalKeyDefinition? FindNaturalKeyDefinition(Type aggregateType)
    {
        if (TryFindAggregate(aggregateType, out var projection))
        {
            return projection.NaturalKeyDefinition;
        }

        return null;
    }
}
