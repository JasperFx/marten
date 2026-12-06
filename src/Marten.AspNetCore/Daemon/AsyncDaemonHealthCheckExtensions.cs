using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Subscriptions;
using Marten.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Marten.Events.Daemon;

public static class AsyncDaemonHealthCheckExtensions
{
    /// <summary>
    ///     Adds a health check for Martens Async Daemon.
    ///     The health check will verify that no async projection progression is lagging behind more than the
    ///     <paramref name="maxEventLag" />
    ///     The check will return <see cref="HealthCheckResult.Unhealthy" /> if any progression is more than
    ///     <paramref name="maxEventLag" /> behind the highWaterMark OR if any exception is thrown while doing the check.
    ///     <example>
    ///         <code>
    /// Customized Injection Example: services.AddHealthChecks().AddAsyncDaemonHealthCheck(150);
    /// </code>
    ///     </example>
    ///     Also - remember to add <c>app.MapHealthChecks("/your-health-path")</c> to the middleware pipeline
    /// </summary>
    /// <param name="builder">
    ///     <see cref="IHealthChecksBuilder" />
    /// </param>
    /// <param name="maxEventLag">
    ///     (optional) Acceptable lag of an eventprojection before it's considered unhealthy - defaults
    ///     to 100
    /// </param>
    /// <param name="maxSameLagTime">
    ///     (optional) Treat projection as healthy if maxEventLag exceeded, but projection sequence
    ///     changed since last check in given time - defaults to null (uses just maxEventLag)
    /// </param>
    /// <returns>
    ///     If healthy: <see cref="HealthCheckResult.Healthy" /> - else <see cref="HealthCheckResult.Unhealthy" />
    /// </returns>
    public static IHealthChecksBuilder AddMartenAsyncDaemonHealthCheck(
        this IHealthChecksBuilder builder,
        int maxEventLag = 100,
        TimeSpan? maxSameLagTime = null
    )
    {
        ArgumentNullException.ThrowIfNull(builder);

        // marten#6247: the check itself is JasperFx's shared ProjectionLagHealthCheck (jasperfx#1359). These three
        // registrations predate it and are kept so that code resolving them keeps working. The registration carries
        // its own settings and tracker, so a ProjectionStateTracker resolved from the container is not the one the
        // check times its shards with.
        var settings = new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime);
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ProjectionStateTracker>();

        return builder.Add(CreateRegistration<IDocumentStore>(nameof(AsyncDaemonHealthCheck), settings,
            new[] { "Marten", "AsyncDaemon" }));
    }

    /// <summary>
    ///     marten#6189: the async daemon health check for an ancillary store registered with
    ///     <c>AddMartenStore&lt;TStore&gt;()</c>. See the non-generic overload for what it checks.
    ///     <para>
    ///         Call it once per store. Each store's check is named <c>AsyncDaemonHealthCheck:&lt;store type&gt;</c>
    ///         and carries its own settings and lag tracking, so it never changes the default store's check.
    ///     </para>
    /// </summary>
    /// <typeparam name="TStore">The store's marker interface, as passed to <c>AddMartenStore&lt;TStore&gt;()</c>.</typeparam>
    /// <param name="builder"><see cref="IHealthChecksBuilder" /></param>
    /// <param name="maxEventLag">See the non-generic overload. Defaults to 100.</param>
    /// <param name="maxSameLagTime">See the non-generic overload. Defaults to null.</param>
    public static IHealthChecksBuilder AddMartenAsyncDaemonHealthCheck<TStore>(
        this IHealthChecksBuilder builder,
        int maxEventLag = 100,
        TimeSpan? maxSameLagTime = null
    ) where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The settings and the tracker travel with this store's registration rather than through the
        // singletons the default store's check uses, so registering this never re-configures that check
        builder.Services.TryAddSingleton(TimeProvider.System);
        return builder.Add(CreateRegistration<TStore>(AsyncDaemonHealthCheckNameFor<TStore>(),
            new AsyncDaemonHealthCheckSettings(maxEventLag, maxSameLagTime),
            new[] { "Marten", "AsyncDaemon", typeof(TStore).Name }));
    }

    /// <summary>
    ///     marten#6189: the name a store's async daemon check is registered under by
    ///     <see cref="AddMartenAsyncDaemonHealthCheck{TStore}" />.
    /// </summary>
    public static string AsyncDaemonHealthCheckNameFor<TStore>() where TStore : class, IDocumentStore =>
        ProjectionLagHealthCheck.NameFor(typeof(TStore));

    // marten#6247: both overloads register JasperFx's shared check, with one tracker per registration
    private static HealthCheckRegistration CreateRegistration<TStore>(string name,
        AsyncDaemonHealthCheckSettings settings, IEnumerable<string> tags) where TStore : class, IDocumentStore
    {
        return ProjectionLagHealthCheck.CreateRegistration<TStore>(name, settings, AsyncDaemonHealthCheck.ProjectionsOf,
            (store, _) => AsyncDaemonHealthCheck.EventDatabasesOf(store), tags);
    }

    /// <summary>
    ///     The settings of the async daemon health check. Marten's name for JasperFx's
    ///     <see cref="ProjectionLagHealthCheckSettings" />.
    /// </summary>
    /// <param name="MaxEventLag">See <see cref="ProjectionLagHealthCheckSettings.MaxEventLag" />.</param>
    /// <param name="MaxSameLagTime">See <see cref="ProjectionLagHealthCheckSettings.MaxSameLagTime" />.</param>
    public record AsyncDaemonHealthCheckSettings(int MaxEventLag, TimeSpan? MaxSameLagTime = null)
        : ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime);

    /// <summary>
    ///     Tracks projection state across multiple health check invocations. Marten's name for JasperFx's
    ///     <see cref="ProjectionLagTracker" />.
    /// </summary>
    public class ProjectionStateTracker: ProjectionLagTracker
    {
        /// <summary>
        ///     Every shard found lagging on the last check, keyed by database identifier and shard identity, with
        ///     when it was first seen lagging at its current sequence and that sequence. The same dictionary as
        ///     <see cref="ProjectionLagTracker.LaggingShards" />.
        /// </summary>
        public ConcurrentDictionary<string, (DateTime CheckedAt, long Sequence)> LastProjectionsChecks => LaggingShards;
    }

    /// <summary>
    ///     The async daemon health check over one Marten store: JasperFx's shared
    ///     <see cref="ProjectionLagHealthCheck" /> over the store's async projections and every one of its databases.
    /// </summary>
    public class AsyncDaemonHealthCheck: ProjectionLagHealthCheck
    {
        public AsyncDaemonHealthCheck(IDocumentStore store, AsyncDaemonHealthCheckSettings settings,
            TimeProvider timeProvider, ProjectionStateTracker stateTracker)
            : base(ProjectionsOf(store), () => EventDatabasesOf(store), settings, timeProvider, stateTracker)
        {
        }

        /// <summary>
        ///     Check one database's shards against its high-water marks.
        /// </summary>
        public Task<HealthCheckResult> CheckProjectionHealthAsync(IMartenDatabase database,
            HashSet<string> projectionsToCheck,
            CancellationToken cancellationToken)
        {
            return base.CheckProjectionHealthAsync((IEventDatabase)database, projectionsToCheck, cancellationToken);
        }

        // Read on every probe, as the store's registered projections can still change after the check is built
        internal static IEnumerable<ISubscriptionSource> ProjectionsOf(IDocumentStore store)
        {
            ArgumentNullException.ThrowIfNull(store);
            return new StoreProjections(store);
        }

        internal static async ValueTask<IReadOnlyList<IEventDatabase>> EventDatabasesOf(IDocumentStore store)
        {
            var databases = await store.Storage.AllDatabases().ConfigureAwait(false);
            return databases.Cast<IEventDatabase>().ToList();
        }

        private sealed class StoreProjections(IDocumentStore store): IEnumerable<ISubscriptionSource>
        {
            public IEnumerator<ISubscriptionSource> GetEnumerator() =>
                store.Options.Events.Projections().GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
