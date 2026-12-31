using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using JasperFx.Events.Tags;
using Marten.Events.Aggregation;
using Marten.Events.Fetching;
using Marten.Events.Schema;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Schema;
using Marten.Services.Json.Transformations;
using Marten.Storage;
using Marten.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;
using static JasperFx.Events.EventTypeExtensions;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Events;

[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Class-level: consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
[UnconditionalSuppressMessage("Trimming", "IL2057",
    Justification = "Class-level: Type.GetType(string) fallback for resolving aggregate / document types by .NET type name. Types preserved by registration on the caller side per the AOT publishing guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2060",
    Justification = "Class-level: Expression.Call(Type, string, ...) on framework Queryable / Enumerable intrinsics that the trimmer preserves.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Class-level: uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide. Kept on the type (#5731): ILC reports the tag-type registration in the static constructor and on the explicit IEventStoreOptions.RegisterTagType<TTag> implementation, neither of which a member-level suppression reaches.")]
public partial class EventGraph: EventRegistry, IEventStoreOptions, IReadOnlyEventStoreOptions,
    IDisposable, IAsyncDisposable,
    IAggregationSourceFactory<IQuerySession>, IDescribeMyself
{
    /// <summary>
    ///     The name of the GIN index over the <c>tags</c> hstore column in
    ///     <see cref="DcbStorageMode.HStore" /> mode. Pass it to <see cref="IgnoreIndex" /> to keep the
    ///     index out of schema migrations and build it yourself.
    /// </summary>
    /// <remarks>
    ///     #5268. Turning HStore mode on for an existing store adds two things to <c>mt_events</c>: the
    ///     nullable <c>tags</c> column, which is a metadata-only add, and this index, which is not.
    ///     Marten emits a plain <c>CREATE INDEX</c> by default, which holds ACCESS EXCLUSIVE for the whole
    ///     build — on a large event table that is a write outage rather than a migration.
    ///     <para>
    ///     There are two ways out. <see cref="BuildHStoreTagIndexConcurrently" /> has Marten build it
    ///     without blocking writes, tenant-partitioned or not. Ignoring it instead takes it out of the
    ///     schema diff in both directions, so Marten will neither create it nor treat an index you built
    ///     yourself as drift.
    ///     </para>
    /// </remarks>
    public const string HStoreTagIndexName = "idx_mt_events_tags";

    private readonly Cache<string, EventMapping?> _byEventName = new();
    private readonly CancellationTokenSource _cancellation = new();

    private readonly Cache<Type, EventMapping> _events = new();

    // #6298: the inline projections built from one published Projections.All. A projection registered after the store
    // was built (the natural-key auto-registration) publishes a new All, and the next save rebuilds from it.
    private InlineProjectionSet? _inlineProjections;

    private sealed record InlineProjectionSet(
        List<IProjectionSource<IDocumentOperations, IQuerySession>> Source,
        IInlineProjection<IDocumentOperations>[] Projections);

    private string? _databaseSchemaName;

    private bool _isDisposed;

    private DocumentStore _store;

    // The owning store, set in Initialize(store). Lets database-level operations
    // (e.g. MartenDatabase's dead-letter count reads, #4546) open a session via
    // SessionOptions.ForDatabase(...) to query Marten documents with LINQ.
    internal DocumentStore Store => _store;


    // Roots EventMapping<>'s constructor for trimming / Native AOT. Without this root the constructor metadata is trimmed
    // and Activator throws MissingMethodException at StoreOptions construction.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(EventMapping<>))]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "The [DynamicDependency] on this constructor keeps EventMapping<>'s public constructor, which is the one Activator.CreateInstance calls on the closed type.")]
    internal EventGraph(StoreOptions options)
    {
        StreamIdentity = StreamIdentity.AsGuid;
        Options = options;
        _events.OnMissing = eventType =>
        {
            // #4917 follow-up: build EventMapping<eventType> through GenericFactoryCache rather than a raw
            // CloseAndBuildAs. GenericFactoryCache caches a compiled factory delegate per closed type, so the
            // MakeGenericType + Activator reflection runs once per event type instead of on every cache miss,
            // and it is the delegate-cached pattern the rest of Marten already funnels this kind of open-generic
            // construction through. The [DynamicDependency] on this constructor is what actually keeps
            // EventMapping<>'s constructor from being trimmed; without it Activator throws MissingMethodException.
            var mapping = GenericFactoryCache.BuildAs<EventMapping>(
                typeof(EventMapping<>),
                eventType,
                this,
                static closed => parent => (EventMapping)Activator.CreateInstance(closed, parent)!);
            Options.Storage.AddMapping(mapping);

            // jasperfx#1043: seeds EventRegistry's dotnet-name cache, and expires its cached misses
            RegisterDotNetTypeNames(mapping);

            return mapping;
        };

        _byEventName.OnMissing = name => AllEvents().FirstOrDefault(x => x.EventTypeName == name);

        AddEventType<Archived>();

        // #6235: tag type discovery from projection identities is EventRegistry's since JasperFx 3.21.1
        // (jasperfx#1349), where it is off by default because each store picks its own. Marten's stays on, and
        // Initialize runs the discovery. The inherited property implements IEventStoreOptions.AutoDiscoverTagTypes.
        AutoDiscoverTagTypes = true;

        // 9.0 (#default-flips): apply V9 default flips for new StoreOptions instances.
        // Callers wanting V8 semantics call StoreOptions.RestoreV8Defaults() to revert
        // these. Anything not listed here kept its V8 default. See docs/migration-guide.md
        // for the per-setting rationale + the consolidated RestoreV8Defaults recipe.
        AppendMode = EventAppendMode.QuickWithServerTimestamps;
        UseIdentityMapForAggregates = true;
        EnableBigIntEvents = true;
        EnableAdvancedAsyncTracking = true;
    }

    /// <summary>
    /// Opt into different aliasing styles for .NET event types
    /// </summary>
    public EventNamingStyle EventNamingStyle { get; set; } = EventNamingStyle.ClassicTypeName;

    internal NpgsqlDbType StreamIdDbType { get; private set; }

    internal StoreOptions Options { get; }

    internal DbObjectName Table => new PostgresqlObjectName(DatabaseSchemaName, "mt_events");

    internal EventMetadataCollection Metadata { get; } = new();

    public IAggregatorSource<IQuerySession>? Build<TDoc>()
    {
        // #5264: MappingFor() is not a read-only probe -- it registers a DocumentMapping in
        // StorageFeatures as a side effect. A [BoundaryAggregate] has no identity at all, so
        // that mapping later throws InvalidDocumentException ("Could not determine an 'id/Id'
        // field") the first time anything enumerates AllActiveFeatures -- which is every
        // full-schema operation: ResetAllData, ApplyAllConfiguredChangesToDatabaseAsync,
        // AssertDatabaseMatchesConfigurationAsync, db-patch and db-apply. Decide the id type
        // from the attribute before touching storage, so no mapping is ever created.
        //
        // TId is unconditionally string for these: the source generator emits
        // IGeneratedSyncEvolver<TDoc, string> (jasperfx#324) and the id is vestigial -- it
        // only has to match the SingleStreamProjection<T, string> built here so the dispatcher
        // lookup hits, regardless of StreamIdentity or of any stray Id member on the type.
        //
        // #6362 (jasperfx#1454): asked of JasperFx rather than read off [BoundaryAggregate] directly. Besides the
        // attribute, BoundaryAggregates also answers true for a type the source generator inferred as a boundary
        // aggregate from its use ([DcbModel] / [BoundaryModel] / [ReadDcbModel], IEventBoundary<T> parameters,
        // FetchForWritingByTags<T> / AggregateByTagsAsync<T> calls) in its own assembly. The generator keyed that
        // type's evolver on string too, so the string identity below is the one that finds it.
        if (BoundaryAggregates.IsBoundaryAggregate(typeof(TDoc)))
        {
            // #5649: constructed directly rather than through CloseAndBuildAs. Both type arguments
            // are known here -- TDoc from the caller and string per the note above -- so closing the
            // open generic at runtime bought nothing and cost Native AOT everything: ILC cannot see
            // the instantiation, and the fetch failed with "No parameterless constructor defined for
            // type SingleStreamProjection`2[Enrollment,System.String]". Writing it out roots the
            // instantiation at compile time.
            //
            // The CS8714 this carries is the same one ProjectionOptions.cs takes for the same
            // construction: Build<TDoc>() is public and unconstrained, so the compiler cannot see
            // that TDoc satisfies the notnull constraint. Constraining a public signature to silence
            // it would be source-breaking for no runtime gain -- CloseAndBuildAs never checked it.
            return new SingleStreamProjection<TDoc, string>();
        }

        var mapping = Options.Storage.MappingFor(typeof(TDoc));
        var idType = mapping.IdType;

        // For the quite legitimate case of doing a live aggregation when
        // there is no Id member
        if (idType == null)
        {
            // #5264: same hazard as above, one step over. An explicitly registered document
            // type with no Id would already have thrown inside MappingFor's CompileAndValidate,
            // so reaching here means this is a fallback mapping materialized for aggregation
            // only. It can never be stored, so keep it out of schema generation rather than
            // letting it fail DDL for the whole store later.
            mapping.SkipSchemaGeneration = true;

            idType = StreamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);
        }

        return typeof(SingleStreamProjection<,>)
            .CloseAndBuildAs<IAggregatorSource<IQuerySession>>(typeof(TDoc), idType);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_tombstones != null)
            {
                // #5688: tombstone writes start off the saving caller's path, so let the ones already
                // started reach the block before it is drained.
                await WaitForPendingTombstonesAsync().ConfigureAwait(false);
                await _tombstones.DrainAsync().ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException)
        {
            // Ignore this
        }
        catch (OperationCanceledException)
        {
            // Nothing, get out of here
        }

        Dispose();
    }

    OptionsDescription IDescribeMyself.ToDescription()
    {
        var description = new OptionsDescription(this);

        var set = description.AddChildSet("Events", _events);
        set.SummaryColumns = [nameof(EventMapping.EventType), nameof(EventMapping.EventTypeName)];

        return description;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        SharedEventSchemaGuard.Unregister(this);

        _cancellation.Cancel();
        _cancellation.Dispose();
        _tombstones?.SafeDispose();
    }

    // jasperfx#1043: the alias caches, both directions, are EventRegistry's. Marten only says what an
    // aggregate type's persisted name is, and how to find a type by a name this process has not seen yet.
    protected override string AliasFor(Type aggregateType)
    {
        return aggregateType.IsGenericType ? aggregateType.ShortNameInCode() : aggregateType.Name.ToTableAlias();
    }

    protected override Type? FindAggregateType(string aggregateTypeName)
    {
        foreach (var aggregateType in Options.Projections.AllAggregateTypes())
        {
            if (aggregateTypeName.EqualsIgnoreCase(AggregateAliasFor(aggregateType)))
            {
                return aggregateType;
            }
        }

        return null;
    }

    /// <summary>
    ///     The shared <see cref="EventRegistry.BuildEvent" /> wraps the data, or hands back an envelope that is already
    ///     built with its type names and tags (jasperfx#1533). Marten adds only its #6456 check that the event data is
    ///     not a collection by mistake, made against the active case of a C# union.
    /// </summary>
    public override IEvent BuildEvent(object eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        assertNotACollection(eventData is IEvent e ? e.EventType : UnionTypes.Unwrap(eventData).GetType());

        return base.BuildEvent(eventData);
    }

    // #6456: the collection types a warning has been written for, so it is written once per type
    private ImHashMap<Type, bool> _collectionEventTypesWarned = ImHashMap<Type, bool>.Empty;

    // #6456: the event types registered with AddEventType(), which may be collections on purpose
    private ImHashMap<Type, bool> _explicitEventTypes = ImHashMap<Type, bool>.Empty;

    private ILogger _logger = NullLogger.Instance;

    /// <summary>
    ///     #6456: event data that is a collection is most often a slip: an event followed by "the rest" as a list binds
    ///     to <c>params object[]</c>, and the list is stored as one event no projection ever applies. Logged once per
    ///     type by default, refused with <see cref="RefuseCollectionsAsEventData" />.
    /// </summary>
    private void assertNotACollection(Type eventType)
    {
        if (eventType == typeof(string) || !typeof(System.Collections.IEnumerable).IsAssignableFrom(eventType)) return;
        if (_explicitEventTypes.TryFind(eventType, out _)) return;

        var message =
            $"Event data of type {eventType.FullNameInCode()} is a collection, so Marten stores it as ONE event of that type. If these are separate events, pass them one by one or as an IEnumerable<object> to Append() or StartStream(). If the collection is the event, register it with opts.Events.AddEventType<{eventType.FullNameInCode()}>().";

        if (RefuseCollectionsAsEventData)
        {
            throw new ArgumentException(message, "events");
        }

        if (_collectionEventTypesWarned.TryFind(eventType, out _)) return;
        _collectionEventTypesWarned = _collectionEventTypesWarned.AddOrUpdate(eventType, true);

        _logger.LogWarning(
            "{Message} Set opts.Events.{Setting} = true to refuse such event data (marten#6456).", message,
            nameof(RefuseCollectionsAsEventData));
    }

    /// <summary>
    /// Obsolete and a no-op (#6211). It has done nothing since Marten 8.0.
    /// </summary>
    [Obsolete("UseOptimizedProjectionRebuilds has done nothing since Marten 8.0 removed the stream-by-stream rebuild, and setting it changes nothing. To rebuild a projection one identity at a time, set RebuildStrategy.ByIdentity on the projection's Options.RebuildStrategy or on StoreOptions.Projections.DefaultRebuildStrategy.")]
    public bool UseOptimizedProjectionRebuilds { get; set; }
    public bool UseMandatoryStreamTypeDeclaration { get; set; }
    public bool UseMonitoredAdvisoryLock { get; set; } = true;

    public bool UseAdvisoryLockTransaction { get; set; }

    public bool EnableAdvancedAsyncTracking { get; set; }
    /// <summary>
    /// Events marked as skipped (<c>mt_events.is_skipped</c>) are left out of projections and subscriptions.
    /// Defaults to <c>true</c> since 10.0 (#5812). The column is always created either way.
    /// </summary>
    public bool EnableEventSkippingInProjectionsOrSubscriptions { get; set; } = true;

    /// <summary>
    /// When enabled, the daemon writes heartbeat, agent_status, pause_reason, running_on_node and the
    /// failure_* columns of the event progression table, and progression reads hydrate them, for
    /// CritterWatch monitoring. Defaults to <c>true</c> since 10.0 (#5763); set <c>false</c> to opt out.
    /// </summary>
    /// <remarks>
    /// This does not decide the SHAPE of mt_event_progression either way. Since #5309 the columns are
    /// always created, because a table shape that depends on configuration means two stores over one
    /// schema can disagree about it and strip each other's columns. This flag gates only reads and
    /// writes. The writes are plain UPDATE statements; the <c>mt_mark_event_progression_extended</c>
    /// function is no longer part of the schema.
    /// </remarks>
    public bool EnableExtendedProgressionTracking
    {
        get;
        set;
    } = true;

    /// <summary>
    /// Optional best-effort observer invoked after each successful <c>SaveChangesAsync</c> with the
    /// events that were appended in that unit of work. Backs
    /// <see cref="JasperFx.Events.IEventStoreInstrumentation.AppendObserver"/> so storage-agnostic
    /// lifecycle tooling (CritterWatch) can record runtime-observed "appends" edges. Each
    /// <see cref="IEvent"/> carries its event type, stream id/key, aggregate type, tenant id, and
    /// timestamp. See #4782.
    /// </summary>
    public Action<IReadOnlyList<IEvent>>? AppendObserver { get; set; }


    /// <summary>
    /// Partition mt_events and mt_streams (and the other event tables) by <c>is_archived</c>, so archived streams
    /// and their events move out of the active partition. Defaults to <c>false</c>. Turning it on rebuilds
    /// mt_events and mt_streams as partitioned tables on the next migration. It cannot be combined with
    /// <see cref="UseTenantPartitionedEvents"/> (<c>StoreOptions</c> validation refuses the combination).
    /// See https://martendb.io/events/archiving for the cost and when it is worth it.
    /// </summary>
    public bool UseArchivedStreamPartitioning { get; set; }

    public bool UseListenNotifyForEventAppends { get; set; }

    /// <summary>
    ///     Heap <c>fillfactor</c> for the <c>mt_dcb_tag_version</c> side table. Null (the default) leaves
    ///     PostgreSQL's default of 100. Only worth setting for a store with a LARGE number of distinct DCB
    ///     tag values — see the remarks, which carry the measurement.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         #5622. That table takes an UPDATE on every <c>FetchForWritingByTags</c> →
    ///         <c>SaveChangesAsync</c>, and is built for PostgreSQL's HOT (Heap-Only Tuple) path: the only
    ///         column that changes, <c>version</c>, is deliberately unindexed so a bump rewrites no index
    ///         entry. HOT also needs free space in the same heap page, which is what a lower fillfactor
    ///         reserves.
    ///     </para>
    ///     <para>
    ///         <b>Measured on PostgreSQL 17, 50k single-statement-per-transaction bumps.</b> With a SMALL
    ///         tag set (50 rows, one heap page) the default already gives <b>100% HOT updates</b> and
    ///         fillfactor changes nothing at all. With a LARGE tag set (200k rows, a hot subset spread
    ///         across packed pages) the default gives <b>92.9% HOT</b> and the heap grows, while
    ///         fillfactor 70 gives <b>100% HOT</b> and no growth — but costs <b>45% more disk
    ///         permanently</b> (19 MB against 13 MB for the same rows).
    ///     </para>
    ///     <para>
    ///         Marten cannot know your tag cardinality, and a hard-coded value would be pure disk cost for
    ///         the common small-table case, so this is opt-in rather than a default. Two consequences worth
    ///         knowing before you set it: declaring a storage parameter is visible to the schema delta, so
    ///         an existing deployment will show a pending <c>ALTER TABLE … SET (fillfactor = N)</c>; and
    ///         that ALTER does not rewrite existing pages, so the benefit arrives gradually and fully only
    ///         after a <c>VACUUM FULL</c> or <c>CLUSTER</c> you run yourself.
    ///     </para>
    /// </remarks>
    public int? DcbTagVersionFillFactor { get; set; }

    /// <summary>
    /// #5887. What makes a later append conflict with a boundary read by <c>FetchForWritingByTags</c>.
    /// The default since Marten 10, <see cref="Marten.Events.DcbConflictScope.TagValueAndEventType"/>, honours
    /// the event types a query condition names; <see cref="Marten.Events.DcbConflictScope.TagValue"/> (the
    /// Marten 9 default) conflicts on any appended event carrying a tag value the boundary read. Read the remarks on
    /// <see cref="Marten.Events.DcbConflictScope"/> before changing it on a running system.
    /// </summary>
    public DcbConflictScope DcbConflictScope { get; set; } = DcbConflictScope.TagValueAndEventType;

    /// <summary>
    /// Takes FOR UPDATE instead of FOR NO KEY UPDATE on the stream's mt_streams row when
    /// mt_quick_append_events reads the stream version. Since #6066 the function locks that row
    /// before inserting any events either way, so concurrent appends to one stream already wait
    /// their turn and an optimistic loser raises MT003 before any nextval() call. Defaults to false.
    /// </summary>
    public bool UseExclusiveLockOnConcurrentAppends { get; set; }

    /// <summary>
    /// Opt into a global, partition-spanning unique constraint on stream identity by
    /// also writing each new stream id (or key) into a non-partitioned
    /// <c>mt_streams_identity</c> tracking table at append time. Causes
    /// <see cref="ExistingStreamIdCollisionException"/> to fire on
    /// <c>StartStream</c> when the same identity has already been used — even after
    /// the original stream was archived under <see cref="UseArchivedStreamPartitioning"/>.
    /// Unless you set it yourself, it follows <see cref="UseArchivedStreamPartitioning"/>: on when archived-stream
    /// partitioning is on, off otherwise (and off under <see cref="UseTenantPartitionedEvents"/>). Without
    /// partitioning, the primary key of mt_streams already refuses a reused stream identity, archived or not.
    /// See https://martendb.io/events/archiving.
    /// </summary>
    public bool EnableStrictStreamIdentityEnforcement
    {
        get => _enableStrictStreamIdentityEnforcement ?? (UseArchivedStreamPartitioning && !UseTenantPartitionedEvents);
        set => _enableStrictStreamIdentityEnforcement = value;
    }

    private bool? _enableStrictStreamIdentityEnforcement;

    /// <summary>
    /// Per-tenant partitioning master flag (CritterStack #209 / Marten #4596).
    /// Partitions mt_events / mt_streams by tenant_id, gives each tenant its own
    /// event sequence, keys mt_event_progression by (name, tenant_id), and runs
    /// the async daemon with per-tenant high-water tracking, per-tenant agent
    /// distribution, and per-tenant rebuild isolation. Validated at
    /// <c>DocumentStore</c> construction: requires <see cref="TenancyStyle.Conjoined"/>
    /// and a quick append mode (rejects <see cref="EventAppendMode.Rich"/> and
    /// <see cref="UseArchivedStreamPartitioning"/>). See
    /// <see cref="Marten.Events.IEventStoreOptions.UseTenantPartitionedEvents"/>.
    /// </summary>
    public bool UseTenantPartitionedEvents { get; set; }

    public IMessageOutbox MessageOutbox { get; set; } = new NulloMessageOutbox();


    public bool EnableUniqueIndexOnEventId { get; set; } = false;

    private readonly List<string> _ignoredIndexes = new();

    public IReadOnlyList<string> IgnoredIndexes => _ignoredIndexes;

    public IEventStoreOptions IgnoreIndex(string indexName)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("Index name must be supplied", nameof(indexName));

        if (!_ignoredIndexes.Contains(indexName))
            _ignoredIndexes.Add(indexName);

        return this;
    }

    /// <summary>
    /// Opt into adding a composite index on (type, seq_id) to the mt_events table.
    /// This can dramatically improve performance for projection rebuilds and async
    /// projections that filter on a small subset of event types, especially when
    /// there are large sequence gaps between matching events.
    /// </summary>
    public bool EnableEventTypeIndex { get; set; } = false;

    /// <summary>
    /// Opt into using bigint (64-bit) types for event version, sequence, and return
    /// values in the mt_quick_append_events and mt_get_next_hi PostgreSQL functions.
    /// This prevents integer overflow when sequence values exceed int32 range (~2.1 billion).
    /// Default is true since Marten 9.0.
    /// </summary>
    public bool EnableBigIntEvents { get; set; } = false;

    /// <summary>
    /// Run the side effects (<c>RaiseSideEffects()</c>) of aggregation projections in the Inline lifecycle too.
    /// Defaults to <c>true</c> since 10.0 (#5812).
    /// </summary>
    public bool EnableSideEffectsOnInlineProjections { get; set; } = true;

    /// <inheritdoc />
    public bool RunBeforeSaveListenersBeforeEventProcessing { get; set; }

    /// <inheritdoc />
    public bool RefuseCollectionsAsEventData { get; set; }

    /// <summary>
    ///     Configure whether event streams are identified with Guid or strings
    /// </summary>
    public override StreamIdentity StreamIdentity
    {
        get => base.StreamIdentity;
        set
        {
            base.StreamIdentity = value;
            StreamIdDbType = value == StreamIdentity.AsGuid ? NpgsqlDbType.Uuid : NpgsqlDbType.Varchar;
        }
    }

    /// <summary>
    ///     Configure the event sourcing storage for multi-tenancy
    /// </summary>
    public TenancyStyle TenancyStyle { get; set; } = TenancyStyle.Single;

    public bool UseIdentityMapForAggregates { get; set; }

    /// <summary>
    ///     Configure the meta data required to be stored for events. By default meta data fields are disabled
    /// </summary>
    [ChildDescription]
    public MetadataConfig MetadataConfig => new(Metadata);

    /// <summary>
    ///     Register an event type with Marten. This isn't strictly necessary for normal usage,
    ///     but can help Marten with asynchronous projections where Marten hasn't yet encountered
    ///     the event type. It can also be used for the event namespace migration.
    /// </summary>
    /// <typeparam name="TEvent"></typeparam>
    /// <returns>Event store options, to allow fluent definition</returns>
    public IEventStoreOptions AddEventType<TEvent>()
    {
        // Keep the historical, unconstrained signature (#4917 had tightened this to `where TEvent : class` so it
        // could new up EventMapping<TEvent> directly -- EventMapping<T> is class-constrained -- but that was a
        // source-breaking change for callers with a `where T : notnull` generic relay). Route through the
        // runtime-Type overload instead; construction goes through the GenericFactoryCache factory in the
        // constructor, and the [DynamicDependency] there keeps it trim-safe.
        AddEventType(typeof(TEvent));
        return this;
    }

    /// <summary>
    ///     Register an event type with Marten. This isn't strictly necessary for normal usage,
    ///     but can help Marten with asynchronous projections where Marten hasn't yet encountered
    ///     the event type
    /// </summary>
    /// <param name="eventType"></param>
    public override void AddEventType(Type eventType)
    {
        // #5735: a union is never stored as itself (BuildEvent unwraps it), so registering one registers
        // each of its cases, nested unions included. Just eventType when it is not a union.
        foreach (var type in eventType.ExpandToCaseTypes())
        {
            _events.FillDefault(type);
            _explicitEventTypes = _explicitEventTypes.AddOrUpdate(type, true);
        }
    }

    // #4515 / jasperfx#1043: the per-event-type binary serializer registry, DefaultBinarySerializer and the
    // [BinaryEvent] resolution are EventRegistry's. IEventStoreOptions' fluent form returns the options.
    IEventStoreOptions IEventStoreOptions.UseBinarySerializer<TEvent>(JasperFx.Events.IEventBinarySerializer serializer)
    {
        UseBinarySerializer<TEvent>(serializer);
        return this;
    }

    // A mapping built before a serializer was configured may have latched the old answer
    protected override void OnBinarySerializersChanged()
    {
        foreach (var mapping in _events)
        {
            mapping.ResetBinarySerializer();
        }
    }

    /// <summary>
    ///     Register an event type with Marten. This isn't strictly necessary for normal usage,
    ///     but can help Marten with asynchronous projections where Marten hasn't yet encountered
    ///     the event type
    /// </summary>
    /// <param name="types"></param>
    public void AddEventTypes(IEnumerable<Type> types)
    {
        types.Each(AddEventType);
    }

    // jasperfx#1043: RegisterTagType (all three forms), TagTypes and FindTagType are EventRegistry's, along
    // with the table-suffix check and the Native AOT remedy in its refusals. #6235: so is auto-discovery from
    // projection identities (AutoDiscoverTagTypes, DiscoverTagTypesFrom, jasperfx#1349); Marten turns it on in
    // the constructor and runs it from Initialize.

    // #6225: TagWith<TEvent>(), TagEventsBy() and the rules behind them live on JasperFx.Events' EventRegistry since
    // JasperFx 3.21.0 (jasperfx#1343), and EventGraph inherits them, so IEventStoreOptions.TagWith / TagEventsBy are
    // implemented by the shared members and the rules are applied by EventRegistry.ApplyEventTags() in BuildEvent().

    /// <summary>
    /// The registered tag rules, as Marten's <see cref="IEventTagRule" />. Kept for compatibility: the rules
    /// themselves are the shared <see cref="JasperFx.Events.EventRegistry.TagRules" /> (JasperFx.Events.Tags'
    /// <c>IEventTagRule</c>), which this wraps.
    /// </summary>
    public new IReadOnlyList<IEventTagRule> TagRules => base.TagRules.Select(x => (IEventTagRule)new SharedEventTagRule(x)).ToList();

    private DcbStorageMode _dcbStorageMode = DcbStorageMode.TagTables;

    /// <summary>
    /// Opt into building <see cref="HStoreTagIndexName" /> without blocking writes to <c>mt_events</c>.
    /// Only has any effect in <see cref="DcbStorageMode.HStore" /> mode. Default is false.
    /// </summary>
    /// <remarks>
    ///     #5268. Turning HStore mode on for an existing store is otherwise a maintenance window: the
    ///     plain <c>CREATE INDEX</c> holds ACCESS EXCLUSIVE for the whole GIN build. With this on the
    ///     index is marked concurrent and Weasel emits whichever form PostgreSQL actually accepts —
    ///     <c>CREATE INDEX CONCURRENTLY</c> on an ordinary table, and under
    ///     <see cref="UseTenantPartitionedEvents" /> (where PostgreSQL refuses <c>CONCURRENTLY</c> on a
    ///     partitioned parent outright) an <c>ON ONLY</c> parent index, a concurrent index per tenant
    ///     partition, and an <c>ALTER INDEX ... ATTACH PARTITION</c> for each. The parent index is
    ///     invalid until the last child is attached, so a half-finished run is visible rather than silent.
    ///     <para>
    ///     Off by default because a concurrent build cannot run inside a transaction, so it changes what
    ///     the generated <c>db-patch</c> / <c>db-dump</c> script is: still correct against a live
    ///     database, no longer runnable as one transactional block.
    ///     </para>
    ///     <para>
    ///     Requires Weasel 9.27.0 or later. 9.26.0 built the per-partition sequence from the table's
    ///     declared partitions, which is empty when they belong to Marten's tenant partition manager
    ///     (weasel#520), so the partitioned case produced a permanently invalid index.
    ///     </para>
    /// </remarks>
    public bool BuildHStoreTagIndexConcurrently { get; set; }

    /// <summary>
    /// How Dynamic Consistency Boundary (DCB) tags are physically stored. Default is
    /// <see cref="DcbStorageMode.TagTables"/> (one table per tag type, the Marten 8 behavior).
    /// Set to <see cref="DcbStorageMode.HStore"/> to store all tags inline on
    /// <c>mt_events.tags</c> using Postgres' <c>hstore</c> extension and avoid LEFT JOINs
    /// on every DCB query.
    /// </summary>
    public DcbStorageMode DcbStorageMode
    {
        get => _dcbStorageMode;
        set
        {
            if (_dcbStorageMode == value) return;
            _dcbStorageMode = value;

            // When switching to HStore, ensure the `hstore` extension is installed AND
            // the Npgsql data source's type catalog is reloaded BEFORE the first user
            // command runs. Npgsql 9 loads its type catalog the first time a physical
            // connection opens; if that happens before `CREATE EXTENSION hstore` runs,
            // the data source never learns about the hstore type and parameter binding
            // for `NpgsqlDbType.Hstore` fails with "isn't present in your database".
            //
            // The physical-connection initializer fires on every newly-opened physical
            // connection, but we only need the extension-create + type-reload once per
            // data source. The captured `Interlocked.CompareExchange` flag ensures the
            // bootstrap runs exactly once; subsequent physical connections from the
            // same pool no-op the initializer.
            if (value == DcbStorageMode.HStore)
            {
                Options.ConfigureNpgsqlDataSourceBuilder(builder =>
                {
                    var bootstrapped = 0;
                    builder.UsePhysicalConnectionInitializer(
                        connection =>
                        {
                            if (Interlocked.CompareExchange(ref bootstrapped, 1, 0) != 0) return;
                            using var cmd = connection.CreateCommand();
                            cmd.CommandText = "CREATE EXTENSION IF NOT EXISTS hstore;";
                            // marten#6060: an extension install is provisioning, not a query
                            cmd.WithProvisioningTimeout(Options.Advanced.Migrator.ProvisioningCommandTimeout);
                            cmd.ExecuteNonQuery();
                            connection.ReloadTypes();
                        },
                        async connection =>
                        {
                            if (Interlocked.CompareExchange(ref bootstrapped, 1, 0) != 0) return;
                            await using var cmd = connection.CreateCommand();
                            cmd.CommandText = "CREATE EXTENSION IF NOT EXISTS hstore;";
                            cmd.WithProvisioningTimeout(Options.Advanced.Migrator.ProvisioningCommandTimeout);
                            await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                            await connection.ReloadTypesAsync(CancellationToken.None).ConfigureAwait(false);
                        });
                });
            }
        }
    }

    public void MapEventType<TEvent>(string eventTypeName) where TEvent : class
    {
        MapEventType(typeof(TEvent), eventTypeName);
    }

    public void MapEventType(Type eventType, string eventTypeName)
    {
        var eventMapping = EventMappingFor(eventType);
        eventMapping.EventTypeName = eventTypeName;
    }

    public IEventStoreOptions Upcast<TEvent>(
        string eventTypeName,
        JsonTransformation? jsonTransformation = null
    ) where TEvent : class
    {
        return Upcast(typeof(TEvent), eventTypeName, jsonTransformation);
    }

    public IEventStoreOptions Upcast(
        Type eventType,
        string eventTypeName,
        JsonTransformation? jsonTransformation = null
    )
    {
        var eventMapping = typeof(EventMapping<>).CloseAndBuildAs<EventMapping>(this, eventType);
        eventMapping.EventTypeName = eventTypeName;
        eventMapping.JsonTransformation(jsonTransformation);
        // #4680: pin the mapping as an upcast target so EventDocumentStorage.Resolve skips
        // its dotnet_type alt-mapping swap on read. Without this, a typed Append of the
        // SOURCE type into the same store registers a concrete EventMapping<TOld> whose
        // DotNetTypeName matches the stored dotnet_type, and the swap shadows the upcaster
        // -- events read back as TOld instead of TNew. See the Bug_4680 regression test.
        eventMapping.IsUpcastTarget = true;

        _byEventName.Fill(eventTypeName, eventMapping);

        return this;
    }

    public IEventStoreOptions Upcast<TOldEvent, TEvent>(
        string eventTypeName,
        Func<TOldEvent, TEvent> upcast
    ) where TOldEvent : class where TEvent : class
    {
        return Upcast(typeof(TEvent), eventTypeName, JsonTransformations.Upcast(upcast));
    }

    public IEventStoreOptions Upcast<TOldEvent, TEvent>(
        Func<TOldEvent, TEvent> upcast
    ) where TOldEvent : class where TEvent : class
    {
        return Upcast(typeof(TEvent), GetEventTypeName<TOldEvent>(), JsonTransformations.Upcast(upcast));
    }

    public IEventStoreOptions Upcast<TOldEvent, TEvent>(
        string eventTypeName,
        Func<TOldEvent, CancellationToken, Task<TEvent>> upcastAsync
    ) where TOldEvent : class where TEvent : class
    {
        return Upcast(typeof(TEvent), eventTypeName, JsonTransformations.Upcast(upcastAsync));
    }

    public IEventStoreOptions Upcast<TOldEvent, TEvent>(
        Func<TOldEvent, CancellationToken, Task<TEvent>> upcastAsync
    ) where TOldEvent : class where TEvent : class
    {
        return Upcast(typeof(TEvent), GetEventTypeName<TOldEvent>(), JsonTransformations.Upcast(upcastAsync));
    }

    public IEventStoreOptions Upcast(params IEventUpcaster[] upcasters)
    {
        foreach (var upcaster in upcasters)
        {
            Upcast(
                upcaster.EventType,
                upcaster.EventTypeName,
                new JsonTransformation(upcaster.FromDbDataReader, upcaster.FromDbDataReaderAsync)
            );
        }

        return this;
    }

    public IEventStoreOptions Upcast<TUpcaster>() where TUpcaster : IEventUpcaster, new()
    {
        var upcaster = new TUpcaster();

        Upcast(
            upcaster.EventType,
            upcaster.EventTypeName,
            new JsonTransformation(upcaster.FromDbDataReader, upcaster.FromDbDataReaderAsync)
        );

        return this;
    }

    /// <summary>
    ///     Override the database schema name for event related tables. By default this
    ///     is the same schema as the document storage
    /// </summary>
    public string DatabaseSchemaName
    {
        get => _databaseSchemaName ?? Options.DatabaseSchemaName;
        set => _databaseSchemaName = value.ToLowerInvariant();
    }

    void IEventStoreOptions.Subscribe(ISubscription subscription)
    {
        Options.Projections.Subscribe(subscription);
    }

    void IEventStoreOptions.Subscribe(ISubscription subscription, Action<ISubscriptionOptions>? configure)
    {
        Options.Projections.Subscribe(subscription, configure);
    }

    IReadOnlyDaemonSettings IReadOnlyEventStoreOptions.Daemon => _store.Options.Projections;

    IReadOnlyList<ISubscriptionSource> IReadOnlyEventStoreOptions.Projections()
    {
        return Options.Projections.All.OfType<ISubscriptionSource>().ToList();
    }

    public IReadOnlyList<IEventType> AllKnownEventTypes()
    {
        return _events.OfType<IEventType>().ToList();
    }

    /// <summary>
    ///     jasperfx#1451: Marten keeps its event mappings in its own cache rather than in <see cref="EventRegistry" />'s,
    ///     so tag discovery is handed them here. The type of a <c>[DcbTag]</c> member on an event registered with
    ///     <c>AddEventType</c> is then registered as a tag type without <c>RegisterTagType</c>.
    /// </summary>
    protected override IEnumerable<Type> KnownEventTypes()
    {
        return _events.Select(x => x.DocumentType).Concat(base.KnownEventTypes()).Distinct().ToList();
    }

    IReadonlyMetadataConfig IReadOnlyEventStoreOptions.MetadataConfig => MetadataConfig;

    public Type IdentityTypeFor(Type aggregateType)
    {
        return new DocumentMapping(aggregateType, Options).IdType;
    }

    public override EventMapping EventMappingFor(Type eventType)
    {
        return _events[eventType];
    }

    internal EventMapping EventMappingFor<T>() where T : class
    {
        return EventMappingFor(typeof(T));
    }

    internal IEnumerable<EventMapping> AllEvents()
    {
        return _events;
    }

    internal EventMapping? EventMappingFor(string eventType)
    {
        return _byEventName[eventType];
    }

    internal EventMapping? TryGetRegisteredMappingForDotNetTypeName(string dotnetTypeName)
    {
        return AllEvents().FirstOrDefault(x => x.DotNetTypeName == dotnetTypeName);
    }

    // #6539: the stored .NET type names already checked, and the mapping each one was checked against, so the
    // check runs once per pair and not once per event row
    private ImHashMap<string, EventMapping> _sharedEventTypeNamesChecked = ImHashMap<string, EventMapping>.Empty;

    /// <summary>
    ///     #6539: an event row whose event type name finds <paramref name="mapping" /> but whose stored .NET type is
    ///     another class, which this store does not know, is read as the mapping's class. That is how an event class
    ///     that moved or was renamed keeps working, so nothing changes, but when the stored class still exists it is
    ///     most likely another event that happens to share the name, and a warning names both. Written once per pair.
    /// </summary>
    internal void WarnIfAnotherClassSharesTheEventTypeName(EventMapping mapping, string dotnetTypeName)
    {
        if (_sharedEventTypeNamesChecked.TryFind(dotnetTypeName, out var checkedAgainst) &&
            ReferenceEquals(checkedAgainst, mapping))
        {
            return;
        }

        _sharedEventTypeNamesChecked = _sharedEventTypeNamesChecked.AddOrUpdate(dotnetTypeName, mapping);

        // A name that no longer loads is a class that moved or was renamed, and a name that loads to the
        // mapping's own class is the same class written another way, such as assembly qualified
        var storedType = ResolveEventType(dotnetTypeName);
        if (storedType == null || storedType == mapping.DocumentType) return;

        var stored = storedType.FullNameInCode();
        var registered = mapping.DocumentType.FullNameInCode();

        _logger.LogWarning("{Message}",
            $"Events stored as {stored} are read as {registered}, because both classes have the event type name '{mapping.EventTypeName}' and only {registered} is registered with this store, so a projection that handles {registered} applies them too. If they are different events, register the stored class with opts.Events.AddEventType<{stored}>() so its events are read as what they are, and give one of the classes its own event type name with opts.Events.MapEventType<T>(name) for the events appended from now on. If {stored} is an old copy of the same event, delete it and this warning goes away (marten#6539).");
    }

    // Fetch additional event aliases that map to these types
    internal IReadOnlySet<string> AliasesForEvents(IReadOnlyCollection<Type> types)
    {
        var aliases = new HashSet<string>();

        foreach (var mapping in _byEventName)
        {
            if (mapping is null)
            {
                continue;
            }

            if (types.Contains(mapping.DocumentType))
            {
                aliases.Add(mapping.Alias);
            }
        }

        return aliases;
    }

    internal bool IsActive(StoreOptions options)
    {
        return _events.Any(x => x.DocumentType != typeof(Archived)) || Options.Projections.IsActive();
    }

    internal string GetStreamIdDBType()
    {
        return StreamIdentity == StreamIdentity.AsGuid ? "uuid" : "varchar";
    }

    internal Type GetStreamIdType()
    {
        return StreamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);
    }

    /// <summary>
    ///     The names <see cref="JasperFx.Events.EventRegistry.ResolveEventType"/> cannot load as written.
    ///     <see cref="Archived"/> and <see cref="Tombstone"/> have moved assembly over Marten's history, so a
    ///     row written under an older name still resolves to them. The type name is compared whole, not as a
    ///     substring, which used to send an application's own <c>*.ArchivedOrder</c> to <see cref="Archived"/>.
    /// </summary>
    protected override Type? LoadEventType(string dotNetTypeName)
    {
        var loaded = base.LoadEventType(dotNetTypeName);
        if (loaded != null) return loaded;

        var comma = dotNetTypeName.IndexOf(',');
        var typeName = (comma < 0 ? dotNetTypeName : dotNetTypeName[..comma]).Trim();

        if (typeName.EndsWith(".Archived", StringComparison.Ordinal)) return typeof(Archived);
        if (typeName.EndsWith(".Tombstone", StringComparison.Ordinal)) return typeof(Tombstone);

        return null;
    }

    /// <summary>
    ///     #5474. Thrown when a Guid stream overload is reached on a store configured for string
    ///     identity, and vice versa. Both messages name the setting that decides it and the overloads
    ///     to use instead, matching Fisher's wording — the old text stated the fact and left the
    ///     reader to find both on their own.
    /// </summary>
    internal const string GuidIdentityMismatchMessage =
        "This Marten event store is configured for Guid stream identity (opts.Events.StreamIdentity = StreamIdentity.AsGuid). Use the Guid stream id overloads, or set opts.Events.StreamIdentity = StreamIdentity.AsString if streams should be keyed by string.";

    /// <inheritdoc cref="GuidIdentityMismatchMessage" />
    internal const string StringIdentityMismatchMessage =
        "This Marten event store is configured for string stream identity (opts.Events.StreamIdentity = StreamIdentity.AsString). Use the string stream key overloads, or set opts.Events.StreamIdentity = StreamIdentity.AsGuid if streams should be keyed by Guid.";

    internal IEventStorage EnsureAsStringStorage(IMartenSession session)
    {
        if (StreamIdentity == StreamIdentity.AsGuid)
        {
            throw new InvalidOperationException(GuidIdentityMismatchMessage);
        }

        return session.EventStorage();
    }

    internal IEventStorage EnsureAsGuidStorage(IMartenSession session)
    {
        if (StreamIdentity == StreamIdentity.AsString)
        {
            throw new InvalidOperationException(StringIdentityMismatchMessage);
        }

        return session.EventStorage();
    }

    internal void Initialize(DocumentStore store)
    {
        _store = store;

        var logger = (_store.Options.Logger() as DefaultMartenLogger)?.Inner ?? NullLogger.Instance;
        _logger = logger;


        _tombstones = new RetryBlock<UpdateBatch>(executeTombstoneBlock, logger, _cancellation.Token);

        // Pre-fill _byEventName so EventMappingFor(string) skips its O(n) AllEvents() walk on first lookup
        // of every registered event-type alias. The name->type cache needs no pre-warming: each mapping
        // seeded it when it was built (RegisterDotNetTypeNames in _events.OnMissing).
        foreach (var mapping in _events)
        {
            mapping.JsonTransformation(null);
            _byEventName.Fill(mapping.EventTypeName, mapping);
        }

        // Pre-warm the aggregate-name -> aggregate-type cache so AggregateTypeFor
        // (and therefore the LINQ-from-aggregate-alias path) doesn't pay the linear
        // AllAggregateTypes() walk on the first lookup of each aggregate alias.
        // AggregateAliasFor fills both directions of EventRegistry's cache.
        foreach (var aggregateType in Options.Projections.AllAggregateTypes())
        {
            AggregateAliasFor(aggregateType);
        }

        // #6235: the shared discovery (jasperfx#1349) keeps the rules Marten's own copy had (#5619, #5649): primitive
        // identities and explicit registrations are left alone, a non-wrapper identity is passed over quietly, and
        // anything else is logged with the explicit RegisterTagType line, never thrown
        // #6331: an identity wrapping a value no tag table can hold is passed over and logged rather than registered
        DiscoverTagTypesFrom(ProjectionsForTagDiscovery(Options.Projections.All, logger), logger);
        AssertTagTypesAreSupported();
        warnAboutInlineSideEffects(logger);

        // #6468: a flat table projection's SQL is compiled when the store is built. It used to be compiled only when
        // something listed the schema objects, which nothing does under AutoCreate.None
        foreach (var flatTable in Options.Projections.All.OfType<Projections.Flattened.FlatTableProjection>())
        {
            flatTable.EnsureCompiled(this);
        }

        // #6459: said here, with the settings that differ, rather than only by a 42883 on some later append
        SharedEventSchemaGuard.Register(this, store, logger);
    }

    internal bool IsDisposed => _isDisposed;

    /// <summary>
    ///     #6144: since 10.0, side effects run on inline projections by default, inside the <c>SaveChangesAsync()</c>
    ///     that touches the projection. In 9.x a <c>RaiseSideEffects()</c> override on an Inline projection never ran,
    ///     so an upgraded application can start publishing messages or appending events on commit without having
    ///     changed a line. Said once per projection at startup, so that shows up in the application's own log.
    /// </summary>
    private void warnAboutInlineSideEffects(ILogger logger)
    {
        foreach (var name in InlineProjectionsThatRaiseSideEffects())
        {
            logger.LogWarning(
                "Inline projection {Projection} overrides RaiseSideEffects(), so its side effects run inside every SaveChangesAsync() that touches it, in the same transaction, and any messages it publishes or events it appends go out with that commit. This is the Marten 10 default; in Marten 9 the override never ran for an Inline projection. Set opts.Events.EnableSideEffectsOnInlineProjections = false to keep the Marten 9 behavior",
                name);
        }
    }

    /// <summary>
    ///     The names of the Inline projections whose side effects run on commit: none unless
    ///     <see cref="EnableSideEffectsOnInlineProjections" /> is on, and then each one that overrides
    ///     <c>RaiseSideEffects()</c> itself.
    /// </summary>
    internal IReadOnlyList<string> InlineProjectionsThatRaiseSideEffects()
        => EnableSideEffectsOnInlineProjections
            ? Options.Projections.InlineProjectionsThatRaiseSideEffects(typeof(EventGraph).Assembly)
            : [];

    public List<Type> GlobalAggregates { get; } = new();

    private NaturalKeyStreamIndex? _naturalKeyStreams;

    /// <summary>
    /// Natural key pointers into the aggregate write cache, so a fetch by natural key can use it too.
    /// </summary>
    /// <summary>
    ///     #6298: the inline projections for the current <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.All" />.
    ///     Built once per published list and swapped in with a compare-and-swap, so a build from a list that was already
    ///     replaced can never stand in for a newer one: the next caller sees the list changed and builds again. Before,
    ///     a <c>Lazy</c> built them once, and a projection registered after the first save never ran inline.
    /// </summary>
    internal IInlineProjection<IDocumentOperations>[] InlineProjections()
    {
        var all = Options.Projections.All;
        var current = Volatile.Read(ref _inlineProjections);
        if (current != null && ReferenceEquals(current.Source, all)) return current.Projections;

        var built = new InlineProjectionSet(all, Options.Projections.BuildInlineProjections(all));
        var witnessed = Interlocked.CompareExchange(ref _inlineProjections, built, current);

        // Lost the race: share the winner's instances when it was built from the same list
        return witnessed != current && witnessed != null && ReferenceEquals(witnessed.Source, all)
            ? witnessed.Projections
            : built.Projections;
    }

    internal NaturalKeyStreamIndex NaturalKeyStreams =>
        LazyInitializer.EnsureInitialized(ref _naturalKeyStreams,
            () => new NaturalKeyStreamIndex(this, AggregateWriteCaching.SizeLimit));

    // CacheAggregatesForWriting<T> is EventRegistry's, unchanged. The write back is no longer a session
    // listener: each DocumentSessionBase owns an AggregateWriteCacheSession (jasperfx#1050), flushed by
    // SaveChangesAsync after a commit the session owns.

    internal DocumentProvider<IEvent>? Provider { get; private set; }

    /// <summary>
    ///     Constructs the closed-shape event document storage adapter for this
    ///     EventGraph and caches it as <see cref="Provider"/>. The closed-shape
    ///     adapter is built reflectively at runtime — no codegen is involved.
    ///     ProviderGraph invokes this on the first IEvent storage request.
    /// </summary>
    internal void AttachTypesSynchronously()
    {
        var closedShape = new Marten.EventStorage.ClosedShapeEventDocumentStorage(Options);
        Provider = new DocumentProvider<IEvent>(closedShape, closedShape, closedShape, closedShape);
    }
}
