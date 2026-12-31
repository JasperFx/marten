#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: what has to be true of the tables before one set takes the other's place. Asked before a copy is built,
///     before the live shards pause, and again with the tables locked. It changes nothing.
/// </summary>
/// <remarks>The connection's search path has to be empty, so that PostgreSQL's descriptions name every table in full.</remarks>
internal sealed class SwitchChecks
{
    private readonly IReadOnlyList<SwitchoverTable> _tables;
    private readonly SwitchoverSettings _options;
    private readonly string _eventSchema;

    public SwitchChecks(IReadOnlyList<SwitchoverTable> tables, SwitchoverSettings options, string eventSchema)
    {
        _tables = tables;
        _options = options;
        _eventSchema = eventSchema;
    }

    /// <summary>What stands in the way of moving the live tables out. All of it can be known before a copy exists.</summary>
    /// <param name="goesTo">Where the live tables go: the retired schema forward, the shadow schema when going back.</param>
    public async Task LiveTablesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, TablePlace goesTo,
        SwitchFindings findings, CancellationToken token)
    {
        var catalog = new TableCatalog(connection, transaction, token);
        var members = await catalog.MembersAsync(_tables, TablePlace.Live).ConfigureAwait(false);

        foreach (var table in _tables.Where(x => !members.Any(m => m.IsRoot && m.Table == x.Name && m.Schema == x.Live)))
        {
            findings.Refuse("live-table-missing", $"There is no table {table}. Apply the schema changes of this version first.");
        }

        if (members.Count == 0) return;
        var oids = TableCatalog.Oids(members);

        var following = members.Count(x => !x.IsRoot && x.Schema != tableOf(x).Live);
        if (following > 0)
        {
            findings.Refuse(new SwitchProblem("partitions-to-follow",
                $"{following} partitions still have to follow their table into its schema after an earlier switch.") { Count = following });
        }

        // While partitions are still to follow, the names they will leave are in use on purpose
        if (following == 0)
        {
            var taken = await catalog.NamesTakenAsync(
                members.Select(x => (x.Oid, tableOf(x).SchemaOf(goesTo))).ToList(), []).ConfigureAwait(false);
            if (taken.Count > 0)
            {
                findings.Refuse(goesTo == TablePlace.Retired ? "retired-schema-in-use" : "shadow-schema-in-use",
                    $"These names are in use where the live tables would go: {SwitchFindings.List(taken)}. Drop what an earlier switch or copy left there.");
            }
        }

        foreach (var held in (await catalog.HoldersAsync(oids).ConfigureAwait(false)).GroupBy(x => x.Kind))
        {
            findings.Refuse(held.Key, holderMessage(held.Key, SwitchFindings.List(held.Select(x => x.Description))));
        }

        var keys = await catalog.ReferencingKeysAsync(oids).ConfigureAwait(false);
        foreach (var key in keys.Where(x => x.FromPartitionedTable && connection.PostgreSqlVersion.Major < 18))
        {
            findings.Refuse("foreign-key-of-partitioned-table",
                $"The foreign key {key} comes from a partitioned table. PostgreSQL {connection.PostgreSqlVersion.Major} can't add it again without checking every row while the tables are locked; version 18 can. Drop the constraint first and add it after the switch.");
        }

        var foreign = await catalog.NotOwnedAsync(oids).ConfigureAwait(false);
        if (foreign.Count > 0)
        {
            findings.Refuse("not-owner", $"Only the owner of a table can move it. This connection's user can't move {SwitchFindings.List(foreign)}.");
        }

        await lockTableAsync(catalog, members, keys, findings).ConfigureAwait(false);

        if (!await new ProgressionGuard(_eventSchema).IsInPlaceAsync(connection, transaction, token).ConfigureAwait(false))
        {
            findings.Refuse("guard-missing",
                $"The trigger {ProgressionGuard.TriggerName} on {_eventSchema}.mt_event_progression is missing, disabled or not this version's. Without it a node that missed the pause could write into the new table. Apply the schema changes to put it back.");
        }

        // Physical replicas only. A logical one is covered by the check on publications
        var replicas = await catalog.TextsAsync(
            """
            select pg_catalog.format('%s (%s)', coalesce(nullif(r.application_name, ''), 'unnamed'), coalesce(r.client_addr::text, 'local')) from pg_catalog.pg_stat_replication r
            where not exists (select 1 from pg_catalog.pg_replication_slots s where s.active_pid = r.pid and s.slot_type = 'logical') order by 1
            """).ConfigureAwait(false);
        if (replicas.Count > 0)
        {
            findings.Notice("replica",
                $"Connected replicas: {SwitchFindings.List(replicas)}. A query that runs on a replica when the switch arrives there holds up everybody who reads the table on that replica, for max_standby_streaming_delay at most, and is then cancelled. Transactions there that began before the switch are not checked.");
        }
    }

    /// <summary>Whether the copy is what the live tables are, so that code of either version can use it.</summary>
    /// <param name="comesFrom">Where the copy is: the shadow schema forward, the retired schema when going back.</param>
    public async Task CopyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, TablePlace comesFrom,
        SwitchFindings findings, CancellationToken token)
    {
        var catalog = new TableCatalog(connection, transaction, token);
        var live = await catalog.MembersAsync(_tables, TablePlace.Live).ConfigureAwait(false);
        var copy = await catalog.MembersAsync(_tables, comesFrom).ConfigureAwait(false);

        foreach (var table in _tables)
        {
            var copyName = $"{table.SchemaOf(comesFrom)}.{table.Name}";
            var liveRoot = live.FirstOrDefault(x => x.IsRoot && x.Table == table.Name && x.Schema == table.Live);
            var copyRoot = copy.FirstOrDefault(x => x.IsRoot && x.Table == table.Name && x.Schema == table.SchemaOf(comesFrom));
            if (liveRoot == null) continue;
            if (copyRoot == null)
            {
                findings.Refuse("copy-table-missing", $"There is no table {copyName}.");
                continue;
            }

            void compare(string code, string what, IEnumerable<string> ofLive, IEnumerable<string> ofCopy, string why)
            {
                var onLive = ofLive.Select(x => withoutSchemas(x, comesFrom)).ToHashSet();
                var onCopy = ofCopy.Select(x => withoutSchemas(x, comesFrom)).ToHashSet();
                if (onLive.SetEquals(onCopy)) return;
                findings.Refuse(code,
                    $"The {what} of {table} and of its copy {copyName} differ. Only live: {SwitchFindings.List(onLive.Except(onCopy))}. Only in the copy: {SwitchFindings.List(onCopy.Except(onLive))}. {why}");
            }

            compare("columns-differ", "columns", await catalog.ColumnsAsync(liveRoot.Oid).ConfigureAwait(false),
                await catalog.ColumnsAsync(copyRoot.Oid).ConfigureAwait(false),
                "Code of the old and the new version meets both tables, so apply a schema change to the live table before a copy is built, and build a copy that is older than the change again.");

            compare("partitions-differ", "partitions", partitionsOf(live, table, liveRoot), partitionsOf(copy, table, copyRoot),
                "A partition that only one of them has would lose its documents or refuse writes.");

            compare("row-security-differs", "row level security", await catalog.RowSecurityAsync(liveRoot.Oid).ConfigureAwait(false),
                await catalog.RowSecurityAsync(copyRoot.Oid).ConfigureAwait(false), "The copy has to protect its rows like the live table does.");

            var liveExtras = (await catalog.IndexesAndConstraintsAsync(liveRoot.Oid).ConfigureAwait(false)).Select(x => withoutSchemas(x, comesFrom));
            var copyExtras = (await catalog.IndexesAndConstraintsAsync(copyRoot.Oid).ConfigureAwait(false)).Select(x => withoutSchemas(x, comesFrom));
            var missing = liveExtras.Except(copyExtras).ToList();
            if (missing.Count > 0)
            {
                findings.Notice("index-not-copied",
                    $"The live table {table} has indexes or constraints that its copy doesn't have, and that will be gone after the switch: {SwitchFindings.List(missing)}. Create them on {copyName} first if they are needed.");
            }
        }

        var unusable = await catalog.SchemasNotUsableAsync(_tables.SelectMany(x => new[] { x.Live, x.Shadow, x.Retired })).ConfigureAwait(false);
        if (unusable.Count > 0)
        {
            findings.Refuse("schema-not-usable", $"The switch moves tables between these schemas, and can't create anything in {SwitchFindings.List(unusable)}.");
        }

        if (copy.Count == 0) return;
        var copyOids = TableCatalog.Oids(copy);
        var liveOids = TableCatalog.Oids(live);

        if (copy.All(x => x.IsRoot || x.Schema == tableOf(x).SchemaOf(comesFrom)))
        {
            var taken = await catalog.NamesTakenAsync(copy.Select(x => (x.Oid, tableOf(x).Live)).ToList(), liveOids).ConfigureAwait(false);
            if (taken.Count > 0)
            {
                findings.Refuse("name-in-use", $"These names are in use where the copy would go: {SwitchFindings.List(taken)}.");
            }
        }

        // Between two tables of the switch a foreign key moves along with both, as long as both ends are on one side
        var crossing = await catalog.TextsAsync(
            """
            select pg_catalog.format('%s of %s to %s', k.conname, k.conrelid::pg_catalog.regclass, k.confrelid::pg_catalog.regclass) from pg_catalog.pg_constraint k
            where k.contype = 'f' and k.conparentid = 0
              and ((k.conrelid = any($1) and k.confrelid = any($2)) or (k.conrelid = any($2) and k.confrelid = any($1))) order by 1
            """, liveOids, copyOids).ConfigureAwait(false);
        if (crossing.Count > 0)
        {
            findings.Refuse("foreign-key-between-copies", $"A foreign key goes from one set of tables to the other: {SwitchFindings.List(crossing)}. Give up this switchover (projections switchover --abandon) and start it again.");
        }

        var foreign = await catalog.NotOwnedAsync(copyOids).ConfigureAwait(false);
        if (foreign.Count > 0)
        {
            findings.Refuse("not-owner", $"Only the owner of a table can move it. This connection's user can't move {SwitchFindings.List(foreign)}.");
        }

        // A view on the copy would be a view on the live table after the switch, and keep it from being dropped later
        foreach (var held in (await catalog.HoldersAsync(copyOids).ConfigureAwait(false)).Where(x => x.Kind != "publication").GroupBy(x => x.Kind))
        {
            findings.Refuse(held.Key, $"On the copy: {holderMessage(held.Key, SwitchFindings.List(held.Select(x => x.Description)))}");
        }
    }

    private static IEnumerable<string> partitionsOf(List<TableMember> members, SwitchoverTable table, TableMember root)
        => members.Where(x => x.Table == table.Name && !x.IsRoot)
            .Select(x => $"{x.Name} of {x.Parent} {x.Bound} {x.PartitionedBy}".Trim())
            .Append(root.PartitionedBy.Length > 0 ? $"partitioned by {root.PartitionedBy}" : "not partitioned");

    private SwitchoverTable tableOf(TableMember member) => _tables.First(x => x.Name == member.Table);

    // PostgreSQL writes the schema into the definition of an index or a foreign key. Between two tables of the switch it
    // differs on both sides without meaning anything
    private string withoutSchemas(string definition, TablePlace comesFrom)
    {
        foreach (var table in _tables)
        {
            var schemas = string.Join('|', new[] { table.Live, table.SchemaOf(comesFrom) }.Select(Regex.Escape));
            definition = Regex.Replace(definition, $"(?<![\\w\"])(\"?)({schemas})\\1\\.(\"?){Regex.Escape(table.Name)}\\3(?!\\w)", table.Name);
        }

        return definition;
    }

    // The lock table is one for the whole server, and when it is full everybody else's statements fail with "out of
    // shared memory". So what others hold at this moment counts as well
    private async Task lockTableAsync(TableCatalog catalog, List<TableMember> members, List<ReferencingKey> keys, SwitchFindings findings)
    {
        var needed = LocksNeeded(members, keys);
        var (size, used) = (await catalog.QueryAsync(
            """
            select pg_catalog.current_setting('max_locks_per_transaction')::bigint * (pg_catalog.current_setting('max_connections')::bigint + pg_catalog.current_setting('max_prepared_transactions')::bigint),
                   (select count(*) from pg_catalog.pg_locks where not fastpath and pid is distinct from pg_catalog.pg_backend_pid())
            """, r => (r.GetInt64(0), r.GetInt64(1))).ConfigureAwait(false))[0];

        if (needed + used > size * _options.ShareOfTheLockTable)
        {
            findings.Refuse(new SwitchProblem("lock-table-too-small",
                $"The switch locks {needed} tables at once, and {used} locks are held on this server now. PostgreSQL's lock table holds {size}, and the switch leaves {1 - _options.ShareOfTheLockTable:P0} of it alone. Raise max_locks_per_transaction, which needs a restart of PostgreSQL, or switch at a quieter time.") { Count = needed });
        }
    }

    /// <summary>
    ///     Each table once on both sides. The partitions follow later, one by one. A foreign key from outside is dropped from
    ///     one side and added to the other, and that locks every partition of both.
    /// </summary>
    internal static long LocksNeeded(IReadOnlyCollection<TableMember> members, IReadOnlyCollection<ReferencingKey> keys)
        => members.Count(x => x.IsRoot) * 2L + keys.Sum(key => 4L * members.Count(x => x.Table == key.Refers) + 2);

    private static string holderMessage(string kind, string what) => kind switch
    {
        "trigger" => $"Triggers belong to the old table and would not be on the new one: {what}. Drop them, and create them again after the switch.",
        "rule" => $"Rules belong to the old table and would not be on the new one: {what}. Drop them, and create them again after the switch.",
        "view" => $"Views keep reading the old table after a switch: {what}. Drop them, and create them again after the switch.",
        "parsed-function" => $"Functions with a parsed body (return, begin atomic) keep reading the old table after a switch, and functions that use its row type keep that type: {what}. Drop them and create them again after the switch, or give them a body in quotes.",
        "policy" => $"Row level security policies of other tables keep reading the old table after a switch: {what}. Drop them, and create them again after the switch.",
        "publication" => $"Publications follow the old table, and a subscriber would not be told about the documents in the new one: {what}. Take the table out of the publication, and set the subscription up again after the switch.",
        _ => $"These objects depend on the old table itself and would keep it: {what}."
    };
}
