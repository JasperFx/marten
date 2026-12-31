#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Rebuilds;

// jasperfx#1573: a composite is rebuilt one stage after the other. What a member made of its documents is kept in
// mt_rebuild_output, and which documents of a later member each of them goes to in mt_rebuild_input.
internal sealed partial class RebuildByIdentitySource
{
    private string outputTable => $"{_events.DatabaseSchemaName}.{RebuildOutputTable.Name}";

    private string inputTable => $"{_events.DatabaseSchemaName}.{RebuildInputTable.Name}";

    public bool KeepsDeletedBefore => true;

    public void EnlistOutputs(IProjectionBatch batch, RebuildByIdentityPlan plan, IReadOnlyList<RebuildOutput> outputs)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(outputs);

        martenBatchOf(batch).WriteRebuildOutputs(plan, outputs);
    }

    public async Task<IReadOnlyList<RebuildOutput>> ReadOutputsAsync(ShardName member, RebuildOutput? after, int count,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(member);

        // A range of the primary key, by the columns' own collation in the filter and in the order
        await using var command = new NpgsqlCommand(
            $"select tenant_id, identity, position, deleted, deleted_before from {outputTable} where shard_name = :shard" +
            (after == null ? "" : " and (tenant_id, identity) > (:tenant, :identity)") +
            " order by tenant_id, identity limit :count");
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar, RebuildByIdentityStorage.ShardKeyFor(member));
        command.Parameters.AddWithValue("count", NpgsqlDbType.Integer, Math.Max(count, 1));
        if (after != null)
        {
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, after.TenantId);
            command.Parameters.AddWithValue("identity", NpgsqlDbType.Varchar, after.Identity);
        }

        var outputs = new List<RebuildOutput>();
        await executeAsync(async conn =>
        {
            command.Connection = conn;
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                outputs.Add(new RebuildOutput(member, reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.GetBoolean(3)) { DeletedBefore = deletedBefore(reader.GetInt64(4), outputTable, member) });
            }
        }, token).ConfigureAwait(false);

        return outputs;
    }

    public Task AddInputsAsync(ShardName reader, IReadOnlyList<RebuildInput> inputs, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) return Task.CompletedTask;

        var command = new NpgsqlCommand(
            $"insert into {inputTable} (shard_name, tenant_id, identity, from_shard, from_tenant_id, from_identity, position, deleted, deleted_before) " +
            "select :shard, x.* from unnest(:tenants, :identities, :shards, :from_tenants, :from_identities, :positions, :deleted, :deleted_before) as x on conflict do nothing");
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar, RebuildByIdentityStorage.ShardKeyFor(reader));
        addTexts("tenants", x => x.TenantId);
        addTexts("identities", x => x.Identity);
        addTexts("shards", x => RebuildByIdentityStorage.ShardKeyFor(x.Output.Member));
        addTexts("from_tenants", x => x.Output.TenantId);
        addTexts("from_identities", x => x.Output.Identity);
        command.Parameters.AddWithValue("positions", NpgsqlDbType.Bigint | NpgsqlDbType.Array,
            inputs.Select(x => x.Output.Position).ToArray());
        command.Parameters.AddWithValue("deleted", NpgsqlDbType.Boolean | NpgsqlDbType.Array,
            inputs.Select(x => x.Output.Deleted).ToArray());
        command.Parameters.AddWithValue("deleted_before", NpgsqlDbType.Bigint | NpgsqlDbType.Array,
            inputs.Select(x => x.Output.DeletedBefore ?? RebuildOutputTable.NeverDeleted).ToArray());

        return executeNonQueryAsync(command, token);

        void addTexts(string name, Func<RebuildInput, string> value)
            => command.Parameters.AddWithValue(name, NpgsqlDbType.Varchar | NpgsqlDbType.Array,
                inputs.Select(value).ToArray());
    }

    public async Task<IReadOnlyList<RebuildInput>> LoadInputsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(page);
        if (page.Count == 0) return [];

        await using var command = new NpgsqlCommand(
            $"select identity, from_shard, from_tenant_id, from_identity, position, deleted, deleted_before from {inputTable} where shard_name = :shard and tenant_id = :tenant and identity = any(:identities)");
        command.Parameters.AddWithValue("shard", NpgsqlDbType.Varchar,
            RebuildByIdentityStorage.ShardKeyFor(plan.Shard));
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, plan.TenantId);
        command.Parameters.AddWithValue("identities", NpgsqlDbType.Varchar | NpgsqlDbType.Array,
            page.Select(x => x.Identity).Distinct().ToArray());

        var members = new Dictionary<string, ShardName>();
        var inputs = new List<RebuildInput>();
        await executeAsync(async conn =>
        {
            command.Connection = conn;
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                inputs.Add(new RebuildInput(plan.TenantId, reader.GetString(0),
                    new RebuildOutput(memberOf(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                        reader.GetInt64(4), reader.GetBoolean(5))
                    {
                        DeletedBefore = deletedBefore(reader.GetInt64(6), inputTable, plan.Shard)
                    }));
            }
        }, token).ConfigureAwait(false);

        return inputs;

        ShardName memberOf(string text)
        {
            if (members.TryGetValue(text, out var known)) return known;

            if (!ShardName.TryParse(text, out var parsed))
            {
                throw new InvalidOperationException($"'{text}' in {inputTable} is not the name of a shard.");
            }

            return members[text] = parsed!;
        }
    }

    // A row from before the column says nothing about an earlier deletion, and the later stage would be wrong without it
    private static long? deletedBefore(long stored, string table, ShardName shard)
        => stored switch
        {
            RebuildOutputTable.NeverDeleted => null,
            RebuildOutputTable.Unknown => throw new InvalidOperationException(
                $"The rebuild of '{shard.Identity}' began with a version of Marten that didn't record in {table} when a document had been deleted before. It can't be resumed, because documents of later stages could be wrong. Start the rebuild of the composite again with RebuildProjectionAsync()."),
            _ => stored
        };

    public Task DeleteInputsAndOutputsAsync(IReadOnlyList<ShardName> outputsOf, IReadOnlyList<ShardName> inputsOf,
        CancellationToken token)
        => inTransactionAsync((conn, tx) => deleteInputsAndOutputsAsync(conn, tx, outputsOf, inputsOf, token), token);

    public Task CompleteCompositeAsync(ShardName composite, IReadOnlyList<IReadOnlyList<RebuildByIdentityPlan>> members,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(composite);
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count == 0 || members.Any(x => x.Count == 0))
        {
            throw new ArgumentException("A composite is rebuilt with at least one plan for each of its members",
                nameof(members));
        }

        return inTransactionAsync(async (conn, tx) =>
        {
            foreach (var plans in members)
            {
                await completePlansAsync(conn, tx, plans, token).ConfigureAwait(false);
                await writeProgressionAsync(conn, tx, plans[0].Shard, plans[0].Ceiling, token).ConfigureAwait(false);
            }

            await writeProgressionAsync(conn, tx, composite, members[0][0].Ceiling, token).ConfigureAwait(false);

            var shards = members.Select(x => x[0].Shard).ToArray();
            await deleteInputsAndOutputsAsync(conn, tx, shards, shards, token).ConfigureAwait(false);
        }, token);
    }

    private async Task deleteInputsAndOutputsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        IReadOnlyList<ShardName> outputsOf, IReadOnlyList<ShardName> inputsOf, CancellationToken token)
    {
        await deleteAsync(outputTable, outputsOf).ConfigureAwait(false);
        await deleteAsync(inputTable, inputsOf).ConfigureAwait(false);

        async Task deleteAsync(string table, IReadOnlyList<ShardName> shards)
        {
            if (shards.Count == 0) return;

            // A store that rebuilds no composite by identity has no such tables, unless one did before
            await using var exists = new NpgsqlCommand("select to_regclass(:table) is not null", conn, tx);
            exists.Parameters.AddWithValue("table", NpgsqlDbType.Text, table);
            if (await exists.ExecuteScalarAsync(token).ConfigureAwait(false) is not true) return;

            await using var command = new NpgsqlCommand($"delete from {table} where shard_name = any(:shards)", conn, tx);
            command.Parameters.AddWithValue("shards", NpgsqlDbType.Varchar | NpgsqlDbType.Array,
                shards.Select(RebuildByIdentityStorage.ShardKeyFor).ToArray());

            // One row for every document of a member
            command.CommandTimeout = 0;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    // The documents of a member that finished documents of earlier stages go to, by the last of those
    private void appendInputSeed(CommandBuilder builder, RebuildByIdentityRequest request)
    {
        builder.Append(
            $"select i.tenant_id, i.identity, max(i.position) as latest from {inputTable} as i where i.shard_name = ");
        builder.AppendParameter(RebuildByIdentityStorage.ShardKeyFor(request.Shard), NpgsqlDbType.Varchar);
        builder.Append(" group by i.tenant_id, i.identity");
    }
}
