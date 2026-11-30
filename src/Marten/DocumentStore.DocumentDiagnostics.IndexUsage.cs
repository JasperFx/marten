#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Documents;
using Npgsql;

namespace Marten;

public partial class DocumentStore
{
    /// <summary>
    /// marten#6208 / jasperfx#1319: every index on a document type's table, from PostgreSQL's cumulative statistics:
    /// <c>pg_stat_all_indexes</c> for scans (and <c>last_idx_scan</c> on PostgreSQL 16 and later), <c>pg_index</c> for
    /// the definition and the unique / primary key flags, <c>pg_relation_size</c> for the size, and
    /// <c>pg_stat_database.stats_reset</c> for the window the counters cover.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An index of a partitioned table (conjoined tenancy partitioned by tenant, or any other document partitioning)
    /// is reported once, by the name of the index on the parent table, with its partitions' counts and sizes summed.
    /// </para>
    /// <para>
    /// PostgreSQL counts index scans but not index writes. <see cref="IndexUsage.WritesSinceWindowStart" /> is the
    /// table's inserts plus its non-HOT updates, which are what add entries to every index; a delete adds none, and a
    /// partial index is maintained only for the rows its predicate matches. The note says so.
    /// </para>
    /// <para>
    /// Reads the default database: indexes belong to the table, and under database-per-tenant every tenant database
    /// has the same ones. Reads only the system catalogs and statistics views, and writes nothing.
    /// </para>
    /// </remarks>
    async Task<DocumentIndexUsage?> IDocumentStoreDiagnostics.DescribeIndexUsageAsync(string documentTypeName,
        CancellationToken token)
    {
        var target = resolveDiagnosticsTarget(documentTypeName);
        if (target == null) return null;

        var schema = target.Mapping.TableName.Schema;
        var table = target.Mapping.TableName.Name;

        await using var conn = Tenancy.Default.Database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        int versionNumber;
        DateTimeOffset? windowStart;
        bool tableExists;

        await using (var header = new NpgsqlCommand(
                         "select current_setting('server_version_num')::int, " +
                         "(select stats_reset from pg_stat_database where datname = current_database()), " +
                         "to_regclass(quote_ident($1) || '.' || quote_ident($2)) is not null", conn))
        {
            header.Parameters.AddWithValue(schema);
            header.Parameters.AddWithValue(table);

            await using var reader = await header.ExecuteReaderAsync(token).ConfigureAwait(false);
            await reader.ReadAsync(token).ConfigureAwait(false);
            versionNumber = reader.GetInt32(0);
            windowStart = await reader.IsDBNullAsync(1, token).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(1, token).ConfigureAwait(false);
            tableExists = reader.GetBoolean(2);
        }

        var engine = $"PostgreSQL {(versionNumber / 10000).ToString(CultureInfo.InvariantCulture)}";

        if (!tableExists)
        {
            return new DocumentIndexUsage(documentTypeName, engine, windowStart,
                $"The table {schema}.{table} does not exist yet, so it has no indexes.", []);
        }

        // PostgreSQL 16 added last_idx_scan
        var hasLastScan = versionNumber >= 160000;
        var lastUsed = hasLastScan
            ? "(select max(s.last_idx_scan) from leaves l join pg_stat_all_indexes s on s.indexrelid = l.leaf where l.root = ix.indexrelid)"
            : "null::timestamptz";

        // pg_partition_tree lists the leaves of a partitioned index or table and nothing for a plain one, which
        // stands for itself
        var sql = $"""
                   with ix as (
                       select x.indexrelid, c.relname as name, pg_get_indexdef(x.indexrelid) as definition,
                              x.indisunique, x.indisprimary
                       from pg_index x
                       join pg_class c on c.oid = x.indexrelid
                       join pg_class t on t.oid = x.indrelid
                       join pg_namespace n on n.oid = t.relnamespace
                       where n.nspname = $1 and t.relname = $2
                   ),
                   leaves as (
                       select ix.indexrelid as root, coalesce(pt.relid, ix.indexrelid) as leaf
                       from ix
                       left join lateral (select relid from pg_partition_tree(ix.indexrelid) where isleaf) pt on true
                   ),
                   tables as (
                       select coalesce(pt.relid, t.oid) as leaf
                       from pg_class t
                       join pg_namespace n on n.oid = t.relnamespace
                       left join lateral (select relid from pg_partition_tree(t.oid) where isleaf) pt on true
                       where n.nspname = $1 and t.relname = $2
                   ),
                   writes as (
                       select sum(s.n_tup_ins + s.n_tup_upd - s.n_tup_hot_upd)::bigint as total
                       from tables tl join pg_stat_all_tables s on s.relid = tl.leaf
                   )
                   select ix.name, ix.definition, ix.indisunique, ix.indisprimary,
                          (select sum(pg_relation_size(l.leaf)) from leaves l where l.root = ix.indexrelid)::bigint,
                          (select sum(s.idx_scan) from leaves l join pg_stat_all_indexes s on s.indexrelid = l.leaf where l.root = ix.indexrelid)::bigint,
                          {lastUsed},
                          (select total from writes)
                   from ix
                   """;

        var indexes = new List<IndexUsage>();

        await using (var command = new NpgsqlCommand(sql, conn))
        {
            command.Parameters.AddWithValue(schema);
            command.Parameters.AddWithValue(table);

            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                indexes.Add(new IndexUsage(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    await nullableAsync<long>(reader, 4, token).ConfigureAwait(false),
                    // A leaf with no statistics row yet has counted nothing, which is 0, not "not counted"
                    await nullableAsync<long>(reader, 5, token).ConfigureAwait(false) ?? 0,
                    await nullableAsync<DateTimeOffset>(reader, 6, token).ConfigureAwait(false),
                    await nullableAsync<long>(reader, 7, token).ConfigureAwait(false) ?? 0));
            }
        }

        var note = "PostgreSQL's statistics are per server: a read replica keeps its own counters. They are flushed " +
                   "by each connection at most once a second, so the latest reads may not be counted yet. Writes are " +
                   "the table's inserts and non-HOT updates, which add an entry to every index (a partial index only " +
                   "for the rows it covers).";

        if (windowStart == null)
        {
            note += " The statistics have never been reset, so the counters run from the database's creation " +
                    "and there is no window start.";
        }

        if (!hasLastScan)
        {
            note += " PostgreSQL before 16 does not record when an index was last used.";
        }

        return new DocumentIndexUsage(documentTypeName, engine, windowStart, note,
            indexes.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray());
    }

    private static async Task<T?> nullableAsync<T>(NpgsqlDataReader reader, int ordinal, CancellationToken token)
        where T : struct
    {
        return await reader.IsDBNullAsync(ordinal, token).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<T>(ordinal, token).ConfigureAwait(false);
    }
}
