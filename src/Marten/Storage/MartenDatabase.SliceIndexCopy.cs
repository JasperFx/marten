#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Storage;

public partial class MartenDatabase
{
    public bool SupportsCopyingSliceIndex => true;

    /// <summary>
    /// jasperfx#1571: copy the next rows of an older projection version's <c>mt_slice_index_*</c> table into this
    /// version's.
    /// </summary>
    /// <remarks>
    /// One statement, so the old version's grouping mark, the end of the batch and the rows are read from one snapshot,
    /// and an event's rows are copied together. The older version isn't registered in this store any more, so its table
    /// may be gone.
    /// </remarks>
    public async Task<long?> CopySliceIndexAsync(SliceIndexCopyRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Limit);

        var schema = Options.EventGraph.DatabaseSchemaName;
        var from = $"{schema}.{SliceIndexTable.NameFor(request.ProjectionName, request.FromVersion)}";
        var to = $"{schema}.{SliceIndexTable.NameFor(request.ProjectionName, request.ToVersion)}";
        var rows = $"from {from} as i where i.seq_id > :after and i.seq_id <= " + "{0}" +
                   (request.TenantId == null ? "" : " and i.tenant_id = :row_tenant");

        long? through = null;
        await executeParkedAsync(async conn =>
        {
            await using (var exists = conn.CreateCommand("select to_regclass(:table) is not null")
                             .With("table", from, NpgsqlDbType.Text))
            {
                if (await exists.ExecuteScalarAsync(token).ConfigureAwait(false) is not true) return;
            }

            await using var command = conn.CreateCommand(
                $"with grouping_mark as materialized (select 1 from {markTable} where name = :name and tenant_id = :tenant_id and mark = :grouping), " +
                "batch as materialized (select coalesce((select i.seq_id " +
                string.Format(CultureInfo.InvariantCulture, rows, ":ceiling") +
                " order by i.seq_id offset :skip limit 1), :ceiling) as last_seq from grouping_mark), " +
                $"copied as (insert into {to} (tenant_id, identity, seq_id) select i.tenant_id, i.identity, i.seq_id " +
                string.Format(CultureInfo.InvariantCulture, rows, "(select last_seq from batch)") +
                " on conflict do nothing) select last_seq from batch");

            // The tenant of the mark, and of the rows. A shard for every tenant has a mark of its own for that.
            bindMarkKey(command, SliceIndexMarks.GroupingKeyFor(request.ProjectionName, request.FromVersion),
                markTenant(request.TenantId));
            command.Parameters.AddWithValue("grouping", NpgsqlDbType.Bigint, request.Grouping);
            command.Parameters.AddWithValue("after", NpgsqlDbType.Bigint, request.AfterSequence);
            command.Parameters.AddWithValue("ceiling", NpgsqlDbType.Bigint, request.Ceiling);
            command.Parameters.AddWithValue("skip", NpgsqlDbType.Bigint, (long)request.Limit - 1);
            if (request.TenantId != null)
            {
                command.Parameters.AddWithValue("row_tenant", NpgsqlDbType.Varchar, request.TenantId);
            }

            var result = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            through = result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }, token).ConfigureAwait(false);

        return through;
    }
}
