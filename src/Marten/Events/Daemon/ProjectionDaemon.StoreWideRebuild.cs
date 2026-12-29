#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Storage;

namespace Marten.Events.Daemon;

/// <summary>
///     A rebuild of a projection for every tenant, as the store needs to know about it (#6521).
/// </summary>
/// <remarks>
///     <para>
///         Under per-tenant partitioned events the daemon rebuilds a projection tenant by tenant, and has the store
///         tear down one tenant at a time. The table of a flat table projection has no tenant, so it can only be
///         emptied as a whole, and exactly once: before the first tenant is replayed and after every tenant's shard
///         has stopped. A shard still running would write rows for its tenant that the replay then writes again.
///     </para>
///     <para>
///         The daemon asks the database for the tenants once it has claimed the projection, when no shard of it can
///         start any more, and before it touches the first tenant. That is where the teardown runs. The rebuild is
///         found through the flow of the call, because the coordinator asks the same question of the database while
///         a rebuild runs, and must not tear anything down.
///     </para>
/// </remarks>
internal sealed class StoreWideRebuild
{
    private static readonly AsyncLocal<StoreWideRebuild?> _current = new();

    private readonly ProjectionDaemon _daemon;
    private readonly DocumentStore _store;
    private string? _tornDown;

    public StoreWideRebuild(ProjectionDaemon daemon, DocumentStore store)
    {
        _daemon = daemon;
        _store = store;
    }

    public static StoreWideRebuild? Current => _current.Value;

    public async Task RunAsync(Func<Task> rebuild)
    {
        _current.Value = this;
        await rebuild().ConfigureAwait(false);
    }

    /// <summary>
    ///     True when this rebuild emptied the flat tables of the projection already
    /// </summary>
    public bool HasTornDown(string projectionName) => _tornDown == projectionName;

    public async Task TeardownAsync(MartenDatabase database, string projectionName, IReadOnlyList<string> tenantIds,
        CancellationToken token)
    {
        if (tenantIds.Count == 0 || _tornDown != null || !ReferenceEquals(database, _daemon.Database)) return;
        if (!_store.WritesFlatTable(projectionName)) return;

        await _daemon.PauseShardAsync(projectionName, null, token).ConfigureAwait(false);
        await _store.TeardownFlatTablesForAllTenantsAsync(database, projectionName, tenantIds, token)
            .ConfigureAwait(false);

        _tornDown = projectionName;
    }

    /// <summary>
    ///     The flat table projections in a projection: itself, or the members of a composite
    /// </summary>
    public static IEnumerable<FlatTableProjection> FlatTablesOf(object source)
    {
        return source switch
        {
            FlatTableProjection flat => [flat],
            CompositeProjection composite => composite.AllProjections().OfType<FlatTableProjection>(),
            _ => []
        };
    }

    public static NotSupportedException RefuseOneTenant(string projectionName, string tenantId,
        FlatTableProjection flatTable)
    {
        return new NotSupportedException(
            $"The projection '{projectionName}' cannot be rebuilt for the tenant '{tenantId}' alone, because it writes the flat table {flatTable.Table.Identifier}. "
            + "The rows of a flat table cannot be told apart by tenant, so a rebuild has to empty the whole table and replay every tenant. "
            + "Rebuild the projection store-wide instead, with RebuildProjectionAsync() and no tenant id.");
    }
}

public partial class ProjectionDaemon
{
    // #6521: the rebuilds of JasperFx's daemon, with what a flat table needs around them. They hide the base's
    // methods as RebuildIdentityAsync does, and ProjectionDaemon names IProjectionDaemon in its own base list, so a
    // call through the interface lands here as well.

    private Task rebuildStoreWideAsync(Func<Task> rebuild) => new StoreWideRebuild(this, _store).RunAsync(rebuild);

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync(string, CancellationToken)" />
    public new Task RebuildProjectionAsync(string projectionName, CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync(projectionName, token));

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync(string, TimeSpan, CancellationToken)" />
    public new Task RebuildProjectionAsync(string projectionName, TimeSpan shardTimeout, CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync(projectionName, shardTimeout, token));

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync(Type, CancellationToken)" />
    public new Task RebuildProjectionAsync(Type projectionType, CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync(projectionType, token));

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync(Type, TimeSpan, CancellationToken)" />
    public new Task RebuildProjectionAsync(Type projectionType, TimeSpan shardTimeout, CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync(projectionType, shardTimeout, token));

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync{TView}(CancellationToken)" />
    public new Task RebuildProjectionAsync<TView>(CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync<TView>(token));

    /// <inheritdoc cref="JasperFx.Events.Daemon.IProjectionDaemon.RebuildProjectionAsync{TView}(TimeSpan, CancellationToken)" />
    public new Task RebuildProjectionAsync<TView>(TimeSpan shardTimeout, CancellationToken token)
        => rebuildStoreWideAsync(() => base.RebuildProjectionAsync<TView>(shardTimeout, token));

    /// <summary>
    ///     Rebuild a projection for one tenant, or for every tenant when <paramref name="tenantId" /> is null. A
    ///     projection that writes a flat table is refused for one tenant with a <see cref="NotSupportedException" />.
    /// </summary>
    public new Task RebuildProjectionAsync(string projectionName, string? tenantId, CancellationToken token)
    {
        if (tenantId == null) return RebuildProjectionAsync(projectionName, token);

        // Before the daemon stops the tenant's shard
        return _store.RefusalForOneTenant(projectionName, tenantId) is { } refusal
            ? Task.FromException(refusal)
            : base.RebuildProjectionAsync(projectionName, tenantId, token);
    }

    /// <inheritdoc cref="RebuildProjectionAsync(string, string, CancellationToken)" />
    public new Task RebuildProjectionAsync(string projectionName, string? tenantId, TimeSpan shardTimeout,
        CancellationToken token)
    {
        if (tenantId == null) return RebuildProjectionAsync(projectionName, shardTimeout, token);

        return _store.RefusalForOneTenant(projectionName, tenantId) is { } refusal
            ? Task.FromException(refusal)
            : base.RebuildProjectionAsync(projectionName, tenantId, shardTimeout, token);
    }
}
