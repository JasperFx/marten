#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Switchover;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Services;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Progress;

/// <summary>
///     marten#6005: puts <see cref="ShardLayout.Fence" /> on the progression row of a projection's one shard
///     (<c>Name:All</c>), when the projection runs in slice ranges. Queued with the first position of a range, in the
///     transaction that writes it.
/// </summary>
/// <remarks>
///     A node with the older configuration may still run the projection as one shard in a rolling deployment, also on a
///     version of Marten without ranges. With this row in place it can't insert a first position, so its batch
///     rolls back, and a start finds the position past every event. A row of real progress is left alone, and
///     <see cref="AssertShardLayout" /> then fails the batch. So is the <see cref="ShardLayout.RebuildFence" /> of a
///     rebuild. Written or not, the statement locks the row until the transaction ends, so the first batches of two
///     layouts go one after the other.
/// </remarks>
internal class FenceUnslicedShard: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly ShardName _range;
    private readonly long _fence;
    private readonly long? _generation;

    // marten#6519: generation is what a shard's batch was made for, null for a rewind or the start of a rebuild
    public FenceUnslicedShard(EventGraph events, ShardName range, long fence = ShardLayout.Fence, long? generation = null)
    {
        _events = events;
        _range = range;
        _fence = fence;
        _generation = generation;
    }

    /// <summary>Is this a shard with a range of the streams, whose first position comes with a fence?</summary>
    public static bool IsNeededFor(ShardName shard) => SliceRange.TryParse(shard.ShardKey, out _);

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var fenced = ShardName.Compose(_range.Name, version: _range.Version);
        if (_generation is { } generation)
        {
            ProgressionGuard.NameGeneration(builder, _events, fenced, generation);
        }
        else
        {
            ProgressionGuard.NameAnyone(builder, _events);
        }

        builder.Append($"insert into {_events.ProgressionTable} as p (name, last_seq_id) values (");
        builder.AppendParameter(fenced.Identity, NpgsqlDbType.Varchar);
        builder.Append($", {_fence}) on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = transaction_timestamp() where p.last_seq_id = 0");
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    public OperationRole Role() => OperationRole.Events;
}

/// <summary>
///     marten#6005: fails a batch with a <see cref="ShardCountChangedException" /> when shards of another number of
///     shards have progress for the same projection version, or a running shard's batch while the projection is being
///     rebuilt. The daemon asks before it starts a shard; this is for two layouts that both started when neither had
///     progress, and for a rebuild that began just after the question. Goes after <see cref="FenceUnslicedShard" />, whose row lock
///     makes the first batch of the other layout visible here.
/// </summary>
internal class AssertShardLayout: IStorageOperation
{
    private readonly EventGraph _events;
    private readonly ShardName _range;
    private readonly bool _isRebuild;

    public AssertShardLayout(EventGraph events, ShardName range, bool isRebuild)
    {
        _events = events;
        _range = range;
        _isRebuild = isRebuild;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        var prefix = LayoutSql.PrefixOf(_range.Name, _range.Version);

        builder.Append($"select name, last_seq_id from {_events.ProgressionTable} where last_seq_id > 0 and left(name, char_length(");
        builder.AppendParameter(prefix, NpgsqlDbType.Varchar);
        builder.Append(")) = ");
        builder.AppendParameter(prefix, NpgsqlDbType.Varchar);
    }

    public Type DocumentType => typeof(IEvent);

    public async Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        var positions = new List<ProjectionPosition>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (ShardName.TryParse(await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false), out var name))
            {
                positions.Add(new ProjectionPosition(name!,
                    await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false)));
            }
        }

        if (!_isRebuild && ShardLayout.HasUnfinishedRebuild(_range, positions))
        {
            throw new ShardStartException(_range.Identity,
                "A rebuild of this projection started on another node at the same moment.",
                ShardStartFailureReason.RebuildIncomplete);
        }

        if (ShardLayout.FindOtherWithProgress(_range, positions) is { } other)
        {
            throw new ShardCountChangedException(_range, other);
        }
    }

    public OperationRole Role() => OperationRole.Events;
}

/// <summary>
///     marten#6005: deletes the progression rows of a projection version for every number of shards it can have had, the
///     fence of <see cref="FenceUnslicedShard" /> included. The rows of other versions and of tenants stay.
/// </summary>
internal class DeleteProgressOfEveryShardCount: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly string _projectionName;
    private readonly uint _version;

    public DeleteProgressOfEveryShardCount(EventGraph events, string projectionName, uint version)
    {
        _events = events;
        _projectionName = projectionName;
        _version = version;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        ProgressionGuard.NameAnyone(builder, _events);
        builder.Append($"delete from {_events.ProgressionTable} where ");
        LayoutSql.WhereRowsOf(builder, _projectionName, _version, $"{ShardName.All}|{LayoutSql.Range}");
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    public OperationRole Role() => OperationRole.Events;
}

/// <summary>
///     marten#6005: a rebuild of a projection in one shard starts while the ranges it had before still have rows. They
///     get the <see cref="ShardLayout.RebuildFence" />: a range that still runs somewhere can't commit, and no shard of
///     the projection starts on another node until <see cref="FinishShardLayoutRebuild" /> has removed them.
/// </summary>
internal class FenceFormerRanges: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly string _projectionName;
    private readonly uint _version;

    public FenceFormerRanges(EventGraph events, string projectionName, uint version)
    {
        _events = events;
        _projectionName = projectionName;
        _version = version;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        ProgressionGuard.NameAnyone(builder, _events);
        builder.Append($"update {_events.ProgressionTable} set last_seq_id = {ShardLayout.RebuildFence}, last_updated = transaction_timestamp() where ");
        LayoutSql.WhereRowsOf(builder, _projectionName, _version, LayoutSql.Range);
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    public OperationRole Role() => OperationRole.Events;
}

/// <summary>
///     marten#6005: a rebuild is done, so the projection's shards can start: the fence of its ranges becomes the
///     ordinary one, or the rows of the ranges it had before go.
/// </summary>
internal class FinishShardLayoutRebuild: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly ShardName _shard;

    public FinishShardLayoutRebuild(EventGraph events, ShardName shard)
    {
        _events = events;
        _shard = shard;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        ProgressionGuard.NameAnyone(builder, _events);
        if (FenceUnslicedShard.IsNeededFor(_shard))
        {
            builder.Append($"update {_events.ProgressionTable} set last_seq_id = {ShardLayout.Fence}, last_updated = transaction_timestamp() where last_seq_id = {ShardLayout.RebuildFence} and name = ");
            builder.AppendParameter(ShardName.Compose(_shard.Name, version: _shard.Version).Identity, NpgsqlDbType.Varchar);
            return;
        }

        builder.Append($"delete from {_events.ProgressionTable} where last_seq_id = {ShardLayout.RebuildFence} and ");
        LayoutSql.WhereRowsOf(builder, _shard.Name, _shard.Version, LayoutSql.Range);
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    public OperationRole Role() => OperationRole.Events;
}

internal static class LayoutSql
{
    /// <summary>The shard keys of slice ranges, as a regular expression.</summary>
    public const string Range = "[0-9][0-9][0-9][0-9]-[0-9][0-9][0-9][0-9]";

    /// <summary>What the names of a projection version's shards start with.</summary>
    public static string PrefixOf(string projectionName, uint version)
        => version > 1 ? $"{projectionName}:V{version}:" : $"{projectionName}:";

    /// <summary>The rows of a projection version whose shard key matches, and none with a tenant.</summary>
    public static void WhereRowsOf(ICommandBuilder builder, string projectionName, uint version, string shardKeys)
    {
        var prefix = PrefixOf(projectionName, version);

        builder.Append("left(name, char_length(");
        builder.AppendParameter(prefix, NpgsqlDbType.Varchar);
        builder.Append(")) = ");
        builder.AppendParameter(prefix, NpgsqlDbType.Varchar);
        builder.Append(" and substr(name, char_length(");
        builder.AppendParameter(prefix, NpgsqlDbType.Varchar);
        builder.Append($") + 1) ~ '^({shardKeys})$'");
    }
}
