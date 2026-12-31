#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten.Schema;
using Marten.Storage;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Weasel.Postgresql.Tables.Partitioning;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: creates and drops the tables of a copy. The tables come from Marten's own DDL, so a copy has what this
///     version of the application is configured with. The partitions come from the live tables, whatever created those.
/// </summary>
internal sealed class CopyTableBuilder
{
    private const string AlreadyThere = PostgresErrorCodes.DuplicateTable;
    private readonly StoreOptions _options;
    private readonly IReadOnlyList<SwitchoverTable> _tables;

    public CopyTableBuilder(StoreOptions options, IReadOnlyList<SwitchoverTable> tables)
    {
        _options = options;
        _tables = tables;
    }

    /// <summary>
    ///     The schemas and the empty tables, without partitions, as one script. A concurrent index is built in place: the
    ///     table is empty, and the script runs in a transaction.
    /// </summary>
    public string CreationScript(IReadOnlyList<DocumentMapping> mappings)
    {
        var migrator = _options.Advanced.Migrator;
        using var writer = new StringWriter();
        foreach (var schema in _tables.SelectMany(x => new[] { x.Shadow, x.Retired }).Distinct())
        {
            // CREATE SCHEMA IF NOT EXISTS wants the right to create schemas even when there is nothing to do
            writer.WriteLine($"do $schema$ begin if not exists (select 1 from pg_catalog.pg_namespace where nspname = {Sql.Literal(schema)}) then create schema {Sql.Name(schema)}; end if; end $schema$;");
        }

        foreach (var mapping in mappings)
        {
            var table = new DocumentTable(mapping);
            var linked = mapping.ReferencedTypes().Select(x => _options.Storage.MappingForStorageTable(x).Schema.Table);
            table.PostProcess(linked.Append(table).ToArray<ISchemaObject>());

            var indexes = table.Indexes.ToArray();
            table.Indexes.Clear();
            if (table.Partitioning != null) table.Partitioning = new WithoutPartitions(table.Partitioning);

            table.WriteCreateStatement(migrator, writer);
            writer.WriteLine();
            foreach (var index in indexes) writer.WriteLine(index.ToCreateSql(table, concurrently: false));
            foreach (var other in mapping.Schema.Objects.Where(x => x is not DocumentTable)) other.WriteCreateStatement(migrator, writer);
        }

        return writer.ToString();
    }

    /// <summary>
    ///     Gives the tables in <paramref name="place" /> every partition the live ones have and they don't. A tenant that is
    ///     added while a copy exists gets its partition on the live table only. Each is a statement of its own, so this can
    ///     run on several nodes at once, and holds few locks however many there are. A partition that several tenants share
    ///     gets the list that the live one has now.
    /// </summary>
    /// <returns>How many were created.</returns>
    public async Task<int> AddMissingPartitionsAsync(NpgsqlConnection connection, TablePlace place, CancellationToken token)
    {
        var catalog = new TableCatalog(connection, null, token);
        var live = await catalog.MembersAsync(_tables, TablePlace.Live).ConfigureAwait(false);
        var there = (await catalog.MembersAsync(_tables, place).ConfigureAwait(false)).ToDictionary(x => (x.Table, x.Name));
        var created = 0;

        foreach (var partition in live.Where(x => !x.IsRoot && !there.ContainsKey((x.Table, x.Name))))
        {
            // Without its parent there is no copy of this table at all, which is for the checks to say
            if (!there.TryGetValue((partition.Table, partition.Parent), out var parent)) continue;

            var schema = _tables.First(x => x.Name == partition.Table).SchemaOf(place);
            var options = await catalog.ScalarAsync<string>("select pg_catalog.array_to_string(reloptions, ', ') from pg_catalog.pg_class where oid = $1", partition.Oid).ConfigureAwait(false);
            try
            {
                await catalog.ExecuteAsync(
                    $"create table {Sql.Name(schema, partition.Name)} partition of {parent.QualifiedName} {partition.Bound}"
                    + (partition.PartitionedBy.Length > 0 ? $" partition by {partition.PartitionedBy}" : string.Empty)
                    + (string.IsNullOrEmpty(options) ? string.Empty : $" with ({options})")).ConfigureAwait(false);
                created++;
            }
            catch (PostgresException e) when (e.SqlState is AlreadyThere or PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.InvalidObjectDefinition)
            {
                // Another node was faster. If it is something else that is in the way, the checks find the difference
            }

            there[(partition.Table, partition.Name)] = partition with { Schema = schema };
        }

        foreach (var partition in live.Where(x => !x.IsRoot))
        {
            if (!there.TryGetValue((partition.Table, partition.Name), out var other) || other.Bound == partition.Bound) continue;
            if (!there.TryGetValue((partition.Table, partition.Parent), out var parent)) continue;

            try
            {
                // One statement, so one transaction
                await catalog.ExecuteAsync(
                    $"do $bound$ begin alter table {parent.QualifiedName} detach partition {other.QualifiedName}; " +
                    $"alter table {parent.QualifiedName} attach partition {other.QualifiedName} {partition.Bound}; end $bound$").ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidObjectDefinition)
            {
                // It has rows that no longer belong there, or another node was faster. The checks find what is left
            }
        }

        return created;
    }

    /// <summary>
    ///     Drops the tables in <paramref name="place" />, one partition after the other, so that thousands of them don't have
    ///     to fit into PostgreSQL's lock table. Repeatable: a table that is gone is not in the catalog any more.
    /// </summary>
    /// <remarks>
    ///     It goes by what is attached to the table and never by schema. Before the partitions have followed a switch, the
    ///     schema of the copy holds partitions of the live table.
    /// </remarks>
    public async Task DropAsync(NpgsqlConnection connection, TablePlace place, SwitchoverSettings options, CancellationToken token)
    {
        if (place == TablePlace.Live) throw new ArgumentOutOfRangeException(nameof(place), place, "The live tables are never dropped.");

        var catalog = new TableCatalog(connection, null, token);
        var members = await catalog.MembersAsync(_tables, place).ConfigureAwait(false);
        var (order, circular) = await referencingFirstAsync(catalog, members).ConfigureAwait(false);

        // PostgreSQL drops no partition of a table that a foreign key refers to. Without a circle the table with the key is
        // gone by then. With one the key has to go first, which locks every partition of both tables at once
        foreach (var (table, key) in circular)
        {
            await executeBrieflyAsync(catalog, $"alter table {table.QualifiedName} drop constraint if exists {Sql.Name(key)}", options, token).ConfigureAwait(false);
        }

        // And of each table the leaves first
        foreach (var member in order.SelectMany(root => Enumerable.Reverse(members).Where(x => x.Table == root.Table)))
        {
            await executeBrieflyAsync(catalog, $"drop table if exists {member.QualifiedName}", options, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Drops every partition in <paramref name="place" /> that the live table no longer has. Only right after the
    ///     partitions of a tenant were removed: at any other time it is for a person to say why one side has more.
    /// </summary>
    public async Task DropPartitionsThatLiveHasNotAsync(NpgsqlConnection connection, TablePlace place, SwitchoverSettings options, CancellationToken token)
    {
        if (place == TablePlace.Live) throw new ArgumentOutOfRangeException(nameof(place), place, "The live tables are never dropped.");

        var catalog = new TableCatalog(connection, null, token);
        var live = (await catalog.MembersAsync(_tables, TablePlace.Live).ConfigureAwait(false)).Select(x => (x.Table, x.Name)).ToHashSet();
        var members = await catalog.MembersAsync(_tables, place).ConfigureAwait(false);
        var (order, circular) = await referencingFirstAsync(catalog, members).ConfigureAwait(false);

        // A table that is no longer live at all, after a renaming, keeps what it has
        var leaving = order.SelectMany(root => Enumerable.Reverse(members).Where(x => x.Table == root.Table))
            .Where(x => !x.IsRoot && live.Any(l => l.Table == x.Table) && !live.Contains((x.Table, x.Name))).ToList();

        // No partition can be detached while rows of another table refer to its rows. In a circle there is always one, so
        // there the rows go first, in one statement, because PostgreSQL checks the keys at its end
        var inCircle = leaving.Where(x => x.PartitionedBy.Length == 0 && circular.Any(c => c.Table.Table == x.Table)).ToList();
        if (inCircle.Count > 0)
        {
            await executeBrieflyAsync(catalog,
                $"with {string.Join(", ", inCircle.Select((x, i) => $"gone{i} as (delete from {x.QualifiedName})"))} select 1", options, token).ConfigureAwait(false);
        }

        foreach (var member in leaving)
        {
            // Detached before it is dropped, because the foreign keys to its table stay
            var parent = members.First(x => x.Table == member.Table && x.Name == member.Parent);
            await executeBrieflyAsync(catalog,
                $"do $drop$ begin if pg_catalog.to_regclass({Sql.Literal(member.QualifiedName)}) is not null then " +
                $"alter table {parent.QualifiedName} detach partition {member.QualifiedName}; drop table {member.QualifiedName}; end if; end $drop$", options, token).ConfigureAwait(false);
        }
    }

    // The tables of the copy, one with a foreign key before the one it refers to, and the keys that make this impossible
    private static async Task<(IReadOnlyList<TableMember> Order, IReadOnlyList<(TableMember Table, string Key)> Circular)> referencingFirstAsync(
        TableCatalog catalog, IReadOnlyList<TableMember> members)
    {
        var left = members.Where(x => x.IsRoot).ToList();
        var keys = await catalog.KeysBetweenAsync(TableCatalog.Oids(left)).ConfigureAwait(false);
        var order = new List<TableMember>();
        var circular = new List<(TableMember, string)>();

        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(x => !keys.Any(k => k.To == x.Oid));
            if (next == null)
            {
                circular.AddRange(keys.Select(k => (left.First(x => x.Oid == k.From), k.Name)));
                keys.Clear();
                continue;
            }

            order.Add(next);
            left.Remove(next);
            keys.RemoveAll(k => k.From == next.Oid);
        }

        return (order, circular);
    }

    // Dropping a table with a foreign key takes an exclusive lock on the table it refers to, which can be a live one. So
    // this waits as a switch does: briefly, and again later
    private static async Task executeBrieflyAsync(TableCatalog catalog, string sql, SwitchoverSettings options, CancellationToken token)
    {
        for (var i = 1; ; i++)
        {
            await catalog.ExecuteAsync($"set lock_timeout = {Math.Max(1, (long)options.LockTimeout.TotalMilliseconds)}").ConfigureAwait(false);
            try
            {
                await catalog.ExecuteAsync(sql).ConfigureAwait(false);
                return;
            }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected && i < options.LockAttempts)
            {
                await Task.Delay(options.LockRetryDelay, token).ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // Another node was faster
                return;
            }
            finally
            {
                await catalog.ExecuteAsync("reset lock_timeout").ConfigureAwait(false);
            }
        }
    }

    // The table's PARTITION BY without the partitions, which AddMissingPartitionsAsync() takes from the live table
    private sealed class WithoutPartitions: IPartitionStrategy
    {
        private readonly IPartitionStrategy _inner;
        public WithoutPartitions(IPartitionStrategy inner) => _inner = inner;
        public string[] Columns => _inner.Columns;
        public void WritePartitionBy(TextWriter writer) => _inner.WritePartitionBy(writer);

        public void WriteCreateStatement(TextWriter writer, Table parent)
        {
        }

        public PartitionDelta CreateDelta(Table parent, IPartitionStrategy actual, out IPartition[] missing)
            => _inner.CreateDelta(parent, actual, out missing);

        public IEnumerable<string> PartitionTableNames(Table parent) => [];
    }
}
