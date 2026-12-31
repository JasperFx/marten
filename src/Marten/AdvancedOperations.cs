using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Protected;
using JasperFx.MultiTenancy;
using Marten.Events;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Projections;
using Marten.Events.Protected;
using Marten.Events.Rewriting;
using Marten.Events.TestSupport;
using Marten.Internal;
using Marten.Internal.Sessions;
using Marten.Schema;
using Marten.Services;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Weasel.Postgresql.Tables.Partitioning;

namespace Marten;

/// <summary>
///     Access to advanced, rarely used features of IDocumentStore
/// </summary>
public class AdvancedOperations
{
    private readonly DocumentStore _store;

    internal AdvancedOperations(DocumentStore store)
    {
        _store = store;
    }

    /// <summary>
    ///     Used to remove document data and tables from the current Postgresql database
    /// </summary>
    public IDocumentCleaner Clean => _store.Tenancy.Cleaner;

    public ISerializer Serializer => _store.Serializer;

    /// <summary>
    ///     Mostly for testing support. Register a new IInitialData object
    ///     that would be called from ResetAllData() later.
    /// </summary>
    public List<IInitialData> InitialDataCollection => _store.Options.InitialData;

    /// <summary>
    ///     Advance the high water mark to the latest detected sequence. Use with caution!
    ///     This is mostly meant for teams that retrofit asynchronous projections to a
    ///     very large event store that has never before used projections. This will help
    ///     the daemon start and function in its "catch up" mode
    /// </summary>
    public async Task AdvanceHighWaterMarkToLatestAsync(CancellationToken token)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases.OfType<MartenDatabase>())
        {
            await advanceHighWaterMarkAsync(database, null, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Advance the high water mark to the latest detected sequence. Use with caution!
    ///     This is mostly meant for teams that retrofit asynchronous projections to a
    ///     very large event store that has never before used projections. This will help
    ///     the daemon start and function in its "catch up" mode
    /// </summary>
    public async Task AdvanceHighWaterMarkToLatestAsync(string tenantId, CancellationToken token)
    {
        tenantId = _store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        var tenant = await _store.Tenancy.GetTenantAsync(tenantId).ConfigureAwait(false);

        await advanceHighWaterMarkAsync((MartenDatabase)tenant.Database, tenantId, token).ConfigureAwait(false);
    }

    private async Task advanceHighWaterMarkAsync(MartenDatabase database, string? tenantId, CancellationToken token)
    {
        // These overloads are more lenient about the tenant than IEventStore.AdvanceHighWaterMarkToLatestAsync
        // (#5738 / jasperfx#1031): on a store with one mark per database, a named tenant advances its database's
        // mark. Under per-tenant partitioned events the daemon never reads the store-global row, so they advance
        // the tenant's own mark, or every tenant's when none is named.
        IReadOnlyList<string?> marks = !_store.Options.Events.UseTenantPartitionedEvents
            ? [null]
            : tenantId == null
                ? await DocumentStore.managedTenantMarksAsync(database, token).ConfigureAwait(false)
                : [tenantId];

        await _store.AdvanceHighWaterMarksAsync(database, marks, null, token).ConfigureAwait(false);
    }


    /// <summary>
    ///     If the "high water mark" and event progression values somehow advance beyond the highest
    ///     event sequence, this resets the values back to the highest sequential number. This is very unlikely
    ///     to occur *now*, but there was a scenario where a Marten application connected to a PostgreSQL database
    ///     that was being shut down could see inconsistent data from PostgreSQL. We believe this has been addressed
    ///     now in Marten internals, but this method exists "just in case"
    /// </summary>
    /// <param name="cancellationToken"></param>
    public async Task TryCorrectProgressInDatabaseAsync(CancellationToken cancellationToken)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases)
        {
            var detector = new HighWaterDetector((MartenDatabase)database, _store.Events, NullLogger.Instance);
            await detector.TryCorrectProgressInDatabaseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     If the "high water mark" and event progression values somehow advance beyond the highest
    ///     event sequence, this resets the values back to the highest sequential number. This is very unlikely
    ///     to occur *now*, but there was a scenario where a Marten application connected to a PostgreSQL database
    ///     that was being shut down could see inconsistent data from PostgreSQL. We believe this has been addressed
    ///     now in Marten internals, but this method exists "just in case"
    /// </summary>
    /// <param name="cancellationToken"></param>
    public async Task TryCorrectProgressInDatabaseAsync(string tenantId, CancellationToken cancellationToken)
    {
        tenantId = _store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        var tenant = await _store.Tenancy.GetTenantAsync(tenantId).ConfigureAwait(false);
        var detector = new HighWaterDetector((MartenDatabase)tenant.Database, _store.Events, NullLogger.Instance);
        await detector.TryCorrectProgressInDatabaseAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes all current document and event data, then (re)applies the configured
    ///     initial data
    /// </summary>
    public async Task ResetAllData(CancellationToken cancellation = default)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases.OfType<IMartenDatabase>())
        {
            await database.DeleteAllDocumentsAsync(cancellation).ConfigureAwait(false);
            await database.DeleteAllEventDataAsync(cancellation).ConfigureAwait(false);
        }


        foreach (var initialData in _store.Options.InitialData)
            await initialData.Populate(_store, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    ///     Set the minimum sequence number for a Hilo sequence for a specific document type
    ///     to the specified floor. Useful for migrating data between databases
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="floor"></param>
    /// <param name="tenantId">If supplied, this will only apply to the database holding the named tenantId</para>
    public async Task ResetHiloSequenceFloor<T>(long floor)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases.OfType<IMartenDatabase>())
            await database.ResetHiloSequenceFloor<T>(floor).ConfigureAwait(false);
    }

    /// <summary>
    ///     Set the minimum sequence number for a Hilo sequence for a specific document type
    ///     to the specified floor. Useful for migrating data between databases
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="floor"></param>
    public async Task ResetHiloSequenceFloor<T>(string tenantId, long floor)
    {
        tenantId = _store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        var tenant = await _store.Tenancy.GetTenantAsync(tenantId).ConfigureAwait(false);
        await tenant.Database.ResetHiloSequenceFloor<T>(floor).ConfigureAwait(false);
    }

    /// <summary>
    ///     Fetch the current size of the event store tables, including the current value
    ///     of the event sequence number
    /// </summary>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database
    /// </param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<EventStoreStatistics> FetchEventStoreStatistics(string? tenantId = null,
        CancellationToken token = default)
    {
        var database = tenantId == null
            ? _store.Tenancy.Default.Database
            : (await _store.Tenancy.GetTenantAsync(_store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId))
                .ConfigureAwait(false)).Database;

        return await database.FetchEventStoreStatistics(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Check the current progress of all asynchronous projections
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database when the store has a single database, or spans <em>every</em> known database
    ///     under multi-tenancy with multiple databases (including
    ///     <c>MultiTenantedWithShardedDatabases</c>), concatenating each database's progression rows.
    ///     Under <c>Events.UseTenantPartitionedEvents</c> the per-tenant rows carry the tenant id in
    ///     their <c>ShardName.Identity</c> (<c>{Name}:{ShardKey}:{tenantId}</c>), so the aggregated
    ///     result remains attributable per tenant. See
    ///     <a href="https://github.com/JasperFx/marten/issues/4797">#4797</a>.
    /// </param>
    /// <returns></returns>
    public async Task<IReadOnlyList<ShardState>> AllProjectionProgress(string? tenantId = null,
        CancellationToken token = default)
    {
        if (tenantId != null)
        {
            var database =
                (await _store.Tenancy.GetTenantAsync(_store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId))
                    .ConfigureAwait(false)).Database;
            return await database.AllProjectionProgress(token).ConfigureAwait(false);
        }

        // #4797: mirror WaitForNonStaleProjectionDataAsync's sharded-aware shape (#4366).
        // A single-database store keeps today's default-database behavior; any
        // multi-database tenancy (sharded, database per tenant, master-table, ...) has no
        // usable "default" database — ShardedTenancy.Default even throws — so fan out
        // across every database the store knows about and concatenate the results.
        if (_store.Tenancy is DefaultTenancy)
        {
            return await _store.Tenancy.Default.Database.AllProjectionProgress(token).ConfigureAwait(false);
        }

        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        assertHasDatabases(databases);

        var states = new List<ShardState>();
        foreach (var database in databases)
        {
            states.AddRange(await database.AllProjectionProgress(token).ConfigureAwait(false));
        }

        return states;
    }

    /// <summary>
    ///     Check the current progress of a single projection or projection shard
    /// </summary>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database when the store has a single database. Under multi-tenancy with multiple databases
    ///     (including <c>MultiTenantedWithShardedDatabases</c>) an omitted tenant id spans
    ///     <em>every</em> known database and returns the highest progression found for the shard
    ///     name. With <c>Events.UseTenantPartitionedEvents</c>, a tenant-qualified
    ///     <c>ShardName</c> identity (<c>{Name}:{ShardKey}:{tenantId}</c>) only ever exists in the
    ///     single database that owns the tenant, so the result is that tenant's exact progression;
    ///     databases without the row contribute 0. See
    ///     <a href="https://github.com/JasperFx/marten/issues/4797">#4797</a>.
    /// </param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<long> ProjectionProgressFor(ShardName name, string? tenantId = null,
        CancellationToken token = default)
    {
        if (tenantId != null)
        {
            var tenant = await _store.Tenancy
                .GetTenantAsync(_store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId))
                .ConfigureAwait(false);
            return await tenant.Database.ProjectionProgressFor(name, token).ConfigureAwait(false);
        }

        // #4797: same sharded-aware fan-out as AllProjectionProgress above.
        if (_store.Tenancy is DefaultTenancy)
        {
            return await _store.Tenancy.Default.Database.ProjectionProgressFor(name, token).ConfigureAwait(false);
        }

        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        assertHasDatabases(databases);

        var highest = 0L;
        foreach (var database in databases)
        {
            var sequence = await database.ProjectionProgressFor(name, token).ConfigureAwait(false);
            if (sequence > highest)
            {
                highest = sequence;
            }
        }

        return highest;
    }

    /// <summary>
    ///     Run one query against every database the store knows about and flatten the results. Multi-database
    ///     tenancies (sharded, database per tenant, master table) have no session that spans databases, so this
    ///     opens a query session per database with bounded parallelism.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The query reads every tenant. For conjoined (multi-tenanted) documents and events, each session
    ///         reads every tenant's rows in its database wherever an ordinary session would read only its own
    ///         tenant: LINQ queries, compiled queries, <c>LoadAsync()</c> / <c>LoadManyAsync()</c> and
    ///         <c>FetchStreamAsync()</c>. An <c>AnyTenant()</c> or <c>TenantIsOneOf(...)</c> in the query still
    ///         applies as written.
    ///     </para>
    ///     <para>
    ///         Results are grouped per database: each database's items stay together, in the order
    ///         <see cref="IDocumentStore.Storage" /> listed the databases for this call. That order is not
    ///         guaranteed to be the same from one call to the next.
    ///     </para>
    /// </remarks>
    /// <param name="query">The query to run in each database</param>
    /// <param name="maxParallelism">
    ///     How many databases are queried concurrently. Each slot holds one connection to a different database.
    /// </param>
    /// <param name="token"></param>
    public Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<IQuerySession, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism = 8,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return QueryAcrossAllDatabasesAsync<T>((session, _, ct) => query(session, ct), maxParallelism, token);
    }

    /// <summary>
    ///     Like <see cref="QueryAcrossAllDatabasesAsync{T}(Func{IQuerySession,CancellationToken,Task{IReadOnlyList{T}}},int,CancellationToken)" />,
    ///     but also hands the <see cref="IMartenDatabase" /> to the query, for work that lives beside the
    ///     documents rather than in them, such as the async daemon progression. The same remarks about tenants
    ///     and the order of the results apply.
    /// </summary>
    public async Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<IQuerySession, IMartenDatabase, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism = 8,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelism, 1);

        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        assertHasDatabases(databases);

        return await queryDatabasesAsync(databases.Select(x => (x, SessionTenantScope.AllTenants)).ToArray(),
            query, maxParallelism, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Run one query for the given tenants only. Only the databases that hold those tenants are visited, and
    ///     each session reads only those tenants' rows of conjoined documents and events, as if the query said
    ///     <c>TenantIsOneOf(tenantIds)</c>. Otherwise the same as
    ///     <see cref="QueryAcrossAllDatabasesAsync{T}(Func{IQuerySession,CancellationToken,Task{IReadOnlyList{T}}},int,CancellationToken)" />.
    /// </summary>
    /// <param name="query">The query to run in each database</param>
    /// <param name="maxParallelism">
    ///     How many databases are queried concurrently. Each slot holds one connection to a different database.
    /// </param>
    /// <param name="token"></param>
    /// <param name="tenantIds">The tenants to read. No tenant ids is an empty result.</param>
    /// <exception cref="UnknownTenantIdException">A tenant id the store does not know</exception>
    public Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<IQuerySession, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism,
        CancellationToken token,
        params string[] tenantIds)
    {
        ArgumentNullException.ThrowIfNull(query);
        return QueryAcrossAllDatabasesAsync<T>((session, _, ct) => query(session, ct), maxParallelism, token,
            tenantIds);
    }

    /// <summary>
    ///     Like <see cref="QueryAcrossAllDatabasesAsync{T}(Func{IQuerySession,CancellationToken,Task{IReadOnlyList{T}}},int,CancellationToken,string[])" />,
    ///     but also hands the <see cref="IMartenDatabase" /> to the query.
    /// </summary>
    /// <exception cref="UnknownTenantIdException">A tenant id the store does not know</exception>
    public async Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<IQuerySession, IMartenDatabase, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism,
        CancellationToken token,
        params string[] tenantIds)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelism, 1);

        var corrected = tenantIds.Select(x => _store.Options.TenantIdStyle.MaybeCorrectTenantId(x)).Distinct()
            .ToArray();
        if (corrected.Length == 0) return [];

        // Prefer the store's own database objects; a sharded store can hand back a fresh one for a tenant
        var databases = (await _store.Storage.AllDatabases().ConfigureAwait(false))
            .ToDictionary(x => x.Identifier);

        // TryFindDatabase is the read-only lookup: it never assigns or creates a tenant
        var tenantsByDatabase = new Dictionary<string, (IMartenDatabase Database, List<string> TenantIds)>();
        foreach (var tenantId in corrected)
        {
            var found = await _store.Tenancy.TryFindDatabase(tenantId).ConfigureAwait(false)
                        ?? throw new UnknownTenantIdException(tenantId);

            if (!tenantsByDatabase.TryGetValue(found.Identifier, out var group))
            {
                group = (databases.GetValueOrDefault(found.Identifier) ?? found, new List<string>());
                tenantsByDatabase[found.Identifier] = group;
            }

            group.TenantIds.Add(tenantId);
        }

        return await queryDatabasesAsync(
            tenantsByDatabase.Values.Select(x => (x.Database, SessionTenantScope.For(x.TenantIds.ToArray())))
                .ToArray(), query, maxParallelism, token).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<T>> queryDatabasesAsync<T>(
        (IMartenDatabase Database, SessionTenantScope Scope)[] targets,
        Func<IQuerySession, IMartenDatabase, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism,
        CancellationToken token)
    {
        var perDatabase = new IReadOnlyList<T>[targets.Length];
        await Parallel.ForEachAsync(
                Enumerable.Range(0, targets.Length),
                new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = token },
                async (index, ct) =>
                {
                    var (database, scope) = targets[index];
                    var options = SessionOptions.ForDatabase(database);
                    options.TenantScope = scope;

                    await using var session = _store.QuerySession(options);
                    perDatabase[index] = await query(session, database, ct).ConfigureAwait(false);
                })
            .ConfigureAwait(false);

        return perDatabase.SelectMany(x => x).ToList();
    }

    private static void assertHasDatabases(IReadOnlyList<IMartenDatabase> databases)
    {
        if (databases.Count == 0)
        {
            throw new InvalidOperationException(
                "The document store has no databases registered with its tenancy. Either configure a tenancy strategy that exposes databases (e.g. MultiTenantedWithShardedDatabases) or invoke a specific tenant id overload.");
        }
    }

    /// <summary>
    ///     Marten's built in test support for event projections. Only use this in testing as
    ///     it will delete existing event and projected aggregate data by default (opt out
    ///     with ProjectionScenario.DeleteExistingData = false)
    /// </summary>
    /// <param name="configuration"></param>
    /// <returns></returns>
    public Task EventProjectionScenario(Action<ProjectionScenario> configuration, CancellationToken ct = default)
    {
        var scenario = new ProjectionScenario(_store);
        configuration(scenario);

        return scenario.ExecuteAsync(ct);
    }

    /// <summary>
    ///     Convenience method to retrieve all valid "ShardName" identities of asynchronous projections
    /// </summary>
    /// <returns></returns>
    public IReadOnlyList<ShardName> AllAsyncProjectionShardNames()
    {
        return _store
            .Options
            .Projections
            .All
            .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
            .SelectMany(x => x.Shards())
            .Select(x => x.Name)
            .ToList();
    }

    /// <summary>
    ///     Rebuild the projected document of type <typeparamref name="T" /> for the single stream identified by
    ///     <paramref name="id" />, and commit it. The repair for one stream whose read model is wrong, where a full
    ///     <c>RebuildProjectionAsync</c> would replay every stream the projection owns.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Three paths, in this order (marten#6071).</b> When <typeparamref name="T" /> is written by an
    ///         asynchronous single-stream projection:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             A daemon of this store in this process is running the projection's shard: the rebuild goes
    ///             through it (<c>IProjectionDaemon.RebuildIdentityAsync</c>) and is bound to the shard's next
    ///             batch, which re-folds the stream and commits it with the shard's progression, so it cannot race
    ///             the shard. This returns when that batch commits.
    ///         </item>
    ///         <item>
    ///             Otherwise, when the shard's progression row was written within the last 30 seconds by a running
    ///             agent, the rebuild is refused with <see cref="IdentityRebuildRefusedException" />
    ///             (<see cref="IdentityRebuildRefusal.ShardLiveOnAnotherNode" />). Another node is advancing the
    ///             shard; rebuild through the daemon there.
    ///         </item>
    ///         <item>
    ///             Otherwise the stream is live-aggregated and stored here, outside any daemon. <b>That is only safe
    ///             when no daemon is running the projection.</b> Without extended progression tracking an idle shard
    ///             stops rewriting its row, so a daemon on another node that has had nothing to do for 30 seconds
    ///             looks stopped and the write is not refused.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         An inline or live projection, or a type no projection writes, always takes the third path.
    ///     </para>
    ///     <para>
    ///         A stream that folds to nothing deletes the document, which is what a full rebuild leaves for that
    ///         stream. This used to throw from <c>Store(null)</c>.
    ///     </para>
    /// </remarks>
    /// <exception cref="IdentityRebuildRefusedException">
    ///     The projection's shard is running on another node, or the daemon running it here refused (it has never
    ///     committed, or it is being rebuilt).
    /// </exception>
    public Task RebuildSingleStreamAsync<T>(string id, CancellationToken token = default) where T : class
        => rebuildSingleStreamAsync<T>(id, () => _store.LightweightSession(),
            (session, ct) => session.Events.AggregateStreamAsync<T>(id, token: ct), token);

    /// <inheritdoc cref="RebuildSingleStreamAsync{T}(string, CancellationToken)" />
    public Task RebuildSingleStreamAsync<T>(Guid id, CancellationToken token = default) where T : class
        => rebuildSingleStreamAsync<T>(id,
            () => _store.LightweightSession(new SessionOptions { ConcurrencyChecks = ConcurrencyChecks.Disabled }),
            (session, ct) => session.Events.AggregateStreamAsync<T>(id, token: ct), token);

    /// <summary>
    ///     Tenant-scoped overload of <see cref="RebuildSingleStreamAsync{T}(string, CancellationToken)"/>, for the
    ///     stream identified by <paramref name="streamKey"/> under the supplied <paramref name="tenantId"/>.
    ///     Required when <see cref="Marten.Events.IEventStoreOptions.TenancyStyle"/> is
    ///     <see cref="Marten.Storage.TenancyStyle.Conjoined"/> or when running under sharded
    ///     multi-tenancy — the event load and the upsert both have to be scoped to the
    ///     tenant or you get a default-tenant lookup miss / write.
    ///     #4668 — new overload, not a default parameter, so existing call sites bind unchanged.
    /// </summary>
    /// <remarks>See <see cref="RebuildSingleStreamAsync{T}(string, CancellationToken)" /> for the three paths.</remarks>
    /// <param name="streamKey">The string-keyed stream id.</param>
    /// <param name="tenantId">Tenant id to scope the rebuild session and the projected-document upsert to.</param>
    /// <param name="token"></param>
    /// <typeparam name="T"></typeparam>
    public Task RebuildSingleStreamAsync<T>(string streamKey, string tenantId, CancellationToken token = default) where T : class
        => rebuildSingleStreamAsync<T>(streamKey, () => _store.LightweightSession(tenantId),
            (session, ct) => session.Events.AggregateStreamAsync<T>(streamKey, token: ct), token);

    /// <summary>
    ///     Tenant-scoped overload of <see cref="RebuildSingleStreamAsync{T}(Guid, CancellationToken)"/>, for the
    ///     stream identified by <paramref name="streamId"/> under the supplied <paramref name="tenantId"/>.
    ///     Required when <see cref="Marten.Events.IEventStoreOptions.TenancyStyle"/> is
    ///     <see cref="Marten.Storage.TenancyStyle.Conjoined"/> or when running under sharded
    ///     multi-tenancy — the event load and the upsert both have to be scoped to the
    ///     tenant or you get a default-tenant lookup miss / write.
    ///     #4668 — new overload, not a default parameter, so existing call sites bind unchanged.
    /// </summary>
    /// <remarks>See <see cref="RebuildSingleStreamAsync{T}(string, CancellationToken)" /> for the three paths.</remarks>
    /// <param name="streamId">The Guid-keyed stream id.</param>
    /// <param name="tenantId">Tenant id to scope the rebuild session and the projected-document upsert to.</param>
    /// <param name="token"></param>
    /// <typeparam name="T"></typeparam>
    public Task RebuildSingleStreamAsync<T>(Guid streamId, string tenantId, CancellationToken token = default) where T : class
        // Mirror the Guid-overload's ConcurrencyChecks.Disabled posture so behavior matches
        // the existing non-tenanted Guid path beyond the tenant scope.
        => rebuildSingleStreamAsync<T>(streamId,
            () => _store.LightweightSession(new SessionOptions
            {
                ConcurrencyChecks = ConcurrencyChecks.Disabled,
                TenantId = tenantId
            }),
            (session, ct) => session.Events.AggregateStreamAsync<T>(streamId, token: ct), token);

    private async Task rebuildSingleStreamAsync<T>(object streamId, Func<IDocumentSession> openSession,
        Func<IDocumentSession, CancellationToken, Task<T?>> aggregate, CancellationToken token) where T : class
    {
        await using var session = openSession();

        if (_store.AsyncSingleStreamProjectionFor(typeof(T)) is { } projection
            && await _store.TryRebuildIdentityThroughDaemonAsync(projection, session.Database, session.TenantId,
                streamId, token).ConfigureAwait(false))
        {
            return;
        }

        var document = await aggregate(session, token).ConfigureAwait(false);

        if (document is null)
        {
            // Deleted rather than skipped: a full rebuild clears the rows and replays, so a stream that folds to
            // nothing leaves no document. Skipping would keep whatever the earlier, wrong run wrote, which is what
            // this is being called to repair. Deleted by the stream's identity, which is the aggregate's.
            var idType = _store.Options.Storage.FindMapping(typeof(T)).IdType;
            session.Delete<T>(DocumentStore.DocumentIdentityFor(idType, streamId));
        }
        else
        {
            session.Store(document);
        }

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     jasperfx#1420: rebuild the <typeparamref name="T" /> document one DCB tag value keys in a single-tag projection
    ///     (a <see cref="Marten.Events.Projections.SingleTagProjection{TDoc,TTag,TId}" />, or an
    ///     <see cref="JasperFx.Events.Aggregation.AggregateByTagAttribute" /> document registered with
    ///     <c>Snapshot&lt;T&gt;()</c>), folding it from nothing over every event in the tenant that carries the tag value,
    ///     and commit it. The tag-keyed sibling of <see cref="RebuildSingleStreamAsync{T}(Guid, CancellationToken)" />.
    /// </summary>
    /// <param name="tagValue">The tag (<c>new RoomNumber(101)</c>), the simple value it wraps (<c>101</c>), or the document's identity.</param>
    /// <param name="tenantId">The tenant whose document to rebuild. Null means the default tenant.</param>
    /// <param name="token"></param>
    /// <remarks>
    ///     <para>
    ///         The same three paths as <see cref="RebuildSingleStreamAsync{T}(Guid, CancellationToken)" />, for an
    ///         asynchronous projection: through this process's daemon when it runs the projection's shard (the daemon
    ///         reads one tag value's events back from the tag tables), refused with
    ///         <see cref="IdentityRebuildRefusedException" /> when the shard is live on another node, and otherwise folded
    ///         and stored here. Folded here, an asynchronous projection only reads events up to its shard's committed
    ///         position, so the daemon does not apply the later ones a second time when it next runs. An inline
    ///         projection is folded over every committed event.
    ///     </para>
    ///     <para>
    ///         A tag value whose events fold to nothing, or to a delete, leaves no document.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">No single-tag projection produces <typeparamref name="T" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="tagValue" /> is neither the projection's tag, the value it wraps, nor the document's identity.
    /// </exception>
    /// <exception cref="IdentityRebuildRefusedException">The projection's shard is running on another node.</exception>
    public Task RebuildSingleTagAsync<T>(object tagValue, string? tenantId = null, CancellationToken token = default)
        where T : notnull
        => RebuildSingleTagAsync(typeof(T), tagValue, tenantId, token);

    /// <summary>
    ///     jasperfx#1420: <see cref="RebuildSingleTagAsync{T}" /> for a document type known only as a <see cref="Type" />,
    ///     which <c>IEventStore.RebuildSingleTagAsync</c> forwards to.
    /// </summary>
    internal async Task RebuildSingleTagAsync(Type documentType, object tagValue, string? tenantId,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(documentType);
        ArgumentNullException.ThrowIfNull(tagValue);

        var (source, projection) = singleTagProjectionFor(documentType);

        // Refuses a value of the wrong type before anything is read or written
        var identity = projection.ToIdentity(tagValue);

        var options = new SessionOptions { ConcurrencyChecks = ConcurrencyChecks.Disabled };
        if (tenantId != null)
        {
            options.TenantId = tenantId;
        }

        await using var session = (DocumentSessionBase)_store.LightweightSession(options);

        var ceiling = long.MaxValue;
        if (source.Lifecycle == ProjectionLifecycle.Async)
        {
            if (await _store.TryRebuildIdentityThroughDaemonAsync(source, session.Database, session.TenantId,
                    identity, token).ConfigureAwait(false))
            {
                return;
            }

            ceiling = await committedPositionAsync(source, (MartenDatabase)session.Database, session.TenantId, token)
                .ConfigureAwait(false);
        }

        var events = await ((IEventStore<IDocumentOperations, IQuerySession>)_store).LoadEventsForIdentityAsync(
            (MartenDatabase)session.Database,
            new IdentityEventLoadRequest(IdentityEventSource.Tag, session.TenantId, identity, 0, ceiling, int.MaxValue)
            {
                TagType = projection.TagType,
                EventTypes = source is EventFilterable filterable ? filterable.IncludedEventTypes : [],
                IncludeArchivedEvents = source is EventFilterable { IncludeArchivedEvents: true },
                IncludeTags = true
            }, token).ConfigureAwait(false);

        await ((ISingleTagProjection<IDocumentOperations>)projection)
            .RebuildIdentityAsync(session, session.TenantId, tagValue, events, token).ConfigureAwait(false);

        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    private (IProjectionSource<IDocumentOperations, IQuerySession> Source, ISingleTagProjection Projection)
        singleTagProjectionFor(Type documentType)
    {
        var matches = _store.Options.Projections.All
            .Where(x => x is ISingleTagProjection p && p.DocumentType == documentType)
            .ToArray();

        return matches.Length switch
        {
            1 => (matches[0], (ISingleTagProjection)matches[0]),
            0 => throw new ArgumentException(
                $"No single-tag projection of this store produces {documentType.FullNameInCode()}. Register a SingleTagProjection for it, "
                + "or mark it [AggregateByTag] and register it with Snapshot<T>().", nameof(documentType)),
            _ => throw new ArgumentException(
                $"Several single-tag projections produce {documentType.FullNameInCode()} "
                + $"({string.Join(", ", matches.Select(x => x.Name))}), so which one to rebuild is ambiguous.",
                nameof(documentType))
        };
    }

    // The lowest position the projection's shards committed, for this tenant's shard too under per-tenant partitioning.
    // A shard that never committed reads as zero.
    private async Task<long> committedPositionAsync(IProjectionSource<IDocumentOperations, IQuerySession> source,
        MartenDatabase database, string tenantId, CancellationToken token)
    {
        var shards = source.Shards().Select(x => x.Name).ToList();
        if (_store.Options.Events.UseTenantPartitionedEvents)
        {
            shards.AddRange(shards.Select(x => x.ForTenant(tenantId)).ToArray());
        }

        var progression = await database.FetchProjectionProgressFor(shards.ToArray(), token).ConfigureAwait(false);
        return progression.Count == 0 ? 0 : progression.Min(x => x.Sequence);
    }

    /// <summary>
    ///     Roll every document table configured with <c>PartitionOn(x =&gt; x.Timestamp, x =&gt; x.ByRollingRange(...))</c>
    ///     forward to its current window and drop the partitions that have aged past the policy's retention
    ///     floor. Idempotent and safe to run concurrently from several nodes.
    ///     <para>
    ///         Marten already runs this at startup when the host applies database changes on startup. Call it
    ///         yourself on whatever cadence the period size demands (an hourly window needs a much tighter
    ///         cadence than a monthly one) if the process is long-lived enough to outrun the number of periods
    ///         provisioned ahead. Rows outside the provisioned window are never rejected in the meantime —
    ///         a managed rolling range always carries a DEFAULT overflow partition.
    ///     </para>
    ///     <para>
    ///         Dropping an aged partition destroys the rows in it. That is the point: it is what makes
    ///         time-based retention an O(1) <c>DROP TABLE</c> instead of a mass <c>DELETE</c>. Use
    ///         <see cref="RollPartitionsForwardAsync" /> for the purely additive half.
    ///     </para>
    /// </summary>
    /// <seealso href="https://github.com/JasperFx/marten/issues/5093" />
    public async Task<TablePartitionStatus[]> ApplyRollingPartitionsAsync(CancellationToken token)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        return await RollingPartitions
            .ApplyAsync(databases.OfType<PostgresqlDatabase>(), rollingPartitionLogger(), rollForward: true,
                dropAged: true, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The purely additive half of <see cref="ApplyRollingPartitionsAsync" />: create the partitions of the
    ///     current rolling window that do not exist yet, plus the DEFAULT overflow partition. Nothing is ever
    ///     dropped, so this is safe to run without making a retention decision.
    /// </summary>
    public async Task<TablePartitionStatus[]> RollPartitionsForwardAsync(CancellationToken token)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        return await RollingPartitions
            .ApplyAsync(databases.OfType<PostgresqlDatabase>(), rollingPartitionLogger(), rollForward: true,
                dropAged: false, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     The retention half of <see cref="ApplyRollingPartitionsAsync" />: drop every rolling-range partition
    ///     older than its policy's retention floor. Only partitions the policy itself named are considered, so
    ///     a hand-created partition, or one left over from a different period size, is left strictly alone.
    /// </summary>
    public async Task<TablePartitionStatus[]> DropAgedRollingPartitionsAsync(CancellationToken token)
    {
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        return await RollingPartitions
            .ApplyAsync(databases.OfType<PostgresqlDatabase>(), rollingPartitionLogger(), rollForward: false,
                dropAged: true, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Drop the <c>mt_upsert_{table}_{event type}</c> functions that flat table projections were written through
    ///     before Marten 10.8. Nothing calls them any more, and Marten never drops them by itself: not at startup,
    ///     and not in a migration.
    ///     <para>
    ///         Call this once every node that writes to the database runs Marten 10.8 or later. An older node
    ///         still calls the functions.
    ///     </para>
    ///     <para>
    ///         Only the functions of the event types and tables that the registered flat table projections map
    ///         now are found, by their exact names, in every database of the store. A function is dropped only when
    ///         it is one that wrote to that flat table. The upsert functions of documents are never touched. It is
    ///         safe to call this again: what is gone already is skipped.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     The functions that were dropped, with their arguments. A function that was in several databases is listed
    ///     once for each.
    /// </returns>
    public async Task<IReadOnlyList<string>> DropUnusedFlatTableFunctionsAsync(CancellationToken token)
    {
        var candidates = _store.UnusedFlatTableFunctions();
        if (candidates.Count == 0) return [];

        var dropped = new List<string>();
        var databases = await _store.Tenancy.BuildDatabases().ConfigureAwait(false);
        foreach (var database in databases.OfType<MartenDatabase>())
        {
            dropped.AddRange(await database.DropFlatTableFunctionsAsync(candidates, token).ConfigureAwait(false));
        }

        return dropped;
    }

    private ILogger rollingPartitionLogger() =>
        _store.Options.LogFactory?.CreateLogger<DocumentStore>() ?? NullLogger<DocumentStore>.Instance;

    /// <summary>
    ///     "Upsert" tenant ids and matching partition suffixes to all conjoined, multi-tenanted
    ///     tables *if* Marten-managed partitioning is applied to this store. This assumes a 1-1
    ///     relationship between tenant ids and table partitions
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantIds"></param>
    public Task<TablePartitionStatus[]> AddMartenManagedTenantsAsync(CancellationToken token, params string[] tenantIds)
    {
        var dict = new Dictionary<string, string>();
        foreach (var tenantId in tenantIds) dict[tenantId] = tenantId;

        return AddMartenManagedTenantsAsync(token, dict);
    }

    /// <summary>
    ///     "Upsert" tenant ids and matching partition suffixes to all conjoined, multi-tenanted
    ///     tables *if* Marten-managed partitioning is applied to this store. The Guid tenant ids
    ///     are converted to strings via ToString() and used as both tenant id and partition suffix
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantIds"></param>
    public Task<TablePartitionStatus[]> AddMartenManagedTenantsAsync(CancellationToken token, params Guid[] tenantIds)
    {
        // The tenant id stays the canonical Guid string, but the partition *suffix* uses the
        // hyphen-free "N" format (e.g. "538f87e5...") so it is a legal PostgreSQL identifier
        // fragment. Previously this delegated to id.ToString() (with hyphens), which always
        // failed suffix validation. See https://github.com/JasperFx/marten/issues/4567.
        return AddMartenManagedTenantsAsync(token,
            tenantIds.ToDictionary(id => id.ToString(), id => id.ToString("N")));
    }

    /// <summary>
    ///     "Upsert" tenant ids and matching partition suffixes to all conjoined, multi-tenanted
    ///     tables *if* Marten-managed partitioning is applied to this store. The Guid tenant ids
    ///     are converted to strings via ToString() as tenant ids, and the supplied function is used
    ///     to determine the partition suffix for each tenant
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantIds"></param>
    /// <param name="partitionSuffixFromTenantId">Function to derive the partition suffix from a Guid tenant id</param>
    public Task<TablePartitionStatus[]> AddMartenManagedTenantsAsync(CancellationToken token, Guid[] tenantIds,
        Func<Guid, string> partitionSuffixFromTenantId)
    {
        var dict = new Dictionary<string, string>();
        foreach (var tenantId in tenantIds) dict[tenantId.ToString()] = partitionSuffixFromTenantId(tenantId);

        return AddMartenManagedTenantsAsync(token, dict);
    }

    /// <summary>
    ///     "Upsert" tenant ids and matching partition suffixes to all conjoined, multi-tenanted
    ///     tables *if* Marten-managed partitioning is applied to this store. This assumes a 1-1
    ///     relationship between tenant ids and table partitions
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantIdToPartitionMapping">Dictionary of tenant id to partition names</param>
    public async Task<TablePartitionStatus[]> AddMartenManagedTenantsAsync(CancellationToken token,
        Dictionary<string, string> tenantIdToPartitionMapping)
    {
        if (_store.Options.TenantPartitions == null)
        {
            throw new InvalidOperationException(
                $"Marten-managed per-tenant partitioning is not active in this store. Did you miss a call to {nameof(StoreOptions)}.{nameof(StoreOptions.Policies)}.{nameof(StoreOptions.PoliciesExpression.PartitionMultiTenantedDocumentsUsingMartenManagement)}()?");
        }

        if (_store.Tenancy is not DefaultTenancy)
        {
            // #4598: route the sharded case to the dynamic-tenant provisioning path
            // (which covers both the document LIST partitions AND the per-tenant event
            // sequence under UseTenantPartitionedEvents). The Marten-managed partition
            // model assumes one DocumentStore-wide partition registry — under sharded
            // tenancy that registry lives per shard, so we delegate per tenant rather
            // than building a registry-wide dictionary across all shards.
            if (_store.Tenancy is ShardedTenancy sharded)
            {
                foreach (var pair in tenantIdToPartitionMapping)
                {
                    // Sharded provisioning has a 1:1 tenant↔partition-suffix shape
                    // (see ShardedTenancy.createPartitionsForTenant), so we reject any
                    // override where the caller wants a partition suffix that differs
                    // from the tenant id rather than silently dropping it.
                    if (!string.Equals(pair.Key, pair.Value, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Under sharded multi-tenancy, tenant id and partition suffix must match. " +
                            $"Got tenantId='{pair.Key}' suffix='{pair.Value}'. " +
                            $"Use AddTenantToShardAsync(tenantId) (auto-assign) or AddTenantToShardAsync(tenantId, databaseId) instead.");
                    }

                    await sharded.AddTenantAsync(pair.Key, token).ConfigureAwait(false);
                }

                // Sharded provisioning's per-shard table statuses come from each
                // shard's own AddPartitionToAllTables call (richer shape than the
                // single-DB TablePartitionStatus[] this method returns). Return empty
                // — callers wanting per-shard status should use the per-shard admin path.
                return Array.Empty<TablePartitionStatus>();
            }

            throw new InvalidOperationException(
                "AddMartenManagedTenantsAsync supports DefaultTenancy and ShardedTenancy. " +
                "MasterTableTenancy uses caller-supplied connection strings — call " +
                "IServiceProvider.AddTenantAsync(tenantId, connectionValue) instead.");
        }

        // #4648: AddGlobalProjection routes its aggregate's events to the *DEFAULT* tenant
        // slot (GlobalEventAppenderDecorator), and under UseTenantPartitionedEvents every
        // tenant id that receives events must have a registered partition — otherwise the
        // append raises MT002. The sentinel '*DEFAULT*' can never be its own partition
        // SUFFIX (it contains characters that are illegal in PG identifiers), but a LIST
        // partition VALUE can be any string — only the child table's NAME is
        // identifier-constrained. So whenever this store has global aggregates registered,
        // auto-provision the reserved '__default__' suffix for the '*DEFAULT*' partition
        // value alongside whatever tenants the caller is registering. Idempotent: the
        // partition upsert and CREATE SEQUENCE IF NOT EXISTS both tolerate re-registration.
        if (_store.Options.Events.UseTenantPartitionedEvents
            && _store.Options.EventGraph.GlobalAggregates.Any()
            && !tenantIdToPartitionMapping.ContainsKey(StorageConstants.DefaultTenantId))
        {
            var conflict = tenantIdToPartitionMapping.FirstOrDefault(pair =>
                pair.Value == MartenManagedTenantListPartitions.DefaultTenantSuffix);
            if (conflict.Key != null)
            {
                throw new ArgumentException(
                    $"The partition suffix '{MartenManagedTenantListPartitions.DefaultTenantSuffix}' is reserved " +
                    $"for the default tenant partition backing global projections (AddGlobalProjection) and cannot " +
                    $"be used for tenant '{conflict.Key}'.",
                    nameof(tenantIdToPartitionMapping));
            }

            // Copy rather than mutating the caller's dictionary
            tenantIdToPartitionMapping = new Dictionary<string, string>(tenantIdToPartitionMapping)
            {
                [StorageConstants.DefaultTenantId] = MartenManagedTenantListPartitions.DefaultTenantSuffix
            };
        }

        AssertValidPostgresqlIdentifiers(tenantIdToPartitionMapping.Values);

        var database = (PostgresqlDatabase)_store.Tenancy.Default.Database;

        AssertSuffixesWithinIdentifierLimit(tenantIdToPartitionMapping.Values, LongestPartitionedTableNameLength(database));

        var logger = _store.Options.LogFactory?.CreateLogger<DocumentStore>() ?? NullLogger<DocumentStore>.Instance;

        // #4641: under AutoCreate.None the admin call previously half-installed
        // — partition registry rows got written but mt_events / mt_streams
        // parent tables and mt_quick_append_events function were missing,
        // because the regular ensureStorageExistsAsync path is gated off under
        // None. The next append then failed with 42P01 / 42883.
        //
        // Permissive AutoCreate values (All / CreateOrUpdate / CreateOnly)
        // already lazy-install the events feature on the first session's
        // SaveChangesAsync, so this bypass only needs to fire for None. Apply
        // the events feature once here with a scoped CreateOrUpdate override
        // to respect the user's explicit "yes, mutate schema" intent of the
        // admin call (already exempt for partition-table + per-tenant-sequence
        // DDL — extend the same exemption to the surrounding events feature).
        //
        // CreateOnly intentionally NOT bypassed: doing so trips Weasel's
        // Function body-diff on a subsequent ensureStorageExistsAsync (which
        // CreateOnly forbids — only Create deltas are allowed). CreateOnly
        // already worked via the lazy path before the fix, so the scoped
        // override is sufficient for the only mode that was broken.
        if (_store.Options.Events.UseTenantPartitionedEvents
            && _store.Options.AutoCreateSchemaObjects == JasperFx.AutoCreate.None)
        {
            var migration = await database.CreateMigrationAsync(typeof(IEvent), token).ConfigureAwait(false);
            if (migration.Difference != Weasel.Core.SchemaPatchDifference.None)
            {
                await using var ddlConn = database.CreateConnection();
                await ddlConn.OpenAsync(token).ConfigureAwait(false);
                try
                {
                    // #6287: the database's MigrationLogger, as the other paths that apply DDL use, rather than
                    // Weasel's default, which writes to the console whatever the application has configured
                    await _store.Options.Advanced.Migrator
                        .ApplyAllAsync(ddlConn, migration, JasperFx.AutoCreate.CreateOrUpdate,
                            database.MigrationLogger, token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await ddlConn.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        // Concurrent onboarding of the same tenant waits here for the first caller rather than racing its
        // CREATE ... IF NOT EXISTS into a 23505 (#4596). Held across the partitions and the sequences below.
        await using var provisioning = await TenantProvisioningLock
            .AcquireAsync(database, _store.Options.DatabaseSchemaName, token).ConfigureAwait(false);

        var statuses = await _store.Options.TenantPartitions.Partitions.AddPartitionToAllTables(
            logger,
            database,
            tenantIdToPartitionMapping,
            token).ConfigureAwait(false);

        // #4596 Phase 1 Session 2: when UseTenantPartitionedEvents is on, also
        // create the per-tenant event sequence `mt_events_sequence_{suffix}` for
        // every freshly-registered partition. Without this, the
        // QuickAppendEventFunction's `nextval(mt_events_sequence_<suffix>)` would
        // fail for tenants that joined post-schema-apply.
        // #4598: extracted into PerTenantEventSequences.EnsureSequencesAsync so the
        // sharded runtime-assignment path (ShardedTenancy.createPartitionsForTenant)
        // can call the same implementation against the assigned shard database.
        if (_store.Options.Events.UseTenantPartitionedEvents)
        {
            await Events.Schema.PerTenantEventSequences.EnsureSequencesAsync(
                database,
                _store.Options.Events.DatabaseSchemaName,
                tenantIdToPartitionMapping.Values,
                token).ConfigureAwait(false);
        }

        return statuses;
    }

    // Partition suffixes are always concatenated onto an already-valid table name prefix
    // (e.g. "mt_doc_mymessage_"), so the suffix itself does NOT need to satisfy the
    // "identifiers start with a letter or underscore" rule — a digit-leading suffix such as
    // a sanitized Guid ("538f87e5_...") produces a perfectly valid full identifier. We only
    // reject characters that are illegal inside an unquoted identifier (anything other than
    // letters, digits, and underscores). See https://github.com/JasperFx/marten/issues/4567.
    internal static readonly Regex ValidPostgresqlIdentifierRegex = new(@"^[A-Za-z0-9_]+$", RegexOptions.Compiled);

    internal static void AssertValidPostgresqlIdentifiers(IEnumerable<string> suffixes)
    {
        var invalidSuffixes = suffixes.Where(s => !ValidPostgresqlIdentifierRegex.IsMatch(s)).ToArray();
        if (invalidSuffixes.Length > 0)
        {
            throw new ArgumentException(
                $"The following partition suffix values contain illegal characters for PostgreSQL object identifiers: {string.Join(", ", invalidSuffixes.Select(s => $"'{s}'"))}. Suffixes may contain only letters, digits, and underscores.");
        }
    }

    /// <summary>
    /// Characters that can break a tenant id out of the SQL context it is written into when that tenant
    /// id is used as a partition suffix or partition bound value. A double quote terminates a quoted
    /// identifier, a single quote terminates a string literal, a backslash is an escape introducer in
    /// <c>E''</c> strings, and control characters (notably NUL and newline) let a trailing <c>--</c>
    /// comment be closed. Hyphens, dots and the rest of a GUID are deliberately NOT rejected.
    /// </summary>
    private static bool IsUnsafeForDdl(char c) => c is '"' or '\'' or '\\' || char.IsControl(c);

    /// <summary>
    /// Guard a tenant id that is about to be used to build DDL — as a LIST partition suffix, a partition
    /// bound literal, or a per-tenant sequence name.
    ///
    /// <para>
    /// The <c>DefaultTenancy</c> provisioning path has always run every partition suffix through
    /// <see cref="AssertValidPostgresqlIdentifiers"/>, but the sharded path (<c>ShardedTenancy</c>) derives
    /// the suffix from the tenant id verbatim and validated nothing. That asymmetry was a SQL injection:
    /// a tenant id containing a double quote closed the per-tenant sequence identifier and the remainder
    /// executed as additional statements. <see cref="AssertValidPostgresqlIdentifiers"/> cannot simply be
    /// reused there, because its <c>^[A-Za-z0-9_]+$</c> rule rejects a plain GUID — sharded tenancy has
    /// always accepted hyphenated tenant ids and the <c>QuickAppendEventFunction</c> resolves the sequence
    /// from the raw stored suffix, so normalizing is not an option either (see
    /// <see cref="Events.Schema.PerTenantEventSequences.QuotedSequenceName"/>).
    /// </para>
    ///
    /// <para>
    /// So this is a narrow denylist rather than an allowlist: it rejects only the characters that can
    /// escape a quoted identifier or a string literal, and leaves every character a realistic tenant id
    /// actually uses. Escaping at the sink is the primary fix; this is the defence in depth that also
    /// keeps a hostile value out of the partition-bound DDL that Weasel builds.
    /// </para>
    /// </summary>
    internal static void AssertTenantIdSafeForDdl(string tenantId)
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));

        if (!tenantId.Any(IsUnsafeForDdl)) return;

        throw new ArgumentException(
            $"Tenant id '{tenantId}' contains characters that are not allowed in a tenant id used to build "
            + "PostgreSQL DDL (double quote, single quote, backslash, or a control character). This tenant "
            + "id would be written into partition and sequence names for this tenant.",
            nameof(tenantId));
    }

    /// <summary>
    /// The maximum length of a PostgreSQL object identifier in bytes (NAMEDATALEN - 1). Identifiers
    /// longer than this are silently truncated by Postgres, which can collide partition tables.
    /// </summary>
    internal const int PostgresqlIdentifierMaxLength = 63;

    /// <summary>
    /// The real hazard for partition suffixes is not the leading character but the 63-byte identifier
    /// limit: the full partition table name is "{baseTable}_{suffix}", and Postgres silently truncates
    /// anything longer. Guard the full name against the longest partitioned table. See #4567.
    /// </summary>
    internal static void AssertSuffixesWithinIdentifierLimit(IEnumerable<string> suffixes, int longestTableNameLength)
    {
        if (longestTableNameLength <= 0)
        {
            return;
        }

        // -1 for the '_' separator between the table name and the suffix
        var maxSuffixLength = PostgresqlIdentifierMaxLength - longestTableNameLength - 1;
        var tooLong = suffixes.Where(s => s.Length > maxSuffixLength).Distinct().ToArray();
        if (tooLong.Length > 0)
        {
            throw new ArgumentException(
                $"The following partition suffix values would produce PostgreSQL table identifiers longer than the {PostgresqlIdentifierMaxLength}-byte limit (causing silent truncation and potential partition collisions): {string.Join(", ", tooLong.Select(s => $"'{s}'"))}. The longest partitioned table name is {longestTableNameLength} characters, so suffixes must be at most {maxSuffixLength} characters.");
        }
    }

    private int LongestPartitionedTableNameLength(PostgresqlDatabase database)
    {
        var manager = _store.Options.TenantPartitions?.Partitions;
        if (manager == null)
        {
            return 0;
        }

        return database.AllObjects().OfType<Table>()
            .Where(x => x.Partitioning is ListPartitioning lp && ReferenceEquals(lp.PartitionManager, manager))
            .Select(x => x.Identifier.Name.Length)
            .DefaultIfEmpty(0)
            .Max();
    }

    /// <summary>
    ///     Drop a tenant partition from all tables that use the Marten managed tenant partitioning. NOTE: you have to supply
    ///     the partition suffix for the tenant, not necessarily the tenant id. In most cases we think this will probably
    ///     be the same value, but you may have to "sanitize" the suffix name
    /// </summary>
    /// <param name="suffixes"></param>
    /// <param name="token"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public async Task RemoveMartenManagedTenantsAsync(string[] suffixes, CancellationToken token)
    {
        if (_store.Options.TenantPartitions == null)
        {
            throw new InvalidOperationException(
                $"Marten-managed per-tenant partitioning is not active in this store. Did you miss a call to {nameof(StoreOptions)}.{nameof(StoreOptions.Policies)}.{nameof(StoreOptions.PoliciesExpression.PartitionMultiTenantedDocumentsUsingMartenManagement)}()?");
        }

        if (_store.Tenancy is not DefaultTenancy)
        {
            // #4880: route the sharded case to the full per-tenant removal path — the
            // symmetric inverse of AddMartenManagedTenantsAsync's sharded routing. Under the
            // sharded 1:1 tenant↔suffix shape, ShardedTenancy.RemoveTenantAsync drops the
            // tenant's partitions + per-tenant event sequence + progression rows on its shard
            // AND deletes the master-registry assignment row (see #4868 for the descriptor
            // shrink that lets running hosts retire the tenant's daemon agents).
            if (_store.Tenancy is ShardedTenancy shardedTenancy)
            {
                foreach (var suffix in suffixes)
                {
                    await shardedTenancy.RemoveTenantAsync(suffix, token).ConfigureAwait(false);
                }

                return;
            }

            throw new InvalidOperationException(
                "RemoveMartenManagedTenantsAsync supports DefaultTenancy and ShardedTenancy. " +
                "MasterTableTenancy tenants own their whole database — call " +
                "IServiceProvider.RemoveTenantAsync(tenantId) instead.");
        }

        var database = (PostgresqlDatabase)_store.Tenancy.Default.Database;


        var logger = _store.Options.LogFactory?.CreateLogger<DocumentStore>() ?? NullLogger<DocumentStore>.Instance;

        // These are partition suffixes, and a suffix is not always a tenant id: a Guid tenant's is its
        // hyphen-free "N" form (#4567), and the dictionary and Func overloads of AddMartenManagedTenantsAsync
        // take any suffix. The tenant's registry entry, tag rows and progression rows carry its id, so map
        // the suffixes while the registry rows still exist. The drop deletes them.
        var tenantIds = _store.Options.Events.UseTenantPartitionedEvents
            ? await Marten.Internal.PerTenantPartitionedCleanup.FindTenantIdsForSuffixesAsync(
                _store.Options, _store.Tenancy.Default.Database, suffixes, token).ConfigureAwait(false)
            : [];

        // #4683: capture sequence-suffix mapping BEFORE the partition drop. Weasel's drop may
        // clear the tenant from the partition registry, and we still need the suffix to drop
        // the freestanding mt_events_sequence_{suffix} afterwards.
        var capturedSuffixes = Marten.Internal.PerTenantPartitionedCleanup.CaptureSequenceSuffixes(
            _store.Options, database, tenantIds);

        if (_store.Options.Events.UseTenantPartitionedEvents)
        {
            // The drop takes the tenants' mt_events partitions, which their DCB tag rows still reference
            // (#5694)
            await Marten.Internal.PerTenantPartitionedCleanup.DeleteSideTableRowsAsync(
                _store.Options, _store.Tenancy.Default.Database, tenantIds, logger, token).ConfigureAwait(false);
        }

        await _store.Options.TenantPartitions.Partitions.DropPartitionFromAllTables(database, logger, suffixes,
            token).ConfigureAwait(false);

        // #4683: drop the per-tenant sequence and per-tenant mt_event_progression rows for the
        // removed tenants. The partition drop above leaves the freestanding sequence orphaned
        // and the progression rows untouched; both leak across drop-tenant cycles otherwise.
        await Marten.Internal.PerTenantPartitionedCleanup.RunAsync(
            _store.Options, _store.Tenancy.Default.Database, tenantIds, capturedSuffixes, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Delete all data for a given tenant id and drop any partitions for that tenant id if
    ///     using by tenant partitioning managed by Marten
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    public Task DeleteAllTenantDataAsync(string tenantId, CancellationToken token)
    {
        // #5516: the cleaner uses this id as a DELETE ... WHERE tenant_id = :p parameter, not just to
        // resolve a database, so a raw id deletes NOTHING and still reports success. That is the worst
        // shape this bug class takes -- the caller is usually honouring an erasure request. Every other
        // tenant-id entry point on this class already corrects the id first.
        tenantId = _store.Options.TenantIdStyle.MaybeCorrectTenantId(tenantId);

        var cleaner = new TenantDataCleaner(tenantId, _store);
        return cleaner.ExecuteAsync(token);
    }

    /// <summary>
    ///     Auto-assign a tenant to a database using the configured assignment strategy,
    ///     then create list partitions (and, under <c>UseTenantPartitionedEvents</c>, the
    ///     per-tenant event sequence) in the target database. Only available with sharded
    ///     tenancy.
    /// </summary>
    /// <returns>The database_id the tenant was assigned to</returns>
    public Task<string> AddTenantToShardAsync(string tenantId, CancellationToken ct)
    {
        var sharded = _store.Options.Tenancy as ShardedTenancy
            ?? throw new InvalidOperationException(
                "AddTenantToShardAsync is only available when using MultiTenantedWithShardedDatabases()");

        // #4598: delegate to ShardedTenancy.AddTenantAsync — the jasperfx#413
        // IDynamicTenantSource<string> auto-assign override — so the documented Advanced
        // entry point and the store-agnostic JasperFx admin extension drive ONE code path
        // (auto-assign → createPartitionsForTenant → per-tenant event sequence).
        return sharded.AddTenantAsync(tenantId, ct);
    }

    /// <summary>
    ///     Fully remove a tenant from the sharded pool — the symmetric inverse of
    ///     <see cref="AddTenantToShardAsync(string, CancellationToken)"/>. Drops the tenant's list
    ///     partitions (and, under <c>UseTenantPartitionedEvents</c>, its per-tenant event sequence
    ///     and event-progression rows) from its shard database, deletes the master-registry
    ///     assignment, and shrinks the store's usage descriptor so running hosts can retire the
    ///     tenant's daemon agents without a restart (#4868/#4880). DESTRUCTIVE on the shard —
    ///     use the <c>IDynamicTenantSource</c> disable lifecycle for a non-destructive soft-delete.
    ///     Only available with sharded tenancy.
    /// </summary>
    public async Task RemoveTenantFromShardAsync(string tenantId, CancellationToken ct)
    {
        var sharded = _store.Options.Tenancy as ShardedTenancy
            ?? throw new InvalidOperationException(
                "RemoveTenantFromShardAsync is only available when using MultiTenantedWithShardedDatabases()");

        await sharded.RemoveTenantAsync(tenantId, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Explicitly assign a tenant to a specific database in the pool,
    ///     then create list partitions in the target database. Only available with sharded tenancy.
    /// </summary>
    public async Task AddTenantToShardAsync(string tenantId, string databaseId, CancellationToken ct)
    {
        var sharded = _store.Options.Tenancy as ShardedTenancy
            ?? throw new InvalidOperationException(
                "AddTenantToShardAsync is only available when using MultiTenantedWithShardedDatabases()");

        await sharded.AssignTenantAsync(tenantId, databaseId, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Add a new database to the sharded tenancy pool at runtime.
    ///     Only available with sharded tenancy.
    /// </summary>
    public async Task AddDatabaseToPoolAsync(string databaseId, string connectionString, CancellationToken ct)
    {
        var sharded = _store.Options.Tenancy as ShardedTenancy
            ?? throw new InvalidOperationException(
                "AddDatabaseToPoolAsync is only available when using MultiTenantedWithShardedDatabases()");

        await sharded.AddDatabaseAsync(databaseId, connectionString, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Mark a database as full so no new tenants will be assigned to it.
    ///     Only available with sharded tenancy.
    /// </summary>
    public async Task MarkDatabaseFullAsync(string databaseId, CancellationToken ct)
    {
        var sharded = _store.Options.Tenancy as ShardedTenancy
            ?? throw new InvalidOperationException(
                "MarkDatabaseFullAsync is only available when using MultiTenantedWithShardedDatabases()");

        await sharded.MarkDatabaseFullAsync(databaseId, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Configure and execute a batch masking of protected data for a subset of the events
    ///     in the event store
    /// </summary>
    /// <returns></returns>
    public Task ApplyEventDataMasking(Action<IEventDataMasking> configure, CancellationToken token = default)
    {
        var masking = new EventDataMasking(_store);
        configure(masking);
        return masking.ApplyAsync(token);
    }

    /// <summary>
    ///     Rewrite stored events the way an append would store them today: under their current type name,
    ///     binary or JSON as now configured, through the configured serializer, and optionally transformed.
    ///     Runs page by page in short statements, skips rows that would not change, and can be resumed.
    /// </summary>
    public Task<StoredEventRewriteResult> RewriteStoredEventsAsync(Action<StoredEventRewrite> configure,
        CancellationToken token = default)
    {
        var rewrite = new StoredEventRewrite();
        configure(rewrite);
        return new StoredEventRewriter(_store, rewrite).ExecuteAsync(token);
    }

    /// <summary>
    ///     marten#6006: what every database of this store has stored for each projection name and version, and
    ///     whether the documents of each are a mix of two definitions
    ///     (<see cref="ProjectionDefinitionState.IsMixed" />). Empty when the store does not track definitions
    ///     (<c>opts.Projections.TrackDefinitions()</c>).
    /// </summary>
    public Task<IReadOnlyList<ProjectionDefinitionState>> FetchProjectionDefinitionsAsync(CancellationToken token)
        => _store.FetchProjectionDefinitionsAsync(null, token);

    /// <summary>
    ///     marten#6006: what one database has stored for each projection name and version.
    /// </summary>
    /// <param name="tenantIdOrDatabaseIdentifier">A tenant id, or the identifier of a database</param>
    /// <param name="token"></param>
    public Task<IReadOnlyList<ProjectionDefinitionState>> FetchProjectionDefinitionsAsync(
        string tenantIdOrDatabaseIdentifier, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantIdOrDatabaseIdentifier);
        return _store.FetchProjectionDefinitionsAsync(tenantIdOrDatabaseIdentifier, token);
    }

    /// <summary>
    ///     marten#6006: accept a projection's changed definition as it is, in every database of this store. The
    ///     definition the projection runs under in this build becomes the one the stored documents count as built
    ///     under, so the change is no longer reported and no longer refused. Nothing is rebuilt: use it when the
    ///     change did not alter what the projection writes, such as a refactoring. Returns how many stored
    ///     definitions that changed, which is 0 when nothing was mixed.
    /// </summary>
    /// <remarks>
    ///     It can run before any node has started the new build, as a step of a deployment.
    ///     <c>projections definitions --accept</c> does the same from the command line.
    /// </remarks>
    /// <exception cref="NotSupportedException">The store does not track projection definitions</exception>
    public Task<int> AcceptProjectionDefinitionAsync(string projectionName, CancellationToken token)
        => _store.AcceptProjectionDefinitionAsync(projectionName, null, token);

    /// <summary>
    ///     marten#6006: accept a projection's changed definition as it is, in one database.
    /// </summary>
    /// <param name="projectionName">The projection's name</param>
    /// <param name="tenantIdOrDatabaseIdentifier">A tenant id, or the identifier of a database</param>
    /// <param name="token"></param>
    /// <exception cref="NotSupportedException">The store does not track projection definitions</exception>
    public Task<int> AcceptProjectionDefinitionAsync(string projectionName, string tenantIdOrDatabaseIdentifier,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantIdOrDatabaseIdentifier);
        return _store.AcceptProjectionDefinitionAsync(projectionName, tenantIdOrDatabaseIdentifier, token);
    }

    /// <summary>
    ///     marten#5247: for every composite projection, which of its members could keep their documents under a new
    ///     version of it, and why the others couldn't. Compares this build with what every database of this store has
    ///     recorded for the version before. <b>Only a report:</b> a new version of a composite still rebuilds every
    ///     member. It reads the recorded definitions and changes nothing, so it can run before the build is deployed.
    /// </summary>
    /// <remarks><c>projections definitions --keep-report</c> does the same from the command line.</remarks>
    /// <exception cref="NotSupportedException">The store does not track projection definitions</exception>
    public Task<IReadOnlyList<CompositeKeepReport>> FetchCompositeKeepReportsAsync(CancellationToken token)
        => ((IEventStore)_store).CompositeKeepReportsAsync(null, token);

    /// <summary>
    ///     marten#5247: the same reports, compared with what one database has recorded.
    /// </summary>
    /// <param name="tenantIdOrDatabaseIdentifier">A tenant id, or the identifier of a database</param>
    /// <param name="token"></param>
    /// <exception cref="NotSupportedException">The store does not track projection definitions</exception>
    public Task<IReadOnlyList<CompositeKeepReport>> FetchCompositeKeepReportsAsync(string tenantIdOrDatabaseIdentifier,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantIdOrDatabaseIdentifier);
        return ((IEventStore)_store).CompositeKeepReportsAsync(tenantIdOrDatabaseIdentifier, token);
    }

    /// <summary>
    ///     marten#5247: the same reports, compared with definitions from a lock file. No database is opened.
    /// </summary>
    /// <param name="earlier">
    ///     The definitions of the version before, such as the entries of a <see cref="ProjectionDefinitionLock" />
    /// </param>
    public IReadOnlyList<CompositeKeepReport> CompositeKeepReports(IEnumerable<ProjectionDefinition> earlier)
        => ((IEventStore)_store).CompositeKeepReports(earlier);
}
