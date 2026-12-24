#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Services;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Progress;

/// <summary>
/// marten#6420: the first progress of a shard of one of two versions of a projection, of which the side effects were not
/// handed over when its agent started. As <see cref="InsertProjectionProgress" />, except that it changes nothing when
/// they were handed over since: that gives the row an epoch, also at 0.
/// </summary>
internal class InsertFencedProjectionProgress: IStorageOperation, AssertsOnCallback, NoDataReturnedCall,
    IAssertsRecordsAffected
{
    private readonly EventGraph _events;
    private readonly EventRange _range;

    public InsertFencedProjectionProgress(EventGraph events, EventRange range)
    {
        _events = events;
        _range = range;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        // A row at 0 without an epoch only carries a failure from before the first commit (marten#6127)
        var parameters = builder.AppendWithParameters(
            $"""
             insert into {_events.ProgressionTable} as stored (name, last_seq_id) values (?, ?)
             on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = transaction_timestamp(),
             agent_status = null, pause_reason = null, failure_category = null, failure_event_sequence = null, failure_event_type = null, failure_event_tenant_id = null
             where stored.last_seq_id = 0 and stored.side_effect_epoch is null
             """);
        parameters[0].Value = _range.ShardName.Identity;
        parameters[0].NpgsqlDbType = NpgsqlDbType.Varchar;
        parameters[1].Value = _range.SequenceCeiling;
        parameters[1].NpgsqlDbType = NpgsqlDbType.Bigint;
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    public Exception? DetectRecordsAffectedProblem(int recordsAffected)
        => recordsAffected == 0
            ? new ProgressionProgressOutOfOrderException(_range.ShardName.Identity, _range.SequenceFloor,
                _range.SequenceCeiling)
            : null;

    public OperationRole Role() => OperationRole.Events;
}
