using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Archiving;
using Marten.Events.Daemon;
using Marten.Events.Daemon.Internals;
using Marten.Events.Daemon.Progress;
using Marten.Events.Daemon.Switchover;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Events.Schema;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Internal.OpenTelemetry;
using Marten.Internal.Sessions;
using Marten.Schema;
using Marten.Services;
using Marten.Storage;
using Marten.Subscriptions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Polly;
using Weasel.Postgresql.SqlGeneration;
using EventTypeFilter = Marten.Events.Daemon.Internals.EventTypeFilter;
using System.Diagnostics.CodeAnalysis;
using Marten.Util;

namespace Marten;

public partial class DocumentStore: IEventStore<IDocumentOperations, IQuerySession>, ISubscriptionRunner<ISubscription>
{
    // #5741 (jasperfx#1029 part 2): Marten no longer registers NpgsqlException or MartenCommandException with
    // ProjectionExceptions.RegisterTransientExceptionType. What that registration decided was whether an
    // exception thrown by projection code is wrapped as an ApplyEventException. PostgresException derives from
    // NpgsqlException, so a permanent error -- 42703 undefined_column, a permissions failure -- escaped
    // unwrapped, and the paused shard reported it as ShardFailureCategory.Other with no event attached.
    //
    // ProjectionExceptions.IsExceptionTransient now falls back to TransientFailures, which walks the exception
    // graph (so a MartenCommandException wrapper is seen through) and asks Npgsql, whose IsTransient reads the
    // SQLSTATE. A pool timeout, a dropped connection, a deadlock or a serialization failure is still transient; a
    // permanent error is attributed to the event that hit it. A type-only registration cannot say
    // "NpgsqlException { IsTransient: true }", hence none at all.
    //
    // This was unsafe before jasperfx#1064: under SkipApplyErrors a wrapped permanent error would have been
    // dead-lettered event after event. A non-transient DbException anywhere in the graph is now never
    // dead-lettered; it pauses the shard, and ShardFailure.IsTransient reports false.

    /// <summary>
    ///     marten#6416 (jasperfx#1501): two copies of a shard starting from no progression row both run
    ///     <c>InsertProjectionProgress</c>, and the loser fails with a unique violation on <c>mt_event_progression</c>.
    ///     That means another runner owns the shard's progression, the same verdict as a
    ///     <see cref="ProgressionProgressOutOfOrderException" />, so the daemon stops the shard instead of pausing it.
    ///     A unique violation on any other table, a projected document's among them, stays the projection's fault.
    /// </summary>
    internal static bool? IsProgressionFirstInsertConflict(Exception exception)
        => exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
            ? pg.TableName == EventProgressionTable.Name
            : null;

    DatabaseCardinality IEventStore.DatabaseCardinality => Options.Tenancy.Cardinality;

    /// <summary>
    ///     jasperfx#1282 (marten#6152): every aggregate type this store knows, each once. Read alongside
    ///     <see cref="IEventDatabase.FetchAggregateStreamStatsAsync" />, which reports the types found on stored streams.
    /// </summary>
    IReadOnlyList<Type> IEventStore.RegisteredAggregateTypes() => Options.Projections.AllAggregateTypes().Distinct().ToList();

    // #750: gate the daemon's ExtendedProgressionWriter observer on the store's opt-in — without this
    // the observer (which reads IEventStore.ExtendedProgressionEnabled, default false) never fires and
    // the heartbeat/agent_status/pause_reason/running_on_node columns stay NULL. Both the direct
    // opt-in (opts.Events.EnableExtendedProgressionTracking) and CritterWatch's instrumentation
    // adapter converge on this same flag (see SetEventStoreInstrumentation).
    bool IEventStore.ExtendedProgressionEnabled => Options.EventGraph.EnableExtendedProgressionTracking;

    /// <summary>
    ///     jasperfx#914 — Marten's own <c>EventGraph.IsActive</c>: any registered event type other than
    ///     <c>Archived</c>, or any projection or subscription. Computed on every read, never cached: an
    ///     event type registered lazily on first append makes a store that started document-only active.
    /// </summary>
    bool IEventStore.HasEventStore => Options.EventGraph.IsActive(Options);

    bool IEventStore.HasMultipleTenants
    {
        get
        {
            if (Options.Tenancy.Cardinality != DatabaseCardinality.Single) return true;

            if (Options.Events.TenancyStyle == TenancyStyle.Conjoined) return true;

            // 9.0: AllDocumentMappings is lazy now (#4303); materialize
            // before scanning for a Conjoined document type.
            Options.Storage.BuildAllMappings();
            if (Options.Storage.AllDocumentMappings.Any(x => x.TenancyStyle == TenancyStyle.Conjoined)) return true;

            return false;
        }
    }

    // wolverine#3280 + #4862: under per-tenant event partitioning every tenant draws its own
    // mt_events_sequence_<tenant> — independent, overlapping sequences co-located in the one events
    // table. That is true for ANY database topology (a single conjoined database exactly as much as a
    // shard housing multiple tenants), so a store-global agent has no correct progression semantics:
    // the store-global high water is the max across partitions and silently skips a lagging tenant's
    // events (#4862). Hosts that start agents per-identity (Wolverine-managed distribution's
    // StartAgentAsync) must therefore fan out one agent per (database, tenant) whenever the store is
    // tenant-partitioned. The native daemon is unaffected either way — its StartAllAsync already fans
    // out per tenant internally.
    bool IEventStore.DistributesAgentsPerTenant
        => Options.Events.UseTenantPartitionedEvents;

    // jasperfx#420 / marten#4710: the resolved per-database rebuild concurrency cap read by the
    // CLI rebuild path (ProjectionHost.TryRebuildShardsAsync). Explicit configuration on
    // StoreOptions.Projections wins; otherwise derive max(1, MaxPoolSize / 8) from the default
    // database's Npgsql pool so a wide store cannot blow the connection pool during a rebuild
    // while leaving headroom for application traffic. Falls back to null (the historical
    // unbounded fan-out) when no pool signal is reachable.
    int? IEventStore.MaxConcurrentRebuildsPerDatabase
    {
        get
        {
            if (Options.Projections.MaxConcurrentRebuildsPerDatabase.HasValue)
            {
                var configured = Options.Projections.MaxConcurrentRebuildsPerDatabase.Value;
                return configured > 0 ? configured : null;
            }

            try
            {
                using var connection = Options.Tenancy.Default.Database.CreateConnection();
                var poolSize = new NpgsqlConnectionStringBuilder(connection.ConnectionString).MaxPoolSize;
                return Math.Max(1, poolSize / 8);
            }
            catch (Exception)
            {
                // No resolvable default database / connection string (e.g. tenancy models that
                // cannot answer Default before runtime discovery) — stay unbounded.
                return null;
            }
        }
    }

    async ValueTask<IReadOnlyList<IEventDatabase>> IEventStore.AllDatabases()
    {
        // Straight delegation to ITenancy, mirroring IMartenStorage.AllDatabases(). The IMartenDatabase
        // interface does not itself extend IEventDatabase (only the concrete MartenDatabase does), so this
        // projects rather than returning the list directly. See #4570.
        var databases = await Tenancy.BuildDatabases().ConfigureAwait(false);
        return databases.OfType<IEventDatabase>().ToList();
    }

    /// <summary>
    ///     #5658 / jasperfx#1005 — the one database holding <paramref name="tenantId"/>, so a caller waiting
    ///     on or querying a single tenant (Bobcat's <c>AfterAsyncDaemonsCatchUpAsync(tenantId)</c>, the
    ///     correlation query behind wolverine#4962) touches only that database instead of
    ///     <c>AllDatabases()</c>.
    /// </summary>
    /// <remarks>
    ///     Goes through <see cref="ITenancy.TryFindDatabase"/>, never <see cref="ITenancy.FindOrCreateDatabase"/>:
    ///     the latter provisions on SingleServerMultiTenancy and ShardedTenancy, and a lookup must not bring
    ///     an unknown tenant into existence. Single-database tenancy answers its one database for every
    ///     tenant. StaticMultiTenancy (and any custom tenancy) leaves <c>TryFindDatabase</c> at its default,
    ///     which delegates to a <c>FindOrCreateDatabase</c> that throws <see cref="UnknownTenantIdException"/>
    ///     for an unknown id rather than provisioning; that becomes null here. The throw stays in
    ///     StaticMultiTenancy because the document diagnostics read relies on it to refuse an unknown tenant.
    /// </remarks>
    async ValueTask<IEventDatabase?> IEventStore.FindDatabaseForTenantAsync(string tenantId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        try
        {
            var database = await Tenancy.TryFindDatabase(tenantId).ConfigureAwait(false);
            return database as IEventDatabase;
        }
        catch (UnknownTenantIdException)
        {
            return null;
        }
    }

    public EventStoreIdentity Identity { get; }

    IEventRegistry IEventStore<IDocumentOperations, IQuerySession>.Registry => Options.EventGraph;

    public Type IdentityTypeForProjectedType(Type aggregateType)
    {
        return new DocumentMapping(aggregateType, Options).DocumentType;
    }

    string IEventStore<IDocumentOperations, IQuerySession>.DefaultDatabaseName =>
        Options.Tenancy.Default.Database.Identifier;

    ErrorHandlingOptions IEventStore<IDocumentOperations, IQuerySession>.ContinuousErrors =>
        Options.Projections.Errors;

    ErrorHandlingOptions IEventStore<IDocumentOperations, IQuerySession>.RebuildErrors =>
        Options.Projections.RebuildErrors;

    IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> IEventStore<IDocumentOperations, IQuerySession>.
        AllShards()
    {
        return Options.Projections.AllShards();
    }

    Meter IEventStore.Meter => Options.OpenTelemetry.Meter;

    ActivitySource IEventStore.ActivitySource => MartenTracing.ActivitySource;

    TimeProvider IEventStore<IDocumentOperations, IQuerySession>.TimeProvider => Options.Events.TimeProvider;

    string IEventStore.MetricsPrefix => "marten";

    AutoCreate IEventStore<IDocumentOperations, IQuerySession>.AutoCreateSchemaObjects =>
        Options.AutoCreateSchemaObjects;

    async Task IEventStore<IDocumentOperations, IQuerySession>.RewindSubscriptionProgressAsync(
        IEventDatabase database, string subscriptionName, CancellationToken token,
        long? sequenceFloor)
    {
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        var names = Options
            .Projections
            .AllShards()
            .Where(x => x.Name.Name.EqualsIgnoreCase(subscriptionName) || x.Name.Identity == subscriptionName)
            .Select(x => x.Name)
            .ToArray();

        // jasperfx#487 / wolverine#3280: under per-tenant event partitioning the daemon rewinds a tenant
        // agent's progression with that agent's OWN identity, "{Name}:{ShardKey}:{tenantId}" -- every time a
        // subscription's starting position seeds the row before the agent runs (SubscribeFromPresent and
        // friends). AllShards() only carries the store-global identities, so resolve the registered base
        // shard and rewind that one tenant's row.
        var tenantShard = names.Length == 0 ? findTenantShard(subscriptionName) : null;
        if (tenantShard != null)
        {
            names = [tenantShard];
        }

        // marten#6519: the daemon seeds the first position of a copy when its projection doesn't start at the first event
        var copyShard = names.Length == 0 ? findCopyShard(subscriptionName) : null;
        if (copyShard != null)
        {
            names = [copyShard];
        }

        if (names.Length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(subscriptionName),
                $"Unknown subscription name '{subscriptionName}'. Available options are {Options.Projections.AllShards().Select(x => x.Name.Name).Distinct().Join(", ")}");
        }

        foreach (var name in names.SelectMany(withMembersOfCopy))
        {
            queueNameAnyone(session);

            if (sequenceFloor.Value == 0)
            {
                session.QueueSqlCommand($"delete from {Options.EventGraph.ProgressionTable} where name = ?",
                    name.Identity);
            }
            else
            {
                // marten#6005: a position is written before the shard's first batch, so its fence goes here
                queueFenceFor(session, name);

                session.QueueSqlCommand(
                    // #4981: keep last_updated in step with the rewound progress on the update branch
                $"insert into {Options.EventGraph.ProgressionTable} (name, last_seq_id) values (?, ?) on conflict (name) do update set last_seq_id = ?, last_updated = transaction_timestamp()",
                    name.Identity, sequenceFloor, sequenceFloor);
            }
        }

        // marten#6003: an identity parked above the new floor parks again when the shard gets there, and the slice
        // index rows above it are written again. The parks below the floor stay: those identities are still frozen.
        foreach (var name in names)
        {
            queueParkedRewind(session, name, sequenceFloor ?? 0);
        }

        if ((tenantShard ?? copyShard) is { TenantId: not null } oneTenant)
        {
            // Only this tenant's dead letters for this shard: every tenant draws its own sequence, so the
            // floor names nothing in any other tenant's events
            var projectionName = oneTenant.Name;
            var shardKey = oneTenant.ShardKey;
            var tenantId = oneTenant.TenantId;
            var version = DeadLetterEvent.VersionOf(oneTenant);
            session.DeleteWhere<DeadLetterEvent>(x =>
                x.ProjectionName == projectionName && x.ShardName == shardKey && x.TenantId == tenantId &&
                (x.ProjectionVersion == null || x.ProjectionVersion == version) &&
                x.EventSequence >= sequenceFloor);
        }
        else if (copyShard is { TenantId: null })
        {
            // The copy's own, under its own name. Those of the live shard stay
            var projectionName = copyShard.Name;
            var shardKey = copyShard.ShardKey;
            session.DeleteWhere<DeadLetterEvent>(x =>
                x.ProjectionName == projectionName && x.ShardName == shardKey && x.EventSequence >= sequenceFloor);
        }
        else
        {
            // Rewind previous DeadLetterEvents because you're going to replay them all anyway. marten#6541: only
            // those of the shards that are rewound, so another version of the projection keeps what it skipped. A
            // dead letter from before the version was recorded goes with any version, as it did.
            foreach (var name in names)
            {
                var projectionName = name.Name;
                var shardKey = name.ShardKey;
                var version = DeadLetterEvent.VersionOf(name);
                session.DeleteWhere<DeadLetterEvent>(x =>
                    x.ProjectionName == projectionName && x.ShardName == shardKey &&
                    (x.ProjectionVersion == null || x.ProjectionVersion == version) &&
                    x.EventSequence >= sequenceFloor);
            }
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    // A tenant agent's identity on a tenant-partitioned store, when its base shard is registered. Exact
    // store-global identities are matched first by the caller, mirroring the daemon's StartAgentAsync.
    private ShardName? findTenantShard(string identity)
    {
        if (!Options.Events.UseTenantPartitionedEvents) return null;
        if (!ShardName.TryParse(identity, out var shard) || shard?.TenantId == null) return null;

        var baseIdentity = ShardName.Compose(shard.Name, shard.ShardKey, null, shard.Version).Identity;
        return Options.Projections.AllShards().Any(x => x.Name.Identity == baseIdentity) ? shard : null;
    }

    // marten#6519: the members of a composite have progression rows of their own, which its batches only move when they are
    // there. The switch needs them at the composite's position, so a copy that starts at a later event gets them too.
    // A live composite is left as it is (marten#6276): the switch sets the rows of its members itself
    private IEnumerable<ShardName> withMembersOfCopy(ShardName name)
    {
        if (!name.IsCopy) return [name];

        var live = name.ForLive();
        var registered = ShardName.Compose(live.Name, live.ShardKey, null, live.Version).Identity;
        var source = Options.Projections.All.FirstOrDefault(x => x.Shards().Any(shard => shard.Name.Identity == registered));
        if (source is not CompositeProjection { LeavesUnchangedMembersAlone: false } composite) return [name];

        return composite.AllProjections().SelectMany(x => x.Shards())
            .Select(x => ShardName.Compose(x.Name.Name, x.Name.ShardKey, live.TenantId, x.Name.Version).ForCopy())
            .Prepend(name);
    }

    // The shard of a projection's copy, when the live shard it belongs to is registered
    private ShardName? findCopyShard(string identity)
    {
        if (!Options.Projections.EnableSwitchover) return null;
        if (!ShardName.TryParse(identity, out var shard) || shard is not { IsCopy: true }) return null;

        var live = shard.ForLive().Identity;
        return Options.Projections.AllShards().Any(x => x.Name.Identity == live) || findTenantShard(live) != null ? shard : null;
    }

    async Task IEventStore<IDocumentOperations, IQuerySession>.RewindAgentProgressAsync(IEventDatabase database,
        string shardName, CancellationToken token, long sequenceFloor)
    {
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        if (sequenceFloor > 0)
        {
            queueNameAnyone(session);
            session.QueueSqlCommand(
                // #4981: keep last_updated in step with the rewound progress on the update branch
                $"insert into {Options.EventGraph.ProgressionTable} (name, last_seq_id) values (?, ?) on conflict (name) do update set last_seq_id = ?, last_updated = transaction_timestamp()",
                shardName, sequenceFloor, sequenceFloor);

            // marten#6003: as RewindSubscriptionProgressAsync
            if (ShardName.TryParse(shardName, out var parsed) && parsed != null)
            {
                queueParkedRewind(session, parsed, sequenceFloor);
            }
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    Task IEventStore<IDocumentOperations, IQuerySession>.TeardownExistingProjectionStateAsync(IEventDatabase database, string subscriptionName, CancellationToken token)
        => teardownExistingProjectionStateAsync(database, subscriptionName, false, token);

    // jasperfx#1571: before a rebuild that takes the identities and their events from the slice index
    Task IEventStore<IDocumentOperations, IQuerySession>.TeardownKeepingSliceIndexAsync(IEventDatabase database,
        string subscriptionName, string? tenantId, CancellationToken token)
        => tenantId == null
            ? teardownExistingProjectionStateAsync(database, subscriptionName, true, token)
            : teardownForTenantAsync(database, subscriptionName, tenantId, true, token);

    private async Task teardownExistingProjectionStateAsync(IEventDatabase database, string subscriptionName,
        bool keepSliceIndex, CancellationToken token)
    {
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(subscriptionName));

        if (source == null)
        {
            throw new ArgumentOutOfRangeException(nameof(subscriptionName));
        }

        if (source is CompositeProjection composite)
        {
            foreach (var leafSource in composite.AllProjections())
            {
                teardownProjectionStorage(leafSource, session, keepSliceIndex);
            }

            // #5175: the parent composite goes through the SAME teardown as any other source rather
            // than only having its progression rows dropped. Previously its own AsyncOptions were
            // never consulted at all, so `composite.Options.DeleteViewTypeOnTeardown<T>()` and
            // `composite.Options.TeardownDataOnRebuild = false` were silent no-ops.
            teardownProjectionStorage(composite, session, keepSliceIndex);
        }
        else
        {
            teardownProjectionStorage(source, session, keepSliceIndex);
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    async Task IEventStore<IDocumentOperations, IQuerySession>.DeleteProjectionProgressAsync(IEventDatabase database, string subscriptionName, CancellationToken token)
    {
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(subscriptionName));

        if (source == null)
        {
            throw new ArgumentOutOfRangeException(nameof(subscriptionName));
        }

        foreach (var agent in source.Shards())
        {
            session.QueueOperation(new DeleteProjectionProgress(Events, agent.Name.Identity));
        }

        queueDeleteOfOtherShardCounts(session, source);

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    // marten#6005: the progress this projection version had with any ShardCount, and the fence of its ranges
    private void queueDeleteOfOtherShardCounts(IDocumentSession session,
        IProjectionSource<IDocumentOperations, IQuerySession> source)
    {
        // Never in ranges, see ProjectionOptions.ShardCountRefusal
        if (Options.Events.UseTenantPartitionedEvents) return;

        session.QueueOperation(new DeleteProgressOfEveryShardCount(Events, source.Name, source.Version));
    }

    // marten#6519: a rewind moves the position of a projection whatever was switched, see ProgressionGuard
    private void queueNameAnyone(IDocumentSession session)
    {
        if (Options.Projections.EnableSwitchover) session.QueueSqlCommand(ProgressionGuard.NameAnyone());
    }

    // marten#6005: see FenceUnslicedShard
    private void queueFenceFor(IDocumentSession session, ShardName shard)
    {
        // marten#6519: nothing is fenced for a copy, as in ProjectionBatch.RecordProgress
        if (shard.IsCopy || !FenceUnslicedShard.IsNeededFor(shard)) return;

        session.QueueOperation(new FenceUnslicedShard(Events, shard));

        // Also what a rebuild from a later sequence than 0 writes, and nothing here says which it is
        session.QueueOperation(new AssertShardLayout(Events, shard, isRebuild: true));
    }

    // marten#6005: what a rebuild does about the progress the projection version had with another ShardCount. A node with
    // the old number has no moment to commit or to start a shard, and one with the new number doesn't start its shards
    // beside the ones that replay, until FinishShardLayoutRebuild. Nothing happens to a projection that always had one.
    private void queueShardLayoutOfRebuild(IDocumentSession session,
        IProjectionSource<IDocumentOperations, IQuerySession> source)
    {
        if (Options.Events.UseTenantPartitionedEvents) return;

        if (source.Shards().FirstOrDefault() is { } shard && FenceUnslicedShard.IsNeededFor(shard.Name))
        {
            queueDeleteOfOtherShardCounts(session, source);
            session.QueueOperation(new FenceUnslicedShard(Events, shard.Name, ShardLayout.RebuildFence));
        }
        else
        {
            session.QueueOperation(new FenceFormerRanges(Events, source.Name, source.Version));
        }
    }

    // marten#6005: the rebuild that queueShardLayoutOfRebuild() began is done
    private async Task finishShardLayoutRebuildAsync(IEventDatabase database, string projectionName,
        CancellationToken token)
    {
        if (Options.Events.UseTenantPartitionedEvents) return;

        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName));
        if (source?.Shards().FirstOrDefault() is not { } shard) return;

        await using var session = LightweightSession(SessionOptions.ForDatabase((IMartenDatabase)database));
        session.QueueOperation(new FinishShardLayoutRebuild(Events, shard.Name));
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// #4596 Phase 1 Session 4 + Phase 2c — override the jasperfx#407
    /// default-throwing per-tenant overload. Non-null <paramref name="tenantId"/>
    /// scopes the whole pre-rebuild reset to that one tenant:
    /// <list type="bullet">
    ///   <item><description>Per-tenant progression row(s) for every registered shard
    ///   (the <c>{ProjName}:{ShardKey}:{tenantId}</c> identities) — Session 4 work.</description></item>
    ///   <item><description><b>Per-tenant projected documents</b> for every leaf
    ///   (composite member or single source) of the projection — Phase 2c. Uses
    ///   <see cref="AsyncOptionsExtensions.TeardownForTenant"/> which emits
    ///   <c>DELETE FROM &lt;table&gt; WHERE tenant_id = '$tenant'</c> instead of
    ///   TRUNCATE, so other tenants' rows are untouched.</description></item>
    ///   <item><description>Tenant-scoped <see cref="DeadLetterEvent"/>s for the projection.</description></item>
    /// </list>
    /// JasperFx Phase 2b's <c>rebuildProjectionForTenant</c> explicitly does NOT call
    /// the store-global <c>TeardownExistingProjectionStateAsync</c> (that would wipe
    /// every other tenant's data) — this method is the only Marten-side hook fired
    /// before a per-tenant rebuild starts, so the tenant-scoped doc teardown rides
    /// along with the progression delete. Null <paramref name="tenantId"/> preserves
    /// today's "drop every shard progression row for this projection" semantics
    /// (no docs touched — the rebuild path uses TeardownExistingProjectionStateAsync
    /// for that).
    /// </summary>
    async Task IEventStore<IDocumentOperations, IQuerySession>.DeleteProjectionProgressAsync(
        IEventDatabase database, string subscriptionName, string? tenantId, CancellationToken token)
    {
        if (tenantId == null)
        {
            await ((IEventStore<IDocumentOperations, IQuerySession>)this)
                .DeleteProjectionProgressAsync(database, subscriptionName, token).ConfigureAwait(false);
            return;
        }

        await teardownForTenantAsync(database, subscriptionName, tenantId, false, token).ConfigureAwait(false);
    }

    private async Task teardownForTenantAsync(IEventDatabase database, string subscriptionName, string tenantId,
        bool keepSliceIndex, CancellationToken token)
    {
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);
        sessionOptions.AllowAnyTenant = true;
        await using var session = LightweightSession(sessionOptions);

        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(subscriptionName));
        if (source == null)
        {
            throw new ArgumentOutOfRangeException(nameof(subscriptionName));
        }

        // #6521: the rows of a flat table have no tenant. A store-wide rebuild has emptied the table already when
        // it gets here with its first tenant. The daemon refuses a rebuild of one tenant, and so does the store for
        // whoever asks it directly.
        if (StoreWideRebuild.Current?.HasTornDown(source.Name) != true &&
            RefusalForOneTenant(source.Name, tenantId) is { } refusal)
        {
            throw refusal;
        }

        queueTeardownForTenant(source, session, tenantId, keepSliceIndex);

        // Note: DeadLetterEvent intentionally NOT wiped here. The store-global
        // teardown wipes them blanket-style, but jasperfx#407 Phase 2b's
        // per-tenant rebuild is single-tenant-scoped — the dead-letter table is
        // store-global and doesn't have a `tenant_id` column to scope on. Stale
        // entries from a previous failed apply will re-fire (or not) on the
        // rebuild and self-correct.

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    private void queueTeardownForTenant(IProjectionSource<IDocumentOperations, IQuerySession> source,
        IDocumentSession session, string tenantId, bool keepSliceIndex = false)
    {
        // Tenant-scoped doc teardown — same set of leaves the store-global
        // TeardownExistingProjectionStateAsync visits, but DELETE WHERE tenant_id
        // = $tenant instead of TRUNCATE.
        if (source is CompositeProjection composite)
        {
            foreach (var leafSource in composite.AllProjections())
            {
                teardownProjectionStorageForTenant(leafSource, session, tenantId);
            }

            // #5175: same as the store-global twin -- the composite's own teardown rules apply too.
            teardownProjectionStorageForTenant(composite, session, tenantId);
        }
        else
        {
            teardownProjectionStorageForTenant(source, session, tenantId);
        }

        // A composite's members keep progression rows of their own, per tenant like the composite's, and the
        // store-global teardown drops them with each leaf. Leaving them here made the rebuild's first batch,
        // which inserts every member's progression from the floor, fail on pk_mt_event_progression.
        IEnumerable<IProjectionSource<IDocumentOperations, IQuerySession>> progressed = source is CompositeProjection members
            ? members.AllProjections().Append(source)
            : [source];

        foreach (var agent in progressed.SelectMany(x => x.Shards()))
        {
            // Compose the per-tenant ShardName so its Identity carries the
            // trailing :tenantId — that's the row this DELETE targets.
            var tenantShardName = ShardName.Compose(agent.Name.Name, agent.Name.ShardKey, tenantId, agent.Name.Version);
            session.QueueOperation(new DeleteProjectionProgress(Events, tenantShardName.Identity));
        }

        // marten#6003: the tenant's parked identities and slice index rows for this projection, as the store-global
        // teardown clears them for every tenant
        foreach (var leaf in progressed)
        {
            session.QueueSqlCommand(
                $"delete from {Events.DatabaseSchemaName}.{ParkedIdentitiesTable.Name} where projection_name = ? and greatest(projection_version, 1) = ? and tenant_id = ?",
                leaf.Name, parkedVersionOf(leaf.Version), tenantId);

            if (!keepSliceIndex && sliceIndexTableFor(leaf.Name, leaf.Version) is { } sliceIndex)
            {
                session.QueueSqlCommand($"delete from {Events.DatabaseSchemaName}.{sliceIndex} where tenant_id = ?",
                    tenantId);
            }
        }
    }

    // Another version may run beside the one that is rebuilt, and what it has parked is not touched. It would lose the
    // events it holds back otherwise. Versions 0 and 1 are the same version.
    private static int parkedVersionOf(uint version) => (int)Math.Max(1, version);

    // marten#6003: the slice index table of a registered projection version that keeps one, or null
    private string? sliceIndexTableFor(string projectionName, uint version)
    {
        var name = SliceIndexTable.NameFor(projectionName, version);
        return Options.EventGraph.SliceIndexTables().Any(x => x.Identifier.Name == name) ? name : null;
    }

    // marten#6003: a rewind of one shard to a floor. A park whose failing event is above the floor goes, because the
    // shard parks it again when it gets there; the slice index rows above the floor go, because they are written again.
    private void queueParkedRewind(IDocumentSession session, ShardName name, long floor)
    {
        var schema = Events.DatabaseSchemaName;
        if (name.TenantId == null)
        {
            session.QueueSqlCommand(
                $"delete from {schema}.{ParkedIdentitiesTable.Name} where projection_name = ? and projection_version = ? and shard_key = ? and first_failing_seq > ?",
                name.Name, (int)name.Version, name.ShardKey, floor);
        }
        else
        {
            session.QueueSqlCommand(
                $"delete from {schema}.{ParkedIdentitiesTable.Name} where projection_name = ? and projection_version = ? and shard_key = ? and tenant_id = ? and first_failing_seq > ?",
                name.Name, (int)name.Version, name.ShardKey, name.TenantId, floor);
        }

        // jasperfx#1571: the members of a composite are rewound with it
        var source = Options.Projections.All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(name.Name));
        var indexes = source is CompositeProjection composite
            ? composite.AllProjections().Select(x => sliceIndexTableFor(x.Name, x.Version))
            : [sliceIndexTableFor(name.Name, name.Version)];

        foreach (var sliceIndex in indexes.OfType<string>())
        {
            if (name.TenantId == null)
            {
                session.QueueSqlCommand($"delete from {schema}.{sliceIndex} where seq_id > ?", floor);
            }
            else
            {
                session.QueueSqlCommand($"delete from {schema}.{sliceIndex} where tenant_id = ? and seq_id > ?",
                    name.TenantId, floor);
            }
        }
    }

    private void teardownProjectionStorageForTenant(IProjectionSource<IDocumentOperations, IQuerySession> source,
        IDocumentSession session, string tenantId)
    {
        // #6521: only reached in a store-wide rebuild, which empties a flat table for every tenant at once
        if (source is FlatTableProjection) return;

        if (source.Options.TeardownDataOnRebuild)
        {
            source.Options.TeardownForTenant(session, tenantId, Options);
        }
    }

    private void teardownProjectionStorage(IProjectionSource<IDocumentOperations, IQuerySession> source,
        IDocumentSession session, bool keepSliceIndex = false)
    {
        // #6521: the table of a flat table inside a composite is known once the projection is compiled
        if (source is FlatTableProjection flatTable) flatTable.EnsureCompiled(Events);

        if (source.Options.TeardownDataOnRebuild)
        {
            source.Options.Teardown(session, Options);
        }

        foreach (var agent in source.Shards())
        {
            session.QueueOperation(new DeleteProjectionProgress(Events, agent.Name.Identity));
        }

        queueShardLayoutOfRebuild(session, source);

        // Rewind previous DeadLetterEvents because you're going to replay them all anyway. marten#6541: only this
        // version's, so another version that runs beside it keeps the record of what it skipped. A dead letter from
        // before the version was recorded goes with any version, as it did.
        var projectionName = source.Name;
        var deadLetterVersion = parkedVersionOf(source.Version);
        session.DeleteWhere<DeadLetterEvent>(x =>
            x.ProjectionName == projectionName &&
            (x.ProjectionVersion == null || x.ProjectionVersion == deadLetterVersion));

        // marten#6003: a rebuild re-folds every identity, so nothing stays parked, and it writes the slice index
        // again from its start
        session.QueueSqlCommand(
            $"delete from {Events.DatabaseSchemaName}.{ParkedIdentitiesTable.Name} where projection_name = ? and greatest(projection_version, 1) = ?",
            source.Name, parkedVersionOf(source.Version));

        if (!keepSliceIndex && sliceIndexTableFor(source.Name, source.Version) is { } sliceIndex)
        {
            session.QueueSqlCommand($"delete from {Events.DatabaseSchemaName}.{sliceIndex}");
        }

        // #4788: a [NaturalKey] aggregate maintains its mt_natural_key_X lookup table via the
        // auto-registered NaturalKeyProjection on the inline-append path. Teardown of the parent
        // projection must also wipe the natural-key table so the rebuild path repopulates it from
        // scratch (the rebuild itself re-emits the upserts via StartProjectionBatchAsync).
        if (source is IAggregateProjection aggregateSource && aggregateSource.NaturalKeyDefinition != null)
        {
            var naturalKeyTable =
                $"{Events.DatabaseSchemaName}.mt_natural_key_{aggregateSource.NaturalKeyDefinition.AggregateType.Name.ToLowerInvariant()}";
            session.QueueSqlCommand($"delete from {naturalKeyTable}");
        }
    }

    public async ValueTask<IProjectionBatch<IDocumentOperations, IQuerySession>> StartProjectionBatchAsync(
        EventRange range, IEventDatabase database, ShardExecutionMode mode,
        AsyncOptions projectionOptions,
        CancellationToken token)
    {
        await database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);
        await addMissingPartitionsOnceAsync(token).ConfigureAwait(false);
        var sessionOptions = SessionOptions.ForDatabase((IMartenDatabase)database);

        // This can only cause problems, so shut this down!
        sessionOptions.AllowAnyTenant = true;

        // Opt into identity mechanics for Event Projections that require that
        if (projectionOptions.EnableDocumentTrackingByIdentity)
        {
            sessionOptions.Tracking = DocumentTracking.IdentityOnly;
        }
        else
        {
            sessionOptions.Tracking = DocumentTracking.None;
        }

        var session = (DocumentSessionBase)OpenSession(sessionOptions);

        // #4685: pass the actual execution mode through. This used to hardcode
        // ShardExecutionMode.Rebuild — harmless while ProjectionUpdateBatch.Mode was unused,
        // but the BulkWriter (binary COPY) rebuild flush keys off the batch's mode, and a
        // continuous batch masquerading as Rebuild would wrongly opt into it.
        var batch = new ProjectionUpdateBatch(Options.Projections, session, mode, token)
        {
            ShouldApplyListeners = mode == ShardExecutionMode.Continuous && range.Events.Any()
        };

        if (mode == ShardExecutionMode.Continuous)
        {
            await batch.SpinUpMessageBatchAsync(session).ConfigureAwait(false);
        }

        var projectionBatch = new ProjectionBatch(session, batch, mode) { ReadGuard = range.ReadGuard };

        await projectionBatch.RecordProgress(range).ConfigureAwait(false);

        // #4788: when rebuilding a snapshot whose aggregate has a [NaturalKey], re-emit the
        // natural-key upserts for this page's events. ApplyAsync on the inline path drives off
        // newly-appended StreamActions and never fires during rebuild — without this hook the
        // mt_natural_key_X table stays empty after teardown. Routing the upsert SQL through
        // ProjectionBatch.SessionForTenant returns a ProjectionDocumentSession whose work-tracker
        // IS the ProjectionUpdateBatch, so the operations flush alongside the rebuilt snapshots
        // inside the same batch transaction.
        // marten#6519: not for a copy of the projection's tables. The keys are the live projection's, and it writes them.
        if (mode == ShardExecutionMode.Rebuild && range.Events.Any() && CopyTables == null)
        {
            var naturalKeySource = Options.Projections.All
                .FirstOrDefault(s => s.Name.EqualsIgnoreCase(range.ShardName.Name))
                as IAggregateProjection;
            if (naturalKeySource?.NaturalKeyDefinition == null)
            {
                naturalKeySource = null;
            }

            if (naturalKeySource != null)
            {
                var naturalKeyProjection = new NaturalKeyProjection(Options.EventGraph, naturalKeySource.NaturalKeyDefinition!);
                foreach (var byTenant in range.Events.GroupBy(e => e.TenantId ?? StorageConstants.DefaultTenantId))
                {
                    var ops = projectionBatch.SessionForTenant(byTenant.Key);
                    naturalKeyProjection.QueueUpsertsForEvents(ops, byTenant);
                }
            }
        }

        return projectionBatch;
    }

    /// <summary>
    ///     #5587. The pipeline handed to <see cref="ResilientEventLoader" />, which is deliberately empty.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The decorator used to be given <c>Options.ResiliencePipeline</c>, which is the same object the
    ///         <see cref="QuerySession" /> underneath it already runs every command through
    ///         (<c>QuerySession.Execution.cs</c>). <see cref="EventLoader" /> opens a session per call, so the two
    ///         nested: both 3-retry, so one handled failure was executed up to <b>sixteen</b> times, with the
    ///         backoff compounding the same way.
    ///     </para>
    ///     <para>
    ///         The inner one is the right place to keep it. That is where the command actually runs, and where
    ///         <see cref="AutoClosingLifetime" /> opens a fresh connection for every attempt -- the outer one
    ///         would replay through a session it did not create and cannot reason about. So the decorator keeps
    ///         what only it can do (loading metrics, and the <c>EventLoaderException</c> wrap that carries the
    ///         shard name and database) and stops retrying.
    ///     </para>
    ///     <para>
    ///         This matters more since JasperFx 2.80.1 (jasperfx#948): until then
    ///         <c>ResilientEventLoader.LoadAsync</c> returned the pipeline's task without awaiting it inside its
    ///         own try, so the outer pipeline's handler was largely unreachable for an async failure. Fixing that
    ///         upstream is what turned this from latent into live.
    ///     </para>
    /// </remarks>
    internal static ResiliencePipeline DaemonLoaderPipeline => ResiliencePipeline.Empty;

    // jasperfx#1256: the daemon's batch pipeline, set per store with StoreOptions.ConfigureDaemonPolly()
    ResiliencePipeline IEventStore<IDocumentOperations, IQuerySession>.ResiliencePipeline =>
        Options.DaemonResiliencePipeline;

    IEventLoader IEventStore<IDocumentOperations, IQuerySession>.BuildEventLoader(IEventDatabase database,
        ILogger loggerFactory, EventFilterable filtering, AsyncOptions shardOptions)
    {
        var filters = buildEventLoaderFilters(filtering).ToArray();
        var inner = new EventLoader(this, (MartenDatabase)database, shardOptions, filters,
            filtering.IncludeArchivedEvents) { IncludeEventTags = includeEventTags(filtering) };
        return new ResilientEventLoader(DaemonLoaderPipeline, inner, database);
    }

    /// <summary>
    /// #4596 Phase 2c — consume jasperfx#407 Phase 2c's 5-arg BuildEventLoader
    /// overload, which threads <see cref="ShardName"/> (and therefore the
    /// shard's tenant slot) into the loader. Per-tenant rebuilds rebind the
    /// shard via <c>ShardName.ForTenant(tenantId)</c> before reaching here, so
    /// the loader can add a literal <c>d.tenant_id = '{tenantId}'</c> predicate
    /// to its SQL — partition-pruning <c>mt_events</c> AND ensuring the
    /// per-tenant execution never sees another tenant's events (which would
    /// route doc writes via <see cref="IEvent.TenantId"/> to the wrong tenant
    /// on a rebuild for someone else). The 4-arg explicit-interface override
    /// above stays compiled in case any caller (or out-of-tree composite stage)
    /// still routes through it.
    /// </summary>
    IEventLoader IEventStore<IDocumentOperations, IQuerySession>.BuildEventLoader(IEventDatabase database,
        ILogger loggerFactory, EventFilterable filtering, AsyncOptions shardOptions, ShardName shardName)
    {
        var filters = buildEventLoaderFilters(filtering).ToArray();

        // marten#6005: a shard with a range of the streams reads only theirs. Last, so that the cheaper filters come
        // before the hash.
        if (SliceRange.TryParse(shardName.ShardKey, out var range))
        {
            filters = [.. filters, new SliceRangeFilter(Options.EventGraph.StreamIdentity, range)];
        }

        var inner = new EventLoader(this, (MartenDatabase)database, shardOptions, filters,
            filtering.IncludeArchivedEvents, shardName) { IncludeEventTags = includeEventTags(filtering) };
        return new ResilientEventLoader(DaemonLoaderPipeline, inner, database);
    }

    // A composite loads the events once for all of its members, so it reads the stored tags back when any member
    // groups by them (IdentityFromTag, a SingleTagProjection, an [AggregateByTag] snapshot, jasperfx#1420). The
    // composite itself never sets IncludeEventTags.
    private static bool includeEventTags(EventFilterable filtering)
        => filtering.IncludeEventTags
           || filtering is JasperFx.Events.Projections.Composite.CompositeProjection<IDocumentOperations, IQuerySession> composite
           && composite.AllProjections().OfType<EventFilterable>().Any(x => x.IncludeEventTags);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    private IEnumerable<ISqlFragment> buildEventLoaderFilters(EventFilterable filterable)
        => buildEventLoaderFilters(filterable.IncludedEventTypes, filterable.StreamType,
            filterable.IncludeArchivedEvents,
            filterable is IAggregateProjection aggregateProjection ? [aggregateProjection.AggregateType] : []);

    /// <summary>
    ///     The daemon loader's filters, from their parts. The per-identity rebuild loader (marten#6071) builds the
    ///     same filters from an <see cref="IdentityRebuildEventRequest" />, which carries no projection.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType for Compacted<T>, as the daemon loader always has. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055",
        Justification = "Compacted<T> over a registered aggregate type, as the daemon loader always has.")]
    internal IEnumerable<ISqlFragment> buildEventLoaderFilters(IReadOnlyCollection<Type> includedEventTypes,
        Type? streamType, bool includeArchivedEvents, IReadOnlyCollection<Type> aggregateTypes)
    {
        if (includedEventTypes.Any() && !includedEventTypes.Any(x => x.IsAbstract || x.IsInterface))
        {
            // We want to explicitly add in the archived event
            var allTypes = includedEventTypes.Concat([typeof(Archived)]).ToArray();
            foreach (var aggregateType in aggregateTypes)
            {
                var compactedType = typeof(Compacted<>).MakeGenericType(aggregateType);
                allTypes = allTypes.Concat([compactedType])
                    .ToArray();
            }

            yield return new EventTypeFilter(Options.EventGraph, allTypes);


        }

        if (streamType != null)
        {
            yield return new AggregateTypeFilter(streamType, Options.EventGraph);
        }

        if (!includeArchivedEvents)
        {
            yield return IsNotArchivedFilter.Instance;
        }

        if (Options.EventGraph.EnableEventSkippingInProjectionsOrSubscriptions)
        {
            yield return IsNotSkippedFilter.Instance;
        }
    }

    IDocumentOperations IEventStore<IDocumentOperations, IQuerySession>.OpenSession(IEventDatabase database)
    {
        return LightweightSession(SessionOptions.ForDatabase((IMartenDatabase)database));
    }

    IDocumentOperations IEventStore<IDocumentOperations, IQuerySession>.OpenSession(IEventDatabase database,
        string tenantId)
    {
        return LightweightSession(SessionOptions.ForDatabase(tenantId, (IMartenDatabase)database));
    }

    ErrorHandlingOptions IEventStore<IDocumentOperations, IQuerySession>.ErrorHandlingOptions(ShardExecutionMode mode)
    {
        // A copy is built in rebuild mode, but it follows a live projection, and has to skip what that one skips
        if (CopyTables != null) return Options.Projections.Errors.ForCopy();

        return mode == ShardExecutionMode.Rebuild ? Options.Projections.RebuildErrors : Options.Projections.Errors;
    }

    async Task ISubscriptionRunner<ISubscription>.ExecuteAsync(ISubscription subscription, IEventDatabase database, EventRange range, ShardExecutionMode mode,
        CancellationToken token)
    {
        var db = (IMartenDatabase)database;
        await using var parent = (DocumentSessionBase)OpenSession(SessionOptions.ForDatabase(db));

        var batch = new ProjectionUpdateBatch(Options.Projections, parent, mode, token)            {
            ShouldApplyListeners = mode == ShardExecutionMode.Continuous && range.Events.Any()
        };;

        // Mark the progression
        await batch.Queue.PostAsync(range.BuildProgressionOperation(Events)).ConfigureAwait(false);

        await using var session = new ProjectionDocumentSession(this, batch,
            new SessionOptions
            {
                Tracking = DocumentTracking.IdentityOnly,
                Tenant = new Tenant(StorageConstants.DefaultTenantId, db)
            }, mode);


        var listener = await subscription.ProcessEventsAsync(range, range.Agent, session, token)
            .ConfigureAwait(false);

        batch.Listeners.Add(listener);
        await batch.WaitForCompletion().ConfigureAwait(false);

        // Polly is already around the basic retry here, so anything that gets past this
        // probably deserves a full circuit break
        await session.ExecuteBatchAsync(batch, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     JasperFx/wolverine#5002 — just the database half of <c>TryCreateUsage</c>, straight from the tenancy.
    ///     Wolverine asks for it on every leader heartbeat, and the full usage also reads the highest event
    ///     sequence and describes every projection, subscription, event type and tag type.
    /// </summary>
    async Task<DatabaseUsage?> IEventStore.TryDescribeDatabasesAsync(CancellationToken token)
    {
        return await Options.Tenancy.DescribeDatabasesAsync(token).ConfigureAwait(false);
    }

    async Task<EventStoreUsage?> IEventStore.TryCreateUsage(CancellationToken token)
    {
        var usage = new EventStoreUsage(Subject, this)
        {
            Database = await Options.Tenancy.DescribeDatabasesAsync(token).ConfigureAwait(false)
        };

        // MaxEventSequence is a single-valued descriptor; in multi-database setups
        // the per-database max isn't representable here, so leave it null.
        if (Options.Tenancy.Cardinality == DatabaseCardinality.Single)
        {
            try
            {
                var defaultDb = (MartenDatabase)Options.Tenancy.Default.Database;
                usage.MaxEventSequence = await defaultDb.FetchMaxEventSequenceAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Storage may not exist yet (no events table) — leave null.
            }
        }

        Options.Projections.Describe(usage, this);

        // JasperFx/ProductSupport#3 — surface the async-daemon error-handling
        // policy on the wire so monitoring tools (CritterWatch) can render the
        // right "shard halts on error" vs "view related dead letters" affordance.
        // Normal-run + rebuild-mode are mirrored as separate descriptors because
        // they carry independent ErrorHandlingOptions on the store.
        // marten#6003: the descriptors carry the error actions (Pause, Skip or Park) and the parking cap too
        usage.ProjectionErrors = ProjectionErrorHandlingDescriptor.For(Options.Projections.Errors);
        usage.ProjectionRebuildErrors = ProjectionErrorHandlingDescriptor.For(Options.Projections.RebuildErrors);

        // jasperfx#434 / marten#4710: surface the effective rebuild cap so monitoring tools
        // (CritterWatch#309's rebuild dispatcher) can size their orchestration off the wire.
        usage.MaxConcurrentRebuildsPerDatabase = ((IEventStore)this).MaxConcurrentRebuildsPerDatabase;

        foreach (var eventMapping in Options.EventGraph.AllEvents())
        {
            var descriptor =
                new EventDescriptor(eventMapping.EventTypeName, TypeDescriptor.For(eventMapping.DocumentType));

            usage.Events.Add(descriptor);
        }

        // DCB tag-type registrations — flatten ITagTypeRegistration onto the
        // wire-friendly TagTypeDescriptor (configuration shape only, no row counts).
        // jasperfx#1419: the shared factory fills every field, IsStreamIdentity included.
        foreach (var registration in Options.EventGraph.TagTypes)
        {
            usage.TagTypes.Add(TagTypeDescriptor.For(registration));

            // Richer descriptor used by the event store explorer's tag-list view —
            // carries the strong TypeDescriptor and an operator-facing description
            // (currently null until Marten exposes a description on the registration).
            usage.DcbTagTypes.Add(new DcbTagDescriptor(
                registration.TagType.Name,
                registration.SimpleType.FullName ?? registration.SimpleType.Name,
                TypeDescriptor.For(registration.TagType),
                Description: null));
        }

        // Configured event-type registrations — surface every event alias the store
        // knows about so the explorer can render the registered event surface.
        foreach (var eventMapping in Options.EventGraph.AllEvents())
        {
            usage.RegisteredEventTypes.Add(new EventTypeDescriptor(
                TypeDescriptor.For(eventMapping.DocumentType),
                eventMapping.EventTypeName,
                Description: null));
        }

        // Aggregates that live outside the multi-tenant boundary in tenanted
        // setups — flat list of CLR type identities.
        foreach (var aggregateType in Options.EventGraph.GlobalAggregates)
        {
            usage.GlobalAggregates.Add(TypeDescriptor.For(aggregateType));
        }

        // jasperfx#475 — advertise WHICH event/stream metadata this store captures
        // so store-aware consumers (CritterWatch) can gate query facets by what is
        // actually persisted, rather than sniffing Marten's MetadataConfig directly.
        // The event flags are opt-in columns and map straight off MetadataConfig.
        // The stream flags are universal in Marten (mt_streams always exposes the
        // aggregate-type / version / created+updated / tenant / archived columns),
        // so they keep the EventMetadataCapabilities defaults of true.
        var metadata = Options.EventGraph.MetadataConfig;
        usage.EventMetadata = new EventMetadataCapabilities
        {
            StoreType = "Marten",
            CorrelationId = metadata.CorrelationIdEnabled,
            CausationId = metadata.CausationIdEnabled,
            Headers = metadata.HeadersEnabled,
            UserName = metadata.UserNameEnabled
        };

        // #5800 — a console cannot infer this from the tenants or the document mappings: a store
        // with single-tenanted events and conjoined documents looks the same from there. A plain
        // value rather than a first-class property, so that absent still means "this version
        // does not say", and spelled the way Polecat spells it because consumers read it by name.
        usage.AddValue(nameof(Options.Events.TenancyStyle), Options.Events.TenancyStyle);

        return usage;
    }

    /// <summary>
    ///     Identifies this STORE, not the database behind it — see <c>Marten.Internal.StoreSubject</c>.
    /// </summary>
    /// <remarks>
    ///     Set from <c>StoreOptions.StoreName</c> in the constructor (#5409), and overwritten for an
    ///     ancillary store by <c>SecondaryStoreConfig.Build</c>, which resolves the marker type instead.
    ///     The initializer is the fallback for a store built by something that bypasses the constructor.
    /// </remarks>
    public Uri Subject { get; internal set; } = Internal.StoreSubject.For(StoreOptions.DefaultStoreName);

    IReadOnlyEventStore IEventStore.OpenReadOnlyEventStore()
    {
        var session = QuerySession();
        return (IReadOnlyEventStore)session.Events;
    }

    /// <summary>
    ///     jasperfx#885 / marten#5513. Until this overload existed the read-only event store tier could
    ///     only ever be opened on the DEFAULT session, so on a store with
    ///     <c>Advanced.DefaultTenantUsageEnabled = false</c> — the automatic state once database-per-tenant
    ///     tenancy is configured — the whole surface was unreachable: the session is refused before any
    ///     tenant scope is applied, which is why <c>QueryStreamStates(tenantId)</c>'s own parameter could
    ///     not work around it and the stream-compaction policy selector could not select streams at all.
    /// </summary>
    /// <remarks>
    ///     The returned reader is bound to a tenant-scoped session, so its tenant-LESS members
    ///     (<c>FetchStreamAsync</c>, <c>FetchStreamStateAsync</c>) answer within that tenant, which is the
    ///     contract JasperFx states for this overload. Tenant id casing runs through
    ///     <c>TenantIdStyle.MaybeCorrectTenantId</c> exactly as every other <c>QuerySession(tenantId)</c>
    ///     call does. A null tenant keeps today's store-global behavior.
    /// </remarks>
    IReadOnlyEventStore IEventStore.OpenReadOnlyEventStore(string? tenantId)
    {
        // Mirrors the tenant-less overload in holding the session alive behind the returned reader —
        // IReadOnlyEventStore exposes no disposal, so the session's lifetime is the reader's either way.
        var session = tenantId == null ? QuerySession() : QuerySession(tenantId);
        return (IReadOnlyEventStore)session.Events;
    }

    /// <summary>
    ///     jasperfx#1079 (marten#5768): every tenant's streams in one queryable. The tenant-less
    ///     <c>OpenReadOnlyEventStore()</c> opens a DEFAULT-tenant session, which a conjoined store with
    ///     <c>Advanced.DefaultTenantUsageEnabled = false</c> refuses, so until this member there was no
    ///     store-wide stream read on such a store at all.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     The session behind the queryable is an <c>AllowAnyTenant</c> session bound to the one database
    ///     (<see cref="SessionOptions.ForDatabase(IMartenDatabase)" />), so the default-tenant guard never
    ///     applies, and the provider reads <c>mt_streams</c> with no tenant predicate. Each row carries its
    ///     <c>tenant_id</c> as <see cref="JasperFx.Events.StreamState.TenantId" />; a single-tenanted store's
    ///     rows all carry the default tenant id, which is the tenant-less <c>QueryStreamStates()</c> answer.
    ///     </para>
    ///     <para>
    ///     A store spread over several databases is refused rather than answered from one of them, the rule
    ///     <c>allTenantsDatabase</c> applies to <c>DocumentQueryOptions.AllTenants</c>: a union across databases
    ///     would need paging that stays deterministic across N cursors, which is its own piece of work. Open
    ///     <c>OpenReadOnlyEventStore(tenantId)</c> per tenant there.
    ///     </para>
    /// </remarks>
    IQueryable<JasperFx.Events.StreamState> IEventStore.QueryStreamStatesForAllTenants()
    {
        if (Tenancy.Cardinality != DatabaseCardinality.Single)
        {
            throw new NotSupportedException(
                $"QueryStreamStatesForAllTenants cannot answer on this Marten store, whose DatabaseCardinality is {Tenancy.Cardinality}: its tenants' streams live in several databases, and Marten does not fan a stream query out across them. Open OpenReadOnlyEventStore(tenantId) for each tenant instead.");
        }

        var database = Tenancy.Default.Database;
        var session = (QuerySession)QuerySession(SessionOptions.ForDatabase(database));

        // Held for the queryable's lifetime, as OpenReadOnlyEventStore holds its session: IQueryable<T>
        // exposes no disposal.
        return new Marten.Events.Querying.StreamStateQueryProvider(session, this,
            new Tenant(StorageConstants.DefaultTenantId, database),
            tenantIdOverride: null, allTenants: true).CreateRoot();
    }

    // #5153 lifted both CompactStreamAsync<T> overloads off Marten.Events.IEventStoreOperations and
    // onto JasperFx.Events.IEventStoreOperations, which left the reflective lookup here resolving to
    // null on every call. Type.GetMethod does not walk an interface's base interfaces, and its
    // closed-parameter-signature overload cannot match an open generic method definition either, so
    // aiming at the moved interface would still have returned null. Reflecting at a private generic
    // helper instead keeps the resolved signature one Marten owns, and leaves the SaveChangesAsync
    // and the token that the session level overload expects from its caller in compiled code.
    private static readonly Lazy<MethodInfo> _compactByStreamId = new(() =>
        typeof(DocumentStore).RequireMethod(nameof(compactStreamAsync), BindingFlags.NonPublic | BindingFlags.Static));

    private static readonly Lazy<MethodInfo> _compactByStreamKey = new(() =>
        typeof(DocumentStore).RequireMethod(nameof(compactStreamByKeyAsync), BindingFlags.NonPublic | BindingFlags.Static));

    private static async Task compactStreamAsync<T>(IDocumentSession session, Guid streamId, CancellationToken token)
        where T : class
    {
        await session.Events.CompactStreamAsync<T>(streamId, x => x.CancellationToken = token).ConfigureAwait(false);
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    private static async Task compactStreamByKeyAsync<T>(IDocumentSession session, string streamKey,
        CancellationToken token) where T : class
    {
        await session.Events.CompactStreamAsync<T>(streamKey, x => x.CancellationToken = token).ConfigureAwait(false);
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    Task IEventStore.CompactStreamAsync(Guid streamId, CancellationToken token)
        => compactUntypedAsync(streamId, null, token);

    Task IEventStore.CompactStreamAsync(string streamKey, CancellationToken token)
        => compactUntypedAsync(streamKey, null, token);

    /// <summary>
    ///     jasperfx#910 — the untyped compaction run in one tenant's scope: the stream-state read and the
    ///     compaction both run on a session opened for <paramref name="tenantId" />.
    /// </summary>
    /// <remarks>
    ///     The action-side twin of <c>OpenReadOnlyEventStore(tenantId)</c> (marten#5513). A compaction
    ///     policy selects a tenant's streams through that reader; the tenant-less overload then opened the
    ///     DEFAULT session, which a store with <c>DefaultTenantUsageEnabled = false</c> refuses outright,
    ///     and which on any conjoined store reads stream state where that tenant's stream is not. Tenant id
    ///     casing runs through <c>TenantIdStyle</c> exactly as every other <c>LightweightSession(tenantId)</c>
    ///     call does; a null tenant keeps today's store-global behavior.
    /// </remarks>
    Task IEventStore.CompactStreamAsync(Guid streamId, string? tenantId, CancellationToken token)
        => compactUntypedAsync(streamId, tenantId, token);

    /// <inheritdoc cref="IEventStore.CompactStreamAsync(Guid, string?, CancellationToken)" />
    Task IEventStore.CompactStreamAsync(string streamKey, string? tenantId, CancellationToken token)
        => compactUntypedAsync(streamKey, tenantId, token);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    private async Task compactUntypedAsync(Guid streamId, string? tenantId, CancellationToken token)
    {
        await using var session = tenantId == null ? LightweightSession() : LightweightSession(tenantId);

        // Assert the identity BEFORE looking the stream up, because FetchStreamStateAsync does not
        // guard on StreamIdentity itself and neither pre-existing outcome named the actual mistake:
        // the string overload on a Guid store matched nothing and fell into the "stream not found"
        // guard below (a misdiagnosis — the stream is there, just identified the other way), while
        // this Guid overload on a string store reached Npgsql with a null parameter and surfaced
        // "Parameter '' cannot be null, DBNull.Value should be used instead."
        Options.EventGraph.EnsureAsGuidStorage((IMartenSession)session);

        var state = await session.Events.FetchStreamStateAsync(streamId, token).ConfigureAwait(false);
        if (state?.AggregateType == null)
        {
            throw new InvalidOperationException(
                $"Cannot compact stream {streamId}: stream not found or no aggregate type associated.");
        }

        var genericMethod = _compactByStreamId.Value.MakeGenericMethod(state.AggregateType);
        await ((Task)genericMethod.Invoke(null, [session, streamId, token])!).ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    private async Task compactUntypedAsync(string streamKey, string? tenantId, CancellationToken token)
    {
        await using var session = tenantId == null ? LightweightSession() : LightweightSession(tenantId);

        // See the Guid overload above.
        Options.EventGraph.EnsureAsStringStorage((IMartenSession)session);

        var state = await session.Events.FetchStreamStateAsync(streamKey, token).ConfigureAwait(false);
        if (state?.AggregateType == null)
        {
            throw new InvalidOperationException(
                $"Cannot compact stream '{streamKey}': stream not found or no aggregate type associated.");
        }

        var genericMethod = _compactByStreamKey.Value.MakeGenericMethod(state.AggregateType);
        await ((Task)genericMethod.Invoke(null, [session, streamKey, token])!).ConfigureAwait(false);
    }
}
