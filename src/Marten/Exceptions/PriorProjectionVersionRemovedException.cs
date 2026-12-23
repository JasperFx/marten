#nullable enable
namespace Marten.Exceptions;

/// <summary>
///     The code no longer has the version of a projection that was being served, while the version that was to take over
///     has not caught up. Thrown when the application starts, so that it does not serve incomplete data.
/// </summary>
public class PriorProjectionVersionRemovedException: MartenException
{
    public PriorProjectionVersionRemovedException(string projectionName, uint version, uint priorVersion,
        uint registeredVersion, string database): base(
        $"Projection '{projectionName}' is registered with version {registeredVersion} and without version {priorVersion}, but version {priorVersion} is still being served: version {version} has not caught up with it in database '{database}'. Put KeepPriorVersion({priorVersion}) back, and remove it in a later deployment when version {version} has caught up.")
    {
        ProjectionName = projectionName;
        Version = version;
        PriorVersion = priorVersion;
    }

    public string ProjectionName { get; }

    /// <summary>
    ///     The version that was being built to take over
    /// </summary>
    public uint Version { get; }

    /// <summary>
    ///     The version that is still being served
    /// </summary>
    public uint PriorVersion { get; }
}
