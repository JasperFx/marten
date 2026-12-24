using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Operations;
using NpgsqlTypes;
using Weasel.Postgresql;

using Marten.Services;

namespace Marten.Events.Daemon.Progress;

internal class DeleteProjectionProgress: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly string _shardName;
    private readonly bool _keepsSideEffectRight;

    /// <param name="keepsSideEffectRight">
    /// marten#6420: the side effects of this shard are handed over between two versions of its projection. Which one
    /// has them is stored in the row, so that goes back to 0 instead.
    /// </param>
    public DeleteProjectionProgress(EventGraph events, string shardName, bool keepsSideEffectRight = false)
    {
        _events = events;
        _shardName = shardName;
        _keepsSideEffectRight = keepsSideEffectRight;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        if (_keepsSideEffectRight)
        {
            // What was done already is not done again, and an agent that still runs is refused from here on
            var reset = builder.AppendWithParameters(
                $"update {_events.ProgressionTable} set last_seq_id = 0, side_effect_position = 0, side_effect_epoch = side_effect_epoch + 1, side_effects_after = case when side_effects_after is null then null else greatest(side_effects_after, last_seq_id) end, last_updated = transaction_timestamp() where name = ? and side_effect_epoch is not null");
            reset[0].Value = _shardName;
            reset[0].NpgsqlDbType = NpgsqlDbType.Varchar;

            builder.StartNewCommand();
        }

        // #4596 Session 3: per-tenant scoping flows through the shard name
        // itself. Callers wanting to delete one tenant's progression pass the
        // tenant-bearing ShardName.Identity (e.g. "OrdersProjection:All:alpha").
        // No tenant_id column on mt_event_progression — see EventProgressionTable.
        var parameters =
            builder.AppendWithParameters(
                $"delete from {_events.ProgressionTable} where name = ?{(_keepsSideEffectRight ? " and side_effect_epoch is null" : "")}");

        parameters[0].Value = _shardName;
        parameters[0].NpgsqlDbType = NpgsqlDbType.Varchar;
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role()
    {
        return OperationRole.Events;
    }
}
