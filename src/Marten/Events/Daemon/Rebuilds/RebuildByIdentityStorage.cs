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
/// A plan belongs to one shard. Its row is keyed by the shard's identity, tenant included, as
/// <c>mt_event_progression.name</c> is, and by the shard's tenant, or the empty string for a store-global shard.
/// </para>
/// <para>
/// The queue holds the identities still to do, and nothing else: a row is deleted in the transaction that writes
/// its document. Its <c>tenant_id</c> is the tenant of the identity's document. Under conjoined tenancy that
/// puts every tenant's identities in the one queue of the store-global plan.
/// </para>
/// <para>
/// The queue is read in the order of its primary key, (tenant, ordinal). The ordinal numbers the identities of
/// a plan by their latest event, newest first, so within a tenant the most recently changed identity comes
/// first. Across the tenants of a conjoined store the queue is worked through tenant by tenant: the key that
/// shipped in 10.0 has no index that could serve another order without sorting what is left for every page.
/// </para>
/// </remarks>
internal static class RebuildByIdentityStorage
{
    public const string Pending = "pending";

    private const string PlanColumns = "ceiling, total, completed, failed, status, started_at, last_page_at";

    public static string PlanTable(EventGraph events) => $"{events.DatabaseSchemaName}.{RebuildPlanTable.Name}";

    public static string QueueTable(EventGraph events) => $"{events.DatabaseSchemaName}.{RebuildQueueTable.Name}";

    /// <summary>The <c>shard_name</c> of a shard's plan and of its queue rows.</summary>
    public static string ShardKeyFor(ShardName shard) => shard.Identity;

    /// <summary>The <c>tenant_id</c> of a shard's plan row.</summary>
    public static string PlanTenantFor(ShardName shard) => shard.TenantId ?? RebuildPlanTable.GlobalTenant;

    public static string TextOf(RebuildByIdentityState state) => state.ToString().ToLowerInvariant();

    public static NpgsqlCommand PlanCommand(EventGraph events, ShardName shard, string sql)
    {
        var command = new NpgsqlCommand(sql.Replace("{plan}", PlanTable(events)).Replace("{queue}", QueueTable(events)));
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar, ShardKeyFor(shard));
        if (sql.Contains(":tenant"))
        {
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, PlanTenantFor(shard));
        }

        return command;
    }

    /// <summary>The stored plan of a shard, or null. One read by primary key.</summary>
    public static async Task<RebuildByIdentityStatus?> ReadStatusAsync(EventGraph events, NpgsqlConnection conn,
        NpgsqlTransaction? tx, ShardName shard, bool forUpdate, CancellationToken token)
    {
        await using var command = PlanCommand(events, shard,
            $"select {PlanColumns} from {{plan}} where shard_name = :shard and tenant_id = :tenant" +
            (forUpdate ? " for update" : ""));
        command.Connection = conn;
        command.Transaction = tx;

        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;

        return await ReadStatusRowAsync(reader, shard, token).ConfigureAwait(false);
    }

    /// <summary>Reads <see cref="PlanColumns" />, from the reader's first column on.</summary>
    public static async Task<RebuildByIdentityStatus> ReadStatusRowAsync(DbDataReader reader, ShardName shard,
        CancellationToken token)
    {
        var state = Enum.Parse<RebuildByIdentityState>(reader.GetString(4), true);
        var lastPageAt = await reader.IsDBNullAsync(6, token).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(6, token).ConfigureAwait(false);

        // mt_rebuild_plan has no column for the number of events applied, so that stays unknown
        return new RebuildByIdentityStatus(shard, state, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), await reader.GetFieldValueAsync<DateTimeOffset>(5, token).ConfigureAwait(false),
            lastPageAt);
    }

    public const string ReturningPlan = " returning " + PlanColumns;
}

/// <summary>
/// marten#6518: takes the identities of one page off the queue and adds them to the plan's counts, in the projection
/// batch that writes their documents. The batch fails when one of them is no longer pending, or when the stored plan
/// is no longer this plan and being rebuilt.
/// </summary>
/// <remarks>
/// The first keeps two runners from both writing a page. The second is for a runner that still holds a page of a
/// plan somebody replaced: a new plan numbers its queue from 1 again, so the old page's ordinals are pending in it.
/// A plan is told from its successor by the ceiling and the start time it was stored with.
/// </remarks>
internal sealed class CompleteRebuildIdentitiesOperation: IStorageOperation
{
    private readonly EventGraph _events;
    private readonly ShardName _shard;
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
        _ceiling = plan.Ceiling;
        _startedAt = plan.Status.StartedAt.ToUniversalTime();
        _tenants = outcomes.Select(x => x.Ticket.TenantId).ToArray();
        _ordinals = outcomes.Select(x => x.Ticket.Ordinal).ToArray();
        _completed = outcomes.Count(x => !x.Parked);
        _failed = outcomes.Count(x => x.Parked);
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        builder.Append($"with done as (delete from {RebuildByIdentityStorage.QueueTable(_events)} as q using unnest(");
        builder.AppendParameter(_tenants).NpgsqlDbType = NpgsqlDbType.Varchar | NpgsqlDbType.Array;
        builder.Append(", ");
        builder.AppendParameter(_ordinals).NpgsqlDbType = NpgsqlDbType.Bigint | NpgsqlDbType.Array;
        builder.Append(") as p(tenant_id, ordinal) where q.shard_name = ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(_shard), NpgsqlDbType.Varchar);
        builder.Append(
            $" and q.tenant_id = p.tenant_id and q.ordinal = p.ordinal and q.status = '{RebuildByIdentityStorage.Pending}' returning 1), ");

        builder.Append($"plan as (update {RebuildByIdentityStorage.PlanTable(_events)} set completed = completed + ");
        builder.AppendParameter(_completed, NpgsqlDbType.Bigint);
        builder.Append(", failed = failed + ");
        builder.AppendParameter(_failed, NpgsqlDbType.Bigint);
        builder.Append(", last_page_at = transaction_timestamp() where shard_name = ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(_shard), NpgsqlDbType.Varchar);
        builder.Append(" and tenant_id = ");
        builder.AppendParameter(RebuildByIdentityStorage.PlanTenantFor(_shard), NpgsqlDbType.Varchar);
        builder.Append(" and ceiling = ");
        builder.AppendParameter(_ceiling, NpgsqlDbType.Bigint);
        builder.Append(" and started_at = ");
        builder.AppendParameter(_startedAt, NpgsqlDbType.TimestampTz);
        builder.Append(
            $" and status = '{RebuildByIdentityStorage.TextOf(RebuildByIdentityState.Rebuilding)}' returning 1) ");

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
                $"The rebuild by identity of '{_shard.Identity}' that started at {_startedAt:O} with ceiling {_ceiling} is no longer in progress, so a page of it can't be committed. It was completed, abandoned or started over by another runner."));
        }
        else if (done != _ordinals.Length)
        {
            exceptions.Add(new InvalidOperationException(
                $"{_ordinals.Length - done} of the {_ordinals.Length} identities in a page of the rebuild of '{_shard.Identity}' are no longer pending. Another runner finished them."));
        }
    }

    // Like a progression write: nothing in a document table, so it leaves a rebuild's bulk copy alone
    public OperationRole Role() => OperationRole.Events;
}
