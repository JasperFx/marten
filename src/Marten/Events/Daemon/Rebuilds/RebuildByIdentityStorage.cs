#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Marten.Internal;
using Marten.Internal.Operations;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Rebuilds;

/// <summary>
/// marten#6518 / jasperfx#1321: how a rebuild by identity is kept in <see cref="RebuildPlanTable" /> and
/// <see cref="RebuildQueueTable" />.
/// </summary>
/// <remarks>
/// <para>
/// A rebuild of a shard is one plan per tenant. A plan's row is keyed by the shard's identity, tenant included, as
/// <c>mt_event_progression.name</c> is, and by the tenant whose identities it queues. Its queue rows have the same
/// two values, so a plan and its queue are one key prefix, (shard_name, tenant_id).
/// </para>
/// <para>
/// The tenant of a plan is the <c>tenant_id</c> of the events its identities were found in. Under conjoined
/// tenancy that is one plan for each tenant that has an identity to rebuild. Everywhere else it is a single plan:
/// the default tenant's in a store with one tenant, the shard's own tenant under per-tenant partitioning. A rebuild
/// with nothing to do still has one plan, with an empty queue.
/// </para>
/// <para>
/// The queue holds the identities still to do, and nothing else: a row is deleted in the transaction that writes
/// its document. Each plan numbers its queue from 1 by its identities' latest event, newest first, and the queue is
/// read in that order, which is the order of its primary key.
/// </para>
/// </remarks>
internal static class RebuildByIdentityStorage
{
    public const string Pending = "pending";

    private const string PlanColumns =
        "tenant_id, ceiling, total, completed, failed, status, started_at, last_page_at";

    public static readonly string Seeding = TextOf(RebuildByIdentityState.Seeding);
    public static readonly string Rebuilding = TextOf(RebuildByIdentityState.Rebuilding);
    public static readonly string Completed = TextOf(RebuildByIdentityState.Completed);
    public static readonly string Abandoned = TextOf(RebuildByIdentityState.Abandoned);

    public static string PlanTable(EventGraph events) => $"{events.DatabaseSchemaName}.{RebuildPlanTable.Name}";

    public static string QueueTable(EventGraph events) => $"{events.DatabaseSchemaName}.{RebuildQueueTable.Name}";

    /// <summary>The <c>shard_name</c> of a shard's plans and of their queue rows.</summary>
    public static string ShardKeyFor(ShardName shard) => shard.Identity;

    public static string TextOf(RebuildByIdentityState state) => state.ToString().ToLowerInvariant();

    /// <summary>
    /// A command over the two tables, with <c>{plan}</c> and <c>{queue}</c> for their names and <c>:shard</c> for
    /// the shard's key.
    /// </summary>
    public static NpgsqlCommand ShardCommand(EventGraph events, ShardName shard, string sql)
    {
        var command = new NpgsqlCommand(sql.Replace("{plan}", PlanTable(events)).Replace("{queue}", QueueTable(events)));
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar, ShardKeyFor(shard));
        return command;
    }

    /// <summary>Every plan of a shard, by tenant. One range of the primary key.</summary>
    public static async Task<List<RebuildByIdentityStatus>> ReadPlansAsync(EventGraph events, NpgsqlConnection conn,
        NpgsqlTransaction? tx, ShardName shard, bool forUpdate, CancellationToken token)
    {
        await using var command = ShardCommand(events, shard,
            $"select {PlanColumns} from {{plan}} where shard_name = :shard order by tenant_id" +
            (forUpdate ? " for update" : ""));
        command.Connection = conn;
        command.Transaction = tx;

        var plans = new List<RebuildByIdentityStatus>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            plans.Add(await ReadPlanRowAsync(reader, shard, token).ConfigureAwait(false));
        }

        return plans;
    }

    /// <summary>Reads <see cref="PlanColumns" />, from the reader's first column on.</summary>
    public static async Task<RebuildByIdentityStatus> ReadPlanRowAsync(DbDataReader reader, ShardName shard,
        CancellationToken token)
    {
        var state = Enum.Parse<RebuildByIdentityState>(reader.GetString(5), true);
        var lastPageAt = await reader.IsDBNullAsync(7, token).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false);

        // mt_rebuild_plan has no column for the number of events applied, so that stays unknown
        return new RebuildByIdentityStatus(shard, state, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), await reader.GetFieldValueAsync<DateTimeOffset>(6, token).ConfigureAwait(false),
            lastPageAt) { TenantId = reader.GetString(0) };
    }

    /// <summary>
    /// jasperfx#1569: every shard whose plans are not all completed, each as one status by the rules of
    /// <see cref="RebuildByIdentityStatus.RollUp" />. One aggregate over the whole table, for a monitoring tool.
    /// </summary>
    public static async Task<IReadOnlyList<RebuildByIdentityStatus>> ReadUnfinishedAsync(EventGraph events,
        NpgsqlConnection conn, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "select shard_name, count(*), min(tenant_id), max(ceiling), sum(total)::bigint, sum(completed)::bigint, sum(failed)::bigint, min(started_at), max(last_page_at), " +
            $"bool_or(status = '{Seeding}'), bool_or(status = '{Abandoned}') " +
            $"from {PlanTable(events)} group by shard_name having not bool_and(status = '{Completed}') order by shard_name",
            conn);

        var unfinished = new List<RebuildByIdentityStatus>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            // A key that isn't a shard name was written by something else
            if (!ShardName.TryParse(reader.GetString(0), out var shard)) continue;

            var plans = reader.GetInt64(1);
            var state = reader.GetBoolean(9) ? RebuildByIdentityState.Seeding
                : reader.GetBoolean(10) ? RebuildByIdentityState.Abandoned
                : RebuildByIdentityState.Rebuilding;
            var lastPageAt = await reader.IsDBNullAsync(8, token).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(8, token).ConfigureAwait(false);

            unfinished.Add(new RebuildByIdentityStatus(shard!, state, reader.GetInt64(3), reader.GetInt64(4),
                reader.GetInt64(5), reader.GetInt64(6),
                await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false), lastPageAt)
            {
                TenantId = plans == 1 ? reader.GetString(2) : null,
                Plans = (int)plans
            });
        }

        return unfinished;
    }

    /// <summary>
    /// The plans of a shard as one status, by the rules of <see cref="RebuildByIdentityStatus.RollUp" />, computed
    /// by one aggregate over the shard's plan rows. The daemon reads it before every start of a shard.
    /// </summary>
    public static async Task<RebuildByIdentityStatus?> ReadRollUpAsync(EventGraph events, NpgsqlConnection conn,
        ShardName shard, CancellationToken token)
    {
        await using var command = ShardCommand(events, shard,
            "select count(*), min(tenant_id), max(ceiling), sum(total)::bigint, sum(completed)::bigint, sum(failed)::bigint, min(started_at), max(last_page_at), " +
            $"bool_or(status = '{Seeding}'), bool_or(status = '{Abandoned}'), bool_and(status = '{Completed}') " +
            "from {plan} where shard_name = :shard");
        command.Connection = conn;

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;

        var plans = reader.GetInt64(0);
        if (plans == 0) return null;

        var state = reader.GetBoolean(8) ? RebuildByIdentityState.Seeding
            : reader.GetBoolean(9) ? RebuildByIdentityState.Abandoned
            : reader.GetBoolean(10) ? RebuildByIdentityState.Completed
            : RebuildByIdentityState.Rebuilding;

        var lastPageAt = await reader.IsDBNullAsync(7, token).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false);

        return new RebuildByIdentityStatus(shard, state, reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
            reader.GetInt64(5), await reader.GetFieldValueAsync<DateTimeOffset>(6, token).ConfigureAwait(false),
            lastPageAt)
        {
            // One plan is that plan, with its tenant. Several are nobody's.
            TenantId = plans == 1 ? reader.GetString(1) : null,
            Plans = (int)plans
        };
    }
}

/// <summary>
/// marten#6518: takes the identities of one page off the queue of their tenant's plan and adds them to the plan's
/// counts, in the projection batch that writes their documents. The batch fails when one of them is no longer
/// pending in that plan, or when the stored plan is no longer this plan and being rebuilt.
/// </summary>
/// <remarks>
/// The first keeps two runners from both writing a page, and refuses a ticket of another tenant, whose ordinal
/// stands for another identity in this plan's queue. The second is for a runner that still holds a page of a plan
/// somebody replaced: a new plan numbers its queue from 1 again, so the old page's ordinals are pending in it. A
/// plan is told from its successor by the ceiling and the start time it was stored with.
/// </remarks>
internal sealed class CompleteRebuildIdentitiesOperation: IStorageOperation
{
    private readonly EventGraph _events;
    private readonly ShardName _shard;
    private readonly string _tenantId;
    private readonly long _ceiling;
    private readonly DateTimeOffset _startedAt;
    private readonly string[] _tenants;
    private readonly long[] _ordinals;
    private readonly long _completed;
    private readonly long _failed;

    public CompleteRebuildIdentitiesOperation(EventGraph events, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes)
    {
        _events = events;
        _shard = plan.Shard;
        _tenantId = plan.TenantId;
        _ceiling = plan.Ceiling;
        _startedAt = plan.Status.StartedAt.ToUniversalTime();
        _tenants = outcomes.Select(x => x.Ticket.TenantId).ToArray();
        _ordinals = outcomes.Select(x => x.Ticket.Ordinal).ToArray();
        _completed = outcomes.Count(x => !x.Parked);
        _failed = outcomes.Count(x => x.Parked);
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        // Each ticket by its own tenant and ordinal, and only within this plan's queue
        builder.Append($"with done as (delete from {RebuildByIdentityStorage.QueueTable(_events)} as q using unnest(");
        builder.AppendParameter(_tenants).NpgsqlDbType = NpgsqlDbType.Varchar | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_ordinals).NpgsqlDbType = NpgsqlDbType.Bigint | NpgsqlDbType.Array;
        builder.Append(") as p(tenant_id, ordinal) where q.shard_name = ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(_shard), NpgsqlDbType.Varchar);
        builder.Append(" and q.tenant_id = ");
        builder.AppendParameter(_tenantId, NpgsqlDbType.Varchar);
        builder.Append(
            $" and q.tenant_id = p.tenant_id and q.ordinal = p.ordinal and q.status = '{RebuildByIdentityStorage.Pending}' returning 1), ");

        builder.Append($"plan as (update {RebuildByIdentityStorage.PlanTable(_events)} set completed = completed + ");
        builder.AppendParameter(_completed, NpgsqlDbType.Bigint);
        builder.Append(", failed = failed + ");
        builder.AppendParameter(_failed, NpgsqlDbType.Bigint);
        builder.Append(", last_page_at = transaction_timestamp() where shard_name = ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(_shard), NpgsqlDbType.Varchar);
        builder.Append(" and tenant_id = ");
        builder.AppendParameter(_tenantId, NpgsqlDbType.Varchar);
        builder.Append(" and ceiling = ");
        builder.AppendParameter(_ceiling, NpgsqlDbType.Bigint);
        builder.Append(" and started_at = ");
        builder.AppendParameter(_startedAt, NpgsqlDbType.TimestampTz);
        builder.Append($" and status = '{RebuildByIdentityStorage.Rebuilding}' returning 1) ");

        builder.Append("select (select count(*) from done), (select count(*) from plan)");
    }

    public Type DocumentType => typeof(IEvent);

    public async Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            exceptions.Add(new InvalidOperationException(
                $"The rebuild by identity of '{_shard.Identity}' could not complete a page of its queue."));
            return;
        }

        var done = await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(false);
        var plans = await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false);

        if (plans != 1)
        {
            exceptions.Add(new InvalidOperationException(
                $"The rebuild by identity of '{_shard.Identity}' for tenant '{_tenantId}' that started at {_startedAt:O} with ceiling {_ceiling} is no longer in progress, so a page of it can't be committed. It was completed, abandoned or started over by another runner."));
        }
        else if (done != _ordinals.Length)
        {
            exceptions.Add(new InvalidOperationException(
                $"{_ordinals.Length - done} of the {_ordinals.Length} identities in a page of the rebuild of '{_shard.Identity}' are no longer pending in the plan of tenant '{_tenantId}'. Another runner finished them, or they are another tenant's."));
        }
    }

    // Like a progression write: nothing in a document table, so it leaves a rebuild's bulk copy alone
    public OperationRole Role() => OperationRole.Events;
}

/// <summary>
/// jasperfx#1573: what became of a page's documents, for the later stages of a composite, in the batch that writes them.
/// <see cref="CompleteRebuildIdentitiesOperation" /> is in the same batch and fails it for a plan that was replaced.
/// </summary>
internal sealed class WriteRebuildOutputsOperation: IStorageOperation, NoDataReturnedCall
{
    private readonly EventGraph _events;
    private readonly string _shard;
    private readonly RebuildOutput[] _outputs;

    public WriteRebuildOutputsOperation(EventGraph events, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildOutput> outputs)
    {
        _events = events;
        _shard = RebuildByIdentityStorage.ShardKeyFor(plan.Shard);
        _outputs = outputs.ToArray();
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append(
            $"insert into {_events.DatabaseSchemaName}.{RebuildOutputTable.Name} (shard_name, tenant_id, identity, position, deleted, deleted_before) select ");
        builder.AppendParameter(_shard, NpgsqlDbType.Varchar);
        builder.Append(", x.* from unnest(");
        builder.AppendParameter(_outputs.Select(x => x.TenantId).ToArray()).NpgsqlDbType =
            NpgsqlDbType.Varchar | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_outputs.Select(x => x.Identity).ToArray()).NpgsqlDbType =
            NpgsqlDbType.Varchar | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_outputs.Select(x => x.Position).ToArray()).NpgsqlDbType =
            NpgsqlDbType.Bigint | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_outputs.Select(x => x.Deleted).ToArray()).NpgsqlDbType =
            NpgsqlDbType.Boolean | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_outputs.Select(x => x.DeletedBefore ?? RebuildOutputTable.NeverDeleted).ToArray())
            .NpgsqlDbType = NpgsqlDbType.Bigint | NpgsqlDbType.Array;
        builder.Append(
            ") as x on conflict (shard_name, tenant_id, identity) do update set position = excluded.position, deleted = excluded.deleted, deleted_before = excluded.deleted_before");
    }

    public Type DocumentType => typeof(IEvent);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;

    // Nothing in a document table, so it leaves a rebuild's bulk copy alone
    public OperationRole Role() => OperationRole.Events;
}
