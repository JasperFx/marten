using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Projections;
using Marten.Storage;
using Microsoft.Extensions.Logging;

namespace Marten.Events.Daemon;

public partial class ProjectionDaemon: JasperFxAsyncDaemon<IDocumentOperations, IQuerySession, IProjection>, IProjectionDaemon
{
    private readonly DocumentStore _store;

    public ProjectionDaemon(DocumentStore store, MartenDatabase database, ILoggerFactory loggerFactory,
        IHighWaterDetector detector)
        : base(store, database, loggerFactory, detector, store.Options.Projections)
    {
        _store = store;
        store.TrackDaemon(this);
        attachLateEventRecovery(detector);
        store.LogProjectionParkingOnce(loggerFactory.CreateLogger<ProjectionDaemon>());
    }

    public ProjectionDaemon(DocumentStore store, MartenDatabase database, ILogger logger,
        IHighWaterDetector detector)
        : base(store, database, logger, detector, store.Options.Projections)
    {
        _store = store;
        store.TrackDaemon(this);
        attachLateEventRecovery(detector);
        store.LogProjectionParkingOnce(logger);
    }

    // #6354: the LISTEN wakeup MartenDatabase.StartProjectionDaemon built for this daemon alone
    private PostgresqlListenWakeup? _listenWakeup;

    internal void OwnListenWakeup(PostgresqlListenWakeup wakeup) => _listenWakeup = wakeup;

    /// <summary>
    ///     Stops this daemon's agents and releases what it holds, including the dedicated
    ///     <c>LISTEN mt_events_appended</c> connection it opens when <c>UseListenNotifyForEventAppends</c> is on
    ///     (#6354). Safe to call more than once.
    /// </summary>
    /// <remarks>
    ///     Hides the base Dispose rather than overriding it, as it is not virtual. ProjectionDaemon names
    ///     IProjectionDaemon in its own base list, which re-implements IDisposable too, so a disposal through either
    ///     interface (a coordinator's, or a <c>using</c> over BuildProjectionDaemonAsync's result) lands here.
    /// </remarks>
    public new void Dispose()
    {
        // The base stops the high water loop first, so nothing is waiting on the wakeup when it goes
        base.Dispose();

        var wakeup = Interlocked.Exchange(ref _listenWakeup, null);
        if (wakeup != null)
        {
            ((MartenDatabase)Database).ReleaseListenWakeup(wakeup);
        }
    }

    // #6309: late event recovery asks the daemon whether this node runs the database's lead shard before it probes
    private void attachLateEventRecovery(IHighWaterDetector detector)
    {
        if (detector is HighWaterDetector highWater)
        {
            highWater.LateEvents.AttachDaemon(this);
            LateEvents = highWater.LateEvents;
        }
    }

    /// <summary>
    ///     #6309: the late event recovery of this daemon's high water detector, when it has Marten's own detector.
    /// </summary>
    internal LateEventRecovery? LateEvents { get; private set; }

    /// <summary>
    ///     Rebuild one identity of a single-stream projection inside the shard that runs it (marten#6071,
    ///     jasperfx#1201). JasperFx's, with one refusal of Marten's own in front of it.
    /// </summary>
    /// <remarks>
    ///     A projection whose documents are kept in custom projection storage (an EF Core entity, say) is refused
    ///     with <see cref="IdentityRebuildRefusal.NotSupportedByStore" />. The re-fold clears the identity with
    ///     <c>IProjectionStorage.HardDeleteById</c> inside the shard's own batch, and that storage need not
    ///     implement it. Finding that out inside the batch would fail the batch, so it is refused here, before
    ///     anything is queued. Rebuild such a projection with <c>RebuildProjectionAsync</c>.
    /// </remarks>
    public new Task<IdentityRebuildResult> RebuildIdentityAsync(string projectionName, string? tenantId,
        object identity, CancellationToken token)
        => RebuildIdentityAsync(projectionName,
            new IdentityRebuildRequest(tenantId ?? StorageConstants.DefaultTenantId, identity), token);

    /// <inheritdoc cref="RebuildIdentityAsync(string, string, object, CancellationToken)" />
    public new Task<IdentityRebuildResult> RebuildIdentityAsync(string projectionName,
        IdentityRebuildRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(projectionName);
        ArgumentNullException.ThrowIfNull(request);

        if (_store.Options.Projections.TryFindProjection(projectionName, out var source)
            && source is IAggregateProjection aggregate
            && _store.Options.CustomProjectionStorageProviders.ContainsKey(aggregate.AggregateType))
        {
            return Task.FromException<IdentityRebuildResult>(new IdentityRebuildRefusedException(projectionName,
                request.Identity, IdentityRebuildRefusal.NotSupportedByStore,
                $"'{aggregate.AggregateType.Name}' is kept in custom projection storage, which Marten cannot clear "
                + "inside the shard's batch. Rebuild the projection with RebuildProjectionAsync."));
        }

        return base.RebuildIdentityAsync(projectionName, request, token);
    }

    public override string ToString()
    {
        return $"Daemon: {Database.DatabaseUri} ({Database.Identifier})";
    }
}
