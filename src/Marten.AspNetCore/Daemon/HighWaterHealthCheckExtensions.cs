using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.HighWater;
using Marten.Storage;
using Weasel.Postgresql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NpgsqlTypes;

namespace Marten.Events.Daemon;

/// <summary>
///     Health check that detects a stalled or dead high-water agent — the failure mode in
///     marten#4961 that <see cref="AsyncDaemonHealthCheckExtensions" /> cannot see. That check
///     measures projection lag <em>against</em> the high-water mark, so when the high-water
///     agent itself dies the mark freezes, projections catch up to the frozen value, and it
///     reports Healthy. This check instead detects that the high-water agent has stopped and,
///     optionally, restarts it.
///     <para>
///         Two staleness signals, each used where it is actually valid (marten#4986, revised in
///         marten#5174):
///         <list type="number">
///             <item>
///                 <b>Poll-cycle age — per-tenant rows.</b> Under
///                 <c>UseTenantPartitionedEvents</c> every vectorized per-tenant poll re-stamps the
///                 <c>HighWaterMark:&lt;tenant&gt;</c> row through <c>mt_mark_event_progression</c>,
///                 which always sets <c>last_updated</c> — even when the mark does not move. Its age
///                 is therefore a direct signal that the loop is <em>cycling</em>, independent of
///                 whether the mark <em>advances</em>, so a quiet tenant never trips it. No extra
///                 write, and no dependency on ExtendedProgression.
///             </item>
///             <item>
///                 <b>Sequence gap — the store-global row.</b> There <c>last_updated</c> only moves
///                 when the mark advances, so it says nothing about liveness and the original
///                 heuristic is the honest one: the mark sitting unchanged while later events pile
///                 up past it.
///             </item>
///         </list>
///         The ExtendedProgression <c>heartbeat</c> column is deliberately <em>not</em> consulted:
///         it is never written for high-water rows (<c>ExtendedProgressionWriter.OnNext</c> drops
///         <c>HighWaterMark</c> states outright), so reading it only made the check look like it had
///         a signal it did not have — marten#5174.
///     </para>
///     <para>
///         marten#4991: on a multi-database (sharded / <c>MultiTenantedWithShardedDatabases</c>)
///         store the check probes <em>every</em> database by default. Pass a
///         <c>databaseFilter</c> to scope it to the databases this node actually hosts the daemon
///         for — otherwise a probe fans a connection out across all N databases and (with
///         <c>autoRestart</c>) would try to restart agents this node does not own. Under
///         <c>UseTenantPartitionedEvents</c> the high-water mark is tracked per tenant
///         (<c>HighWaterMark:&lt;tenant&gt;</c> rows), and those are the rows evaluated.
///     </para>
/// </summary>
public static class HighWaterHealthCheckExtensions
{
    /// <summary>
    ///     Adds a health check that reports <see cref="HealthCheckResult.Unhealthy" /> when the
    ///     high-water agent has stopped for at least <paramref name="staleThreshold" /> — via the age
    ///     of its last completed poll cycle on per-tenant rows, otherwise via the sequence-gap
    ///     heuristic (marten#4961 / marten#4986 / marten#5174).
    /// </summary>
    /// <param name="builder"><see cref="IHealthChecksBuilder" /></param>
    /// <param name="staleThreshold">
    ///     How long the high-water agent may go without completing a poll cycle (or, on the
    ///     store-global gap path, how long the mark may sit unchanged while behind the latest event
    ///     sequence) before the store is considered unhealthy. Defaults to 30 seconds.
    /// </param>
    /// <param name="minimumGap">
    ///     Store-global gap path only: the gap (highest event sequence minus high-water mark) that is
    ///     treated as "caught up" and never trips the check, absorbing the normal safe-harbor lag.
    ///     Defaults to 1.
    /// </param>
    /// <param name="autoRestart">
    ///     When <c>true</c>, an Unhealthy result also asks the local projection coordinator to
    ///     restart the high-water agent's poll loop for the affected database
    ///     (<see cref="IProjectionDaemon.RestartHighWaterAgentAsync" />). The restart never advances
    ///     the mark and is capped to once per <paramref name="staleThreshold" /> window per database
    ///     to avoid churn; the cycle is still reported <b>Unhealthy</b> so an alert fires. Defaults
    ///     to <c>false</c> (detection only). Intended for single-writer (Solo) or leader nodes —
    ///     the process running the health check must be the one hosting the daemon.
    /// </param>
    /// <param name="databaseFilter">
    ///     marten#4991: optional predicate restricting the check to a subset of the store's
    ///     databases. On a sharded / multi-tenant store where daemon distribution is spread across
    ///     nodes (e.g. Wolverine-managed), scope this to the databases whose async agents run on
    ///     the local node so the probe does not fan out to (or auto-restart agents on) databases
    ///     this node does not host. Defaults to <c>null</c> (every database — today's behavior).
    ///     <para>
    ///         This predicate is captured at registration time, so it cannot resolve services. When
    ///         ownership is runtime state that has to be re-read on each probe — Wolverine-managed
    ///         daemon distribution being the usual case — use the overload taking a
    ///         <c>Func&lt;IServiceProvider, IMartenDatabase, bool&gt;</c> instead (marten#5061).
    ///     </para>
    /// </param>
    /// <param name="includeExternallyManaged">
    ///     marten#4991: by default the check only runs under <see cref="DaemonMode.Solo" /> /
    ///     <see cref="DaemonMode.HotCold" />, because in <see cref="DaemonMode.ExternallyManaged" />
    ///     this store hosts no daemon and a frozen mark is legitimate. Set this to <c>true</c> to
    ///     also assert under <see cref="DaemonMode.ExternallyManaged" /> (e.g. Wolverine-managed
    ///     distribution) — in which case only the per-tenant poll-cycle signal is used, never the
    ///     store-global gap heuristic, since an external owner can legitimately pause the mark.
    ///     A non-partitioned store therefore has nothing to assert on there. Combine with
    ///     <paramref name="databaseFilter" /> so the check only asserts on databases the local node
    ///     actually owns. Defaults to <c>false</c>.
    /// </param>
    public static IHealthChecksBuilder AddMartenHighWaterHealthCheck(
        this IHealthChecksBuilder builder,
        TimeSpan? staleThreshold = null,
        long minimumGap = 1,
        bool autoRestart = false,
        Func<IMartenDatabase, bool>? databaseFilter = null,
        bool includeExternallyManaged = false
    )
    {
        return builder.registerHighWaterHealthCheck(new HighWaterHealthCheckSettings(
            staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap, autoRestart, databaseFilter,
            includeExternallyManaged));
    }

    /// <summary>
    ///     marten#5061: same check, but with a <paramref name="databaseFilter" /> that is handed the
    ///     <see cref="IServiceProvider" /> and re-evaluated on <em>every</em> probe. Use this
    ///     overload when "the databases this node owns" is runtime state rather than something known
    ///     at registration time — the common case under Wolverine-managed daemon distribution, where
    ///     agent assignments move between nodes over the process's lifetime:
    ///     <code>
    ///     Services.AddHealthChecks().AddMartenHighWaterHealthCheck(
    ///         (services, database) => services.GetRequiredService&lt;IWolverineRuntime&gt;()
    ///             .Agents.AllLocallyOwnedDatabaseIds()
    ///             .Any(id =&gt; id.Name.EqualsIgnoreCase(database.Identifier)),
    ///         staleThreshold: TimeSpan.FromSeconds(30),
    ///         includeExternallyManaged: true);
    ///     </code>
    ///     The <see cref="IServiceProvider" /> passed in is the one the health check itself was
    ///     resolved from, so scoped services are legal.
    /// </summary>
    /// <param name="builder"><see cref="IHealthChecksBuilder" /></param>
    /// <param name="databaseFilter">
    ///     Provider-aware predicate, invoked once per database per probe. Return <c>true</c> for the
    ///     databases this node should assert on.
    /// </param>
    /// <param name="staleThreshold">See the other overload. Defaults to 30 seconds.</param>
    /// <param name="minimumGap">See the other overload. Defaults to 1.</param>
    /// <param name="autoRestart">See the other overload. Defaults to <c>false</c>.</param>
    /// <param name="includeExternallyManaged">
    ///     See the other overload. Usually <c>true</c> when this overload is what you need, since
    ///     runtime-assigned ownership implies <see cref="DaemonMode.ExternallyManaged" />. Defaults
    ///     to <c>false</c>.
    /// </param>
    public static IHealthChecksBuilder AddMartenHighWaterHealthCheck(
        this IHealthChecksBuilder builder,
        Func<IServiceProvider, IMartenDatabase, bool> databaseFilter,
        TimeSpan? staleThreshold = null,
        long minimumGap = 1,
        bool autoRestart = false,
        bool includeExternallyManaged = false
    )
    {
        ArgumentNullException.ThrowIfNull(databaseFilter);

        return builder.registerHighWaterHealthCheck(new HighWaterHealthCheckSettings(
            staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap, autoRestart, DatabaseFilter: null,
            includeExternallyManaged, databaseFilter));
    }

    /// <summary>
    ///     marten#5705: the same check for an ancillary store registered with
    ///     <c>AddMartenStore&lt;TStore&gt;()</c>. The parameterless overloads check the default
    ///     <see cref="IDocumentStore" />, which is not registered at all when an application uses only
    ///     separate stores. This one probes <typeparamref name="TStore" /> and, with
    ///     <paramref name="autoRestart" />, restarts through that store's own
    ///     <see cref="Marten.Events.Daemon.Coordination.IProjectionCoordinator{T}" />.
    ///     <para>
    ///         Call it once per store. Each store gets its own check, named
    ///         <c>HighWaterHealthCheck:&lt;store type&gt;</c>, with its own settings, so registering it
    ///         never changes the default store's check.
    ///     </para>
    /// </summary>
    /// <typeparam name="TStore">The store's marker interface, as passed to <c>AddMartenStore&lt;TStore&gt;()</c>.</typeparam>
    /// <param name="builder"><see cref="IHealthChecksBuilder" /></param>
    /// <param name="staleThreshold">See the non-generic overload. Defaults to 30 seconds.</param>
    /// <param name="minimumGap">See the non-generic overload. Defaults to 1.</param>
    /// <param name="autoRestart">See the non-generic overload. Defaults to <c>false</c>.</param>
    /// <param name="databaseFilter">See the non-generic overload. Defaults to <c>null</c> (every database).</param>
    /// <param name="includeExternallyManaged">See the non-generic overload. Defaults to <c>false</c>.</param>
    public static IHealthChecksBuilder AddMartenHighWaterHealthCheck<TStore>(
        this IHealthChecksBuilder builder,
        TimeSpan? staleThreshold = null,
        long minimumGap = 1,
        bool autoRestart = false,
        Func<IMartenDatabase, bool>? databaseFilter = null,
        bool includeExternallyManaged = false
    ) where TStore : class, IDocumentStore
    {
        return builder.registerHighWaterHealthCheck<TStore>(new HighWaterHealthCheckSettings(
            staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap, autoRestart, databaseFilter,
            includeExternallyManaged));
    }

    /// <summary>
    ///     marten#5705: the provider-aware filter overload (marten#5061) for an ancillary store registered
    ///     with <c>AddMartenStore&lt;TStore&gt;()</c>. See the other generic overload.
    /// </summary>
    /// <typeparam name="TStore">The store's marker interface, as passed to <c>AddMartenStore&lt;TStore&gt;()</c>.</typeparam>
    /// <param name="builder"><see cref="IHealthChecksBuilder" /></param>
    /// <param name="databaseFilter">
    ///     Provider-aware predicate, invoked once per database per probe. Return <c>true</c> for the
    ///     databases this node should assert on.
    /// </param>
    /// <param name="staleThreshold">See the non-generic overload. Defaults to 30 seconds.</param>
    /// <param name="minimumGap">See the non-generic overload. Defaults to 1.</param>
    /// <param name="autoRestart">See the non-generic overload. Defaults to <c>false</c>.</param>
    /// <param name="includeExternallyManaged">See the non-generic overload. Defaults to <c>false</c>.</param>
    public static IHealthChecksBuilder AddMartenHighWaterHealthCheck<TStore>(
        this IHealthChecksBuilder builder,
        Func<IServiceProvider, IMartenDatabase, bool> databaseFilter,
        TimeSpan? staleThreshold = null,
        long minimumGap = 1,
        bool autoRestart = false,
        bool includeExternallyManaged = false
    ) where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(databaseFilter);

        return builder.registerHighWaterHealthCheck<TStore>(new HighWaterHealthCheckSettings(
            staleThreshold ?? TimeSpan.FromSeconds(30), minimumGap, autoRestart, DatabaseFilter: null,
            includeExternallyManaged, databaseFilter));
    }

    /// <summary>
    ///     marten#5705: the name a store's high-water check is registered under, so a caller filtering
    ///     health check results can find it.
    /// </summary>
    public static string HighWaterHealthCheckNameFor<TStore>() where TStore : class, IDocumentStore =>
        HighWaterMarkHealthCheck.NameFor(typeof(TStore));

    /// <summary>
    ///     jasperfx#1532: a high-water health check registration for the store registered as
    ///     <typeparamref name="TStore" />, built on the shared <see cref="HighWaterMarkHealthCheck.CreateRegistration{TStore}" />
    ///     with Marten's own reading of its high-water rows, database filters and <c>ExternallyManaged</c> opt-in. The
    ///     registration carries its own tracker. <c>AddMartenHighWaterHealthCheck&lt;TStore&gt;()</c> adds one of these.
    /// </summary>
    /// <param name="name">The check's name.</param>
    /// <param name="settings">The thresholds, filters and opt-ins.</param>
    /// <param name="tags">The check's tags.</param>
    /// <typeparam name="TStore">The service the store is registered as.</typeparam>
    public static HealthCheckRegistration CreateHighWaterHealthCheckRegistration<TStore>(string name,
        HighWaterHealthCheckSettings settings, IEnumerable<string>? tags = null) where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(settings);

        return HighWaterMarkHealthCheck.CreateRegistration<TStore>(name, settings.ToShared(),
            store => HighWaterHealthCheck.ScopeFor(store, settings),
            (services, store, token) => HighWaterHealthCheck.DatabasesFor(store, settings, services),
            (store, database, token) => HighWaterHealthCheck.ObserveAsync(store, database, token),
            services => typeof(TStore) == typeof(IDocumentStore)
                ? services.GetService<IProjectionCoordinator>()
                : services.GetService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<TStore>>(),
            tags);
    }

    private static IHealthChecksBuilder registerHighWaterHealthCheck<TStore>(this IHealthChecksBuilder builder,
        HighWaterHealthCheckSettings settings) where TStore : class, IDocumentStore
    {
        // The settings travel with this store's registration rather than through the
        // HighWaterHealthCheckSettings singleton, which belongs to the default store's check. Replacing
        // that singleton here would silently re-configure the default check, or another store's. The
        // registration keeps its own tracker (jasperfx#1532).
        builder.Services.TryAddSingleton(TimeProvider.System);
        return builder.Add(CreateHighWaterHealthCheckRegistration<TStore>(HighWaterHealthCheckNameFor<TStore>(),
            settings, new[] { "Marten", "AsyncDaemon", "HighWater", typeof(TStore).Name }));
    }

    private static IHealthChecksBuilder registerHighWaterHealthCheck(this IHealthChecksBuilder builder,
        HighWaterHealthCheckSettings settings)
    {
        // marten#5061: registered as a factory rather than a bare instance so an application that
        // needs to reach further into DI than ScopedDatabaseFilter allows still has a supported
        // override point (Replace a Singleton factory, not a Singleton instance).
        builder.Services.Replace(ServiceDescriptor.Singleton(_ => settings));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<HighWaterStateTracker>();
        return builder.AddCheck<HighWaterHealthCheck>(
            HighWaterMarkHealthCheck.DefaultName,
            tags: new[] { "Marten", "AsyncDaemon", "HighWater" }
        );
    }

    /// <summary>
    ///     DI-injected settings for <see cref="HighWaterHealthCheck" />.
    /// </summary>
    /// <param name="ScopedDatabaseFilter">
    ///     marten#5061: provider-aware alternative to <paramref name="DatabaseFilter" />, resolved
    ///     against the health check's own <see cref="IServiceProvider" /> on every probe. When both
    ///     are set a database must satisfy both.
    /// </param>
    public record HighWaterHealthCheckSettings(
        TimeSpan StaleThreshold,
        long MinimumGap,
        bool AutoRestart = false,
        Func<IMartenDatabase, bool>? DatabaseFilter = null,
        bool IncludeExternallyManaged = false,
        Func<IServiceProvider, IMartenDatabase, bool>? ScopedDatabaseFilter = null)
    {
        /// <summary>The thresholds the shared <see cref="HighWaterMarkHealthCheck" /> takes (jasperfx#1532).</summary>
        public HighWaterMarkHealthSettings ToShared() => new(StaleThreshold, MinimumGap, AutoRestart);
    }

    /// <summary>
    ///     What the default store's check remembers between probes: the previous reading of each high-water row and the
    ///     last auto-restart of each database. Since jasperfx#1532 it is the shared <see cref="HighWaterMarkTracker" />.
    /// </summary>
    public class HighWaterStateTracker: HighWaterMarkTracker
    {
        /// <summary>
        ///     No longer written. The readings are the shared <see cref="HighWaterMarkTracker.Readings" /> since
        ///     jasperfx#1532.
        /// </summary>
        [Obsolete("No longer written: the check keeps its readings in HighWaterMarkTracker.Readings since JasperFx 3.39 (jasperfx#1532)")]
        public new ConcurrentDictionary<string, (DateTimeOffset FirstObservedAt, long HighWaterMark)> Readings { get; } =
            new();
    }

    /// <summary>
    ///     marten#5705: the health check for an ancillary store registered with
    ///     <c>AddMartenStore&lt;TStore&gt;()</c>. Probes <typeparamref name="TStore" /> and restarts
    ///     through its <see cref="Marten.Events.Daemon.Coordination.IProjectionCoordinator{T}" />.
    /// </summary>
    public class HighWaterHealthCheck<TStore>: HighWaterHealthCheck where TStore : class, IDocumentStore
    {
        public HighWaterHealthCheck(TStore store, HighWaterHealthCheckSettings settings, TimeProvider timeProvider,
            HighWaterStateTracker tracker, IServiceProvider services)
            : base(store, settings, timeProvider, tracker, services)
        {
        }

        protected override IProjectionCoordinator? resolveCoordinator(IServiceProvider services) =>
            services.GetService<Marten.Events.Daemon.Coordination.IProjectionCoordinator<TStore>>();
    }

    /// <summary>
    ///     Health check implementation. Since jasperfx#1532 the decision, the memory between probes and the
    ///     auto-restart are the shared <see cref="HighWaterMarkHealthCheck" />'s; this class supplies how Marten reads its
    ///     high-water rows, which databases it checks and whether it judges them at all.
    /// </summary>
    public class HighWaterHealthCheck: HighWaterMarkHealthCheck
    {
        // The store-global high-water identity and the per-tenant prefix — the canonical grammar the
        // high-water machinery writes and reads (Marten.Events.Daemon.HighWater.HighWaterShardIdentity).
        private const string HighWaterMarkShard = HighWaterShardIdentity.StoreGlobal;
        private const string PerTenantHighWaterPrefix = HighWaterShardIdentity.PerTenantPrefix;

        public HighWaterHealthCheck(IDocumentStore store, HighWaterHealthCheckSettings settings,
            TimeProvider timeProvider, HighWaterStateTracker tracker, IServiceProvider services)
            : this(store, settings, timeProvider, tracker, services, new CheckHolder())
        {
        }

        // The coordinator is resolved through the virtual resolveCoordinator when a restart is due, which the base
        // constructor cannot reach through `this`, so the holder hands the finished check to the lambda.
        private HighWaterHealthCheck(IDocumentStore store, HighWaterHealthCheckSettings settings,
            TimeProvider timeProvider, HighWaterStateTracker tracker, IServiceProvider services, CheckHolder holder)
            : base(() => ScopeFor(store, settings),
                _ => DatabasesFor(store, settings, services),
                (database, token) => ObserveAsync(store, database, token),
                (settings ?? throw new ArgumentNullException(nameof(settings))).ToShared(), timeProvider, tracker,
                () => holder.Check?.resolveCoordinator(services))
        {
            holder.Check = this;
        }

        private sealed class CheckHolder
        {
            public HighWaterHealthCheck? Check;
        }

        /// <summary>
        ///     The coordinator <c>autoRestart</c> asks for this store's daemon. The default store's check
        ///     uses the unmarked <see cref="IProjectionCoordinator" />; an ancillary store's check uses its
        ///     own (marten#5705).
        /// </summary>
        protected virtual IProjectionCoordinator? resolveCoordinator(IServiceProvider services) =>
            services.GetService<IProjectionCoordinator>();

        // The high-water mark is only expected to advance when this store is actually responsible for running the
        // async daemon: Solo / HotCold, or ExternallyManaged when opted in (marten#4991), and then only by the
        // per-tenant poll-cycle signal, since an external owner may legitimately pause the store-global mark.
        internal static HighWaterMarkScope ScopeFor(IDocumentStore store, HighWaterHealthCheckSettings settings)
        {
            if (store.Options is not StoreOptions options)
            {
                return new HighWaterMarkScope(false, false, HighWaterMarkHealth.Healthy);
            }

            var projections = options.Projections;
            return HighWaterMarkHealth.ScopeFor(projections.HasAnyAsyncProjections(), projections.AsyncMode,
                settings.IncludeExternallyManaged);
        }

        // marten#4991: scope to the databases this node owns so the probe does not fan out to (or auto-restart)
        // databases the local node does not host the daemon for. marten#5061: ScopedDatabaseFilter is evaluated per
        // probe, against the provider the check was resolved from. When both filters are set, both must pass.
        internal static async ValueTask<IReadOnlyList<IEventDatabase>> DatabasesFor(IDocumentStore store,
            HighWaterHealthCheckSettings settings, IServiceProvider services)
        {
            IEnumerable<IMartenDatabase> scoped = await store.Storage.AllDatabases().ConfigureAwait(false);

            if (settings.DatabaseFilter != null)
            {
                scoped = scoped.Where(settings.DatabaseFilter);
            }

            if (settings.ScopedDatabaseFilter != null)
            {
                scoped = scoped.Where(database => settings.ScopedDatabaseFilter(services, database));
            }

            return scoped.Cast<IEventDatabase>().ToList();
        }

        /// <summary>
        ///     The high-water rows of one database to judge. Under <c>UseTenantPartitionedEvents</c> (or once per-tenant
        ///     rows exist) the authoritative rows are the per-tenant <c>HighWaterMark:&lt;tenant&gt;</c> rows, judged by
        ///     their poll time: every vectorized per-tenant poll re-stamps <c>last_updated</c>, mark advance or not
        ///     (marten#5174). Otherwise it is the store-global row, whose <c>last_updated</c> moves only when the mark
        ///     advances, so it is judged by the sequence gap. The store-global row is never gap-assessed in per-tenant
        ///     mode, since the daemon skips its loop there (marten#4991).
        /// </summary>
        internal static async Task<IReadOnlyList<HighWaterMarkObservation>> ObserveAsync(IDocumentStore store,
            IEventDatabase database, CancellationToken token)
        {
            var martenDatabase = (IMartenDatabase)database;
            var rows = await readHighWaterRowsAsync(martenDatabase, store.Options.Events.DatabaseSchemaName, token)
                .ConfigureAwait(false);

            var perTenantMode = (store.Options is StoreOptions { Events.UseTenantPartitionedEvents: true }) ||
                                rows.Any(x => x.IsPerTenant);

            return rows
                .Where(x => x.IsPerTenant == perTenantMode)
                .Select(x => x.IsPerTenant
                    ? new HighWaterMarkObservation(database.Identifier, x.ShardName, x.Sequence,
                        HighWaterMarkSignal.PollCycle, x.LastUpdated)
                    : new HighWaterMarkObservation(database.Identifier, x.ShardName, x.Sequence))
                .ToList();
        }

        /// <summary>
        ///     marten#5174: read just the high-water progression rows, with <c>last_updated</c>. This used
        ///     to go through <see cref="IEventDatabase.AllProjectionProgress(CancellationToken)" /> and
        ///     filter in memory, which pulled every projection × tenant row on every probe and still could
        ///     not see <c>last_updated</c> — <see cref="JasperFx.Events.Projections.ShardState" /> has no
        ///     field for it. Two high-water rows out of hundreds is the whole working set here. The
        ///     ExtendedProgression <c>heartbeat</c> column is never read: nothing writes it for a high-water row.
        /// </summary>
        private static async Task<IReadOnlyList<HighWaterRow>> readHighWaterRowsAsync(IMartenDatabase database,
            string schema, CancellationToken token)
        {
            await database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

            var rows = new List<HighWaterRow>();

            await using var conn = database.CreateConnection();
            await conn.OpenAsync(token).ConfigureAwait(false);
            try
            {
                // Both operands are compile-time constants from HighWaterShardIdentity, so there is no
                // pattern grammar reaching this from user input.
                await using var reader = await conn
                    .CreateCommand(
                        $"select name, last_seq_id, last_updated from {schema}.mt_event_progression where name = :global or name like :prefix")
                    .With("global", HighWaterMarkShard, NpgsqlDbType.Varchar)
                    .With("prefix", PerTenantHighWaterPrefix + "%", NpgsqlDbType.Varchar)
                    .ExecuteReaderAsync(token).ConfigureAwait(false);

                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var name = await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false);
                    var sequence = await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false);
                    DateTimeOffset? lastUpdated = await reader.IsDBNullAsync(2, token).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(2, token).ConfigureAwait(false);

                    rows.Add(new HighWaterRow(name, sequence, lastUpdated));
                }
            }
            finally
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }

            return rows;
        }

        private record HighWaterRow(string ShardName, long Sequence, DateTimeOffset? LastUpdated)
        {
            public bool IsPerTenant { get; } =
                !string.Equals(ShardName, HighWaterMarkShard, StringComparison.Ordinal);
        }
    }
}
