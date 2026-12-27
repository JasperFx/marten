using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Marten.Events.Daemon;

/// <summary>
///     marten#6122: an ASP.NET Core health check over parked projection identities (marten#6003). It reports
///     <see cref="HealthStatus.Degraded" /> while any identity is parked in any of the store's databases, and
///     <see cref="HealthStatus.Unhealthy" /> while a shard is paused at the parking cap
///     (<see cref="ShardFailureCategory.ParkedLimitReached" />).
/// </summary>
/// <remarks>
///     A parked identity's document is stuck at its last good state until someone replays or discards it, but the
///     rest of the projection keeps going, so that is Degraded. A shard that hit the cap has stopped altogether, so
///     that is Unhealthy. The cap is read from the extended progression columns (on by default in Marten 10), so it
///     works from any node, whichever one runs the shard.
/// </remarks>
public static class ParkedIdentitiesHealthCheckExtensions
{
    /// <summary>
    ///     Register the parked identities health check for the store registered with <c>AddMarten()</c>.
    ///     Remember to add <c>app.MapHealthChecks("/your-health-path")</c> to the middleware pipeline.
    /// </summary>
    public static IHealthChecksBuilder AddMartenParkedIdentitiesHealthCheck(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Add(CreateParkedIdentitiesHealthCheckRegistration<IDocumentStore>(
            ParkedIdentityHealthCheck.DefaultName, new[] { "Marten", "AsyncDaemon", "Parked" }));
    }

    /// <summary>
    ///     Register the parked identities health check for a store registered with
    ///     <c>AddMartenStore&lt;TStore&gt;()</c>. Each store's check is named
    ///     <c>ParkedIdentitiesHealthCheck:&lt;store type&gt;</c>, so it can sit beside the default store's check.
    /// </summary>
    /// <typeparam name="TStore">The store's marker interface, as passed to <c>AddMartenStore&lt;TStore&gt;()</c>.</typeparam>
    public static IHealthChecksBuilder AddMartenParkedIdentitiesHealthCheck<TStore>(this IHealthChecksBuilder builder)
        where TStore : class, IDocumentStore
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Add(CreateParkedIdentitiesHealthCheckRegistration<TStore>(
            ParkedIdentityHealthCheck.NameFor(typeof(TStore)),
            new[] { "Marten", "AsyncDaemon", "Parked", typeof(TStore).Name }));
    }

    /// <summary>
    ///     jasperfx#1532: the registration both <c>AddMartenParkedIdentitiesHealthCheck</c> overloads add, the shared
    ///     <see cref="ParkedIdentityHealthCheck" /> over every database of the store registered as
    ///     <typeparamref name="TStore" />. Marten persists the shard failure columns, so the progression alone shows a
    ///     shard paused at the parking cap from any node and no running daemons are read.
    /// </summary>
    /// <param name="name">The check's name.</param>
    /// <param name="tags">The check's tags.</param>
    /// <typeparam name="TStore">The service the store is registered as.</typeparam>
    public static HealthCheckRegistration CreateParkedIdentitiesHealthCheckRegistration<TStore>(string name,
        IEnumerable<string>? tags = null) where TStore : class, IDocumentStore
        => ParkedIdentityHealthCheck.CreateRegistration<TStore>(name, allDatabasesAsync, runningDaemons: null, tags);

    private static async ValueTask<IReadOnlyList<IEventDatabase>> allDatabasesAsync(IDocumentStore store,
        CancellationToken token)
        => (await store.Storage.AllDatabases().ConfigureAwait(false)).Cast<IEventDatabase>().ToList();

    /// <summary>
    ///     Degraded while any identity is parked, Unhealthy while any shard is paused at the parking cap, in any of
    ///     the store's databases. Since jasperfx#1532 this is the shared <see cref="ParkedIdentityHealthCheck" /> over the
    ///     store's databases.
    /// </summary>
    public sealed class ParkedIdentitiesHealthCheck: ParkedIdentityHealthCheck
    {
        /// <summary>
        ///     How many parked identities of each projection the check lists by name (marten#6132). The counts still
        ///     cover all of them.
        /// </summary>
        public new const int IdentitiesListedPerProjection = ParkedIdentityHealthCheck.IdentitiesListedPerProjection;

        /// <summary>Construct the check over a store.</summary>
        public ParkedIdentitiesHealthCheck(IDocumentStore store)
            : base(databasesOf(store ?? throw new ArgumentNullException(nameof(store))))
        {
        }

        private static Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databasesOf(
            IDocumentStore store) => token => allDatabasesAsync(store, token);
    }
}
