#nullable enable
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Progress;
using Marten.Internal.Operations;

namespace Marten.Events.Daemon.Internals;

internal static class EventRangeExtensions
{
    internal static IStorageOperation BuildProgressionOperation(this EventRange range, EventGraph events)
    {
        if (range.SequenceFloor != 0) return new UpdateProjectionProgress(events, range);

        return range.SideEffects() switch
        {
            null => new InsertProjectionProgress(events, range),
            { Epoch: null } => new InsertFencedProjectionProgress(events, range),

            // Handing the side effects over created the row
            _ => new UpdateProjectionProgress(events, range)
        };
    }

    /// <summary>
    /// marten#6420: what the agent of this range knows about the side effects of its shard, when there are two versions
    /// of its projection. Null for the row of a member of a composite projection: that is written together with the row
    /// of the composite, which is the one that counts.
    /// </summary>
    internal static SideEffectStanding? SideEffects(this EventRange range)
        => range.Agent?.SideEffects is { } sideEffects && range.Agent.Name.Identity == range.ShardName.Identity
            ? sideEffects
            : null;

    /// <summary>
    /// marten#6420: another version of the projection performs the side effects of this range, or did so already.
    /// </summary>
    internal static bool IsSilent(this EventRange range)
        => range.Agent is { SideEffects: not null, SideEffectsSuppressed: true };
}
