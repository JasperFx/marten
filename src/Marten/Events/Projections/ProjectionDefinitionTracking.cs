#nullable enable
using System;
using JasperFx.Events.Projections.Definitions;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6006: what a store does when a projection's definition changed without a version bump. Chosen with
///     <see cref="ProjectionOptions.TrackDefinitions" />. Tracking is off unless that is called.
/// </summary>
public enum ProjectionDefinitionTracking
{
    /// <summary>
    ///     Store the definition and log a change at <c>Information</c> level.
    /// </summary>
    Record,

    /// <summary>
    ///     Store the definition and log a change as a warning, with the components that changed and what the change
    ///     needs.
    /// </summary>
    Warn,

    /// <summary>
    ///     Store the definition and refuse to run the projection while its documents would be a mix of two
    ///     definitions: an async shard does not start, and a session that would run an inline projection does not
    ///     save. The start fails with <c>ShardStartFailureReason.DefinitionChanged</c>, and the save throws. Both
    ///     carry a <see cref="ProjectionDefinitionChangedException" /> that lists what changed and how to clear it,
    ///     until the projection is rebuilt or the change is accepted.
    /// </summary>
    Throw
}

/// <summary>
///     marten#6006: what one database has stored for one projection name and version, for a tool to show. Read with
///     <c>store.Advanced.FetchProjectionDefinitionsAsync()</c>.
/// </summary>
/// <param name="DatabaseIdentifier">The database the row is in.</param>
/// <param name="Name">The projection's name.</param>
/// <param name="Version">The projection's version.</param>
/// <param name="Stored">
///     The definition the documents were last fully built under, the one that ran last, and the ones before it.
/// </param>
/// <param name="RegisteredBy">
///     The assembly that holds the projection, with its informational version, as the node that wrote the current
///     definition saw it. For display only: nothing orders two builds by it.
/// </param>
/// <param name="CreatedAt">When the projection was first seen in this database.</param>
/// <param name="ChangedAt">When the current definition was stored.</param>
/// <param name="CleanAt">
///     When the clean definition was stored: first seen, a finished rebuild, or an accepted change.
/// </param>
public sealed record ProjectionDefinitionState(
    string DatabaseIdentifier,
    string Name,
    uint Version,
    StoredProjectionDefinition Stored,
    string? RegisteredBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset ChangedAt,
    DateTimeOffset CleanAt)
{
    /// <summary>
    ///     Are the stored documents a mix of two definitions? True from a change without a version bump until the
    ///     projection is rebuilt or the change is accepted.
    /// </summary>
    public bool IsMixed => Stored.IsMixed;

    /// <summary>
    ///     The current definition compared with the clean one, or null when the documents are not mixed.
    /// </summary>
    public ProjectionDefinitionComparison? Change =>
        IsMixed ? ProjectionDefinitionComparison.Compare(Stored.Clean, Stored.Current) : null;
}
