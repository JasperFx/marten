#nullable enable
using JasperFx.Events.Projections.Definitions;
using Marten.Events.Projections;

namespace Marten.Exceptions;

/// <summary>
///     marten#6006: thrown under <see cref="ProjectionDefinitionTracking.Throw" /> when a projection's definition
///     differs from the one its stored documents were built under, and the version is the same. The message lists
///     the components that changed, what the change needs, and the two ways to clear it: rebuild the projection, or
///     accept the change with <c>store.Advanced.AcceptProjectionDefinitionAsync()</c>.
/// </summary>
public sealed class ProjectionDefinitionChangedException: MartenException
{
    public ProjectionDefinitionChangedException(string projectionName, uint version, string databaseIdentifier,
        ProjectionDefinitionComparison comparison): base(buildMessage(projectionName, version, databaseIdentifier,
        comparison))
    {
        ProjectionName = projectionName;
        Version = version;
        DatabaseIdentifier = databaseIdentifier;
        Comparison = comparison;
    }

    /// <summary>The projection's name.</summary>
    public string ProjectionName { get; }

    /// <summary>The projection's version.</summary>
    public uint Version { get; }

    /// <summary>The database whose stored definition differs.</summary>
    public string DatabaseIdentifier { get; }

    /// <summary>
    ///     This build's definition compared with the one the stored documents were last fully built under.
    /// </summary>
    public ProjectionDefinitionComparison Comparison { get; }

    private static string buildMessage(string projectionName, uint version, string databaseIdentifier,
        ProjectionDefinitionComparison comparison)
    {
        return
            $"The definition of projection '{projectionName}' (version {version}) differs from the one its documents in database '{databaseIdentifier}' were built under, and its version is the same. " +
            $"It does not run under {nameof(ProjectionDefinitionTracking)}.{nameof(ProjectionDefinitionTracking.Throw)}.\n" +
            comparison.Describe() + "\n" +
            ProjectionDefinitionMessages.HowToClear(projectionName);
    }
}

internal static class ProjectionDefinitionMessages
{
    public static string HowToClear(string projectionName)
    {
        return
            $"To clear it: rebuild the projection ('projections rebuild --projection {projectionName}', or IProjectionDaemon.RebuildProjectionAsync), " +
            $"bump its version, or accept the change as it is with store.Advanced.AcceptProjectionDefinitionAsync(\"{projectionName}\", token) " +
            $"or 'projections fingerprint --accept {projectionName}'.";
    }
}
