#nullable enable
namespace Marten.Exceptions;

/// <summary>
///     A session asked for the new version of a projection with <c>ProjectionVersionSelector.New()</c>, and that version
///     has not caught up with the prior version yet.
/// </summary>
public class ProjectionVersionNotReadyException: MartenException
{
    public ProjectionVersionNotReadyException(string projectionName, uint version, uint priorVersion): base(
        $"Version {version} of projection '{projectionName}' has not caught up with version {priorVersion} yet, so it has incomplete data. Read version {priorVersion} by leaving out the selector, or use ProjectionVersionSelector.NewestReady(\"{projectionName}\") to read version {version} only once it has caught up.")
    {
        ProjectionName = projectionName;
        Version = version;
        PriorVersion = priorVersion;
    }

    public string ProjectionName { get; }

    /// <summary>
    ///     The version that was asked for
    /// </summary>
    public uint Version { get; }

    /// <summary>
    ///     The version that is served meanwhile
    /// </summary>
    public uint PriorVersion { get; }
}
