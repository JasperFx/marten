#nullable enable
using System;
using Marten.Exceptions;

namespace Marten.Services;

/// <summary>
///     Which version of a projection a session uses while the projection keeps its prior version
///     (<c>KeepPriorVersion()</c>). Without a selector a session uses the prior version. Add it to
///     <see cref="SessionOptions.ProjectionVersions" />.
/// </summary>
/// <remarks>
///     A selector names the projection, not a version number, so a later version needs no change here. For a projection
///     that does not keep a prior version there is only one version to use, and a selector makes no difference.
/// </remarks>
public sealed class ProjectionVersionSelector
{
    private ProjectionVersionSelector(string projectionName, bool onlyWhenReady)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ProjectionName = projectionName;
        OnlyWhenReady = onlyWhenReady;
    }

    public string ProjectionName { get; }

    internal bool OnlyWhenReady { get; }

    /// <summary>
    ///     Use the version the code is moving to. As long as that version has not caught up with the prior version in
    ///     every database, the first use of the session throws a <see cref="ProjectionVersionNotReadyException" />
    ///     rather than return incomplete data.
    /// </summary>
    /// <param name="projectionName">The name of the projection</param>
    public static ProjectionVersionSelector New(string projectionName) => new(projectionName, false);

    /// <summary>
    ///     Use the version the code is moving to once it has caught up with the prior version in every database, and the
    ///     prior version until then. For code that gives a correct answer from either version. The choice is made when
    ///     the session opens, and nodes may switch a few seconds apart.
    /// </summary>
    /// <param name="projectionName">The name of the projection</param>
    public static ProjectionVersionSelector NewestReady(string projectionName) => new(projectionName, true);

    public override string ToString() => $"{(OnlyWhenReady ? nameof(NewestReady) : nameof(New))}({ProjectionName})";
}
