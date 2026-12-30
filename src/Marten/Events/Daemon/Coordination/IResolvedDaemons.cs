#nullable enable
using JasperFx.Events.Daemon;

namespace Marten.Events.Daemon.Coordination;

/// <summary>
/// jasperfx#1582: a coordinator that can hand back a daemon it already has. <c>DaemonForDatabase</c> and
/// <c>AllDaemonsAsync</c> build the daemon of a database they have none for yet, and something that only observes,
/// such as a health check, must not do that on a node that runs nothing.
/// </summary>
internal interface IResolvedDaemons
{
    /// <summary>The daemon this coordinator already has for the database, or null.</summary>
    IProjectionDaemon? TryFindResolvedDaemon(string databaseIdentifier);
}
