#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Npgsql;

namespace Marten.Events.Daemon.Switchover;

internal enum SwitchOutcome
{
    /// <summary>The copy is live now.</summary>
    Switched,

    /// <summary>Nothing changed, for the reasons given.</summary>
    Refused,

    /// <summary>Another process is switching at this moment. Nothing changed here.</summary>
    Busy,

    /// <summary>The stored record is no longer the one the caller read. Nothing changed.</summary>
    NotSwitching
}

/// <summary>The position of one live shard, by its name in the progression table.</summary>
internal sealed record LivePosition(string Shard, long Position);

/// <param name="CopyIsIn">The shadow schema when the switch goes forward, the retired one when it goes back.</param>
/// <param name="CompletedRecord">What to store as the record. It is asked last, so that it can hold the notices.</param>
/// <param name="Expected">Where the caller stopped the live shards. For a composite only its own rows, without its members'.</param>
/// <param name="Tenants">The registered tenants. Rows of others are left out. Null when the store has no list of tenants.</param>
internal sealed record TableSwitchRequest(
    SwitchoverGroup Group,
    TablePlace CopyIsIn,
    long Revision,
    Func<SwitchFindings, string> CompletedRecord,
    IReadOnlyList<LivePosition> Expected,
    IReadOnlySet<string>? Tenants,
    TimeSpan TimeLimit)
{
    public TablePlace LiveGoesTo => CopyIsIn == TablePlace.Shadow ? TablePlace.Retired : TablePlace.Shadow;
}

/// <summary>
///     marten#6519: moves the finished copy of a projection's tables into the live schema and the live tables out of it, in
///     one transaction. Forward the live tables go to the retired schema. Going back is the same with the roles swapped.
/// </summary>
/// <remarks>
///     <para>
///         The order of the locks is the point. First the stored record, which lets one process through. Then the
///         generation and the progression rows, in the order a daemon's batch takes them. Then a lock on the tables that
///         stops no reader or writer but ends an autovacuum. Only then the exclusive one, inside a savepoint and with a short
///         timeout, because everybody who reads the tables queues behind that attempt.
///     </para>
///     <para>
///         That short timeout is below PostgreSQL's <c>deadlock_timeout</c>, so when the switch and somebody else wait
///         for each other, it is the switch that gives way.
///     </para>
///     <para>
///         Only the tables themselves move here. Their partitions stay attached, because reads and writes go through the
///         table, and <see cref="PartitionFollower" /> moves them afterwards. Moving them here would lock each one, and one
///         database can have thousands.
///     </para>
/// </remarks>
internal sealed class TableSwitch
{
    private readonly SwitchoverSettings _options;
    private readonly string _eventSchema;

    public TableSwitch(SwitchoverSettings options, string eventSchema)
    {
        _options = options;
        _eventSchema = eventSchema;
    }

    /// <summary>For the tests: runs in the transaction when everything is done but the commit.</summary>
    internal Func<NpgsqlConnection, NpgsqlTransaction, Task>? BeforeCommit { get; set; }

    /// <summary>
    ///     The switch itself. The partitions of both sets still have to follow when this returns
    ///     <see cref="SwitchOutcome.Switched" />, and the foreign keys it returns still have to be validated.
    /// </summary>
    public async Task<(SwitchOutcome Outcome, IReadOnlyList<ReferencingKey> ToValidate)> ExecuteAsync(NpgsqlConnection connection,
        TableSwitchRequest request, SwitchFindings findings, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var checks = new SwitchChecks(request.Group.Tables, _options, _eventSchema);

        // Another process in the middle of this switch holds the record in a transaction that is open, and that would count
        // as an older snapshot below, as soon as anything is written anywhere on the server. It is busy, and that is all
        if (await isSwitchedByAnotherAsync(connection, request.Group, token).ConfigureAwait(false)) return (SwitchOutcome.Busy, []);

        await checks.LiveTablesAsync(connection, null, request.LiveGoesTo, findings, token).ConfigureAwait(false);
        await checks.CopyAsync(connection, null, request.CopyIsIn, findings, token).ConfigureAwait(false);
        if (!findings.Ok) return (SwitchOutcome.Refused, []);

        await analyzeAsync(connection, request, findings, token).ConfigureAwait(false);
        await OlderSnapshotsAsync(connection, min(request.TimeLimit * ForSnapshots - clock.Elapsed, _options.OlderTransactionTimeout), findings, token).ConfigureAwait(false);
        if (!findings.Ok) return (SwitchOutcome.Refused, []);

        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        return await switchAsync(connection, transaction, request, checks, clock, findings, token).ConfigureAwait(false);
    }

    // The caller's time limit is divided, so that no step can use up what the next one needs, whatever the options say:
    // half for transactions with an older snapshot, up to three quarters for the locks, the rest for the moves
    internal const double ForSnapshots = 0.5;
    internal const double ForLocks = 0.75;

    private static TimeSpan min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task<bool> isSwitchedByAnotherAsync(NpgsqlConnection connection, SwitchoverGroup group, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        try
        {
            await new TableCatalog(connection, transaction, token).QueryAsync(
                $"select revision from {copies} where projection_name = $1 and version = $2 for update nowait",
                r => r.GetInt64(0), group.ProjectionName, (int)group.Version).ConfigureAwait(false);
            return false;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return true;
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    // A copy that was filled within the last minutes may never have been analyzed, and the first queries after the switch
    // would be planned without knowing anything about it
    private async Task analyzeAsync(NpgsqlConnection connection, TableSwitchRequest request, SwitchFindings findings, CancellationToken token)
    {
        var catalog = new TableCatalog(connection, null, token);
        var copy = await catalog.MembersAsync(request.Group.Tables, request.CopyIsIn).ConfigureAwait(false);
        var never = await catalog.TextsAsync(
            """
            select pg_catalog.format('%I.%I', s.schemaname, s.relname) from pg_catalog.pg_stat_all_tables s join pg_catalog.pg_class c on c.oid = s.relid
            where s.relid = any($1) and c.relkind = 'r' and s.last_analyze is null and s.last_autoanalyze is null and s.n_tup_ins > 0 order by 1
            """, TableCatalog.Oids(copy)).ConfigureAwait(false);
        if (never.Count == 0) return;

        try
        {
            await catalog.ExecuteAsync("set statement_timeout = '5s'").ConfigureAwait(false);
            await catalog.ExecuteAsync($"analyze {string.Join(", ", never)}").ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            findings.Notice("not-analyzed", $"PostgreSQL has no statistics yet of {SwitchFindings.List(never)}, and collecting them took too long. Run ANALYZE after the switch.");
        }
        finally
        {
            await catalog.ExecuteAsync("reset statement_timeout").ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     A transaction at repeatable read or serializable goes on using the snapshot it began with, also on the new
    ///     table. When that is older than the copy's rows, it finds the table empty, without an error. PostgreSQL shows
    ///     the age of every session's snapshot but not its isolation level, so this waits for all of them.
    /// </summary>
    /// <param name="patience">How long to wait. Zero looks once.</param>
    /// <param name="openFor">Leave out transactions that have not been open this long, because they will probably end in time.</param>
    public static async Task OlderSnapshotsAsync(NpgsqlConnection connection, TimeSpan patience, SwitchFindings findings, CancellationToken token, TimeSpan openFor = default)
    {
        var catalog = new TableCatalog(connection, null, token);

        // The copy is complete now, because its agents have stopped. A transaction that began later sees all of it
        var (boundary, now) = (await catalog.QueryAsync(
            "select pg_catalog.pg_snapshot_xmax(pg_catalog.pg_current_snapshot())::text, pg_catalog.clock_timestamp()::text",
            r => (r.GetString(0), r.GetString(1))).ConfigureAwait(false))[0];
        var clock = Stopwatch.StartNew();

        while (true)
        {
            // Without the right to see other users' sessions xact_start is null, and then the snapshot alone decides
            var older = await catalog.TextsAsync(
                """
                select pg_catalog.format('pid %s, user %s, application "%s", %s, transaction open for %s', a.pid, coalesce(a.usename::text, '?'), coalesce(a.application_name, ''),
                       coalesce(a.state, 'no state visible'), coalesce(pg_catalog.date_trunc('second', $2::text::timestamptz - a.xact_start)::text, 'an unknown time'))
                from pg_catalog.pg_stat_activity a
                where a.datname = pg_catalog.current_database() and a.pid <> pg_catalog.pg_backend_pid() and a.usesysid is not null and a.backend_xmin is not null
                  and coalesce(a.backend_type, 'client backend') not in ('autovacuum worker', 'walsender')
                  and pg_catalog.age(a.backend_xmin) > pg_catalog.age(($1::text::xid8)::xid)
                  and (a.xact_start is null or a.xact_start < $2::text::timestamptz)
                  and ($3::interval = interval '0' or a.xact_start < $2::text::timestamptz - $3::interval) order by a.pid
                """, boundary, now, openFor).ConfigureAwait(false);
            if (older.Count == 0) return;

            if (clock.Elapsed >= patience)
            {
                foreach (var session in older)
                {
                    findings.Refuse("old-snapshot",
                        $"A transaction that began before the copy was finished is still open, and could find the new table empty: {session}. End it and switch again.");
                }

                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
        }
    }

    private async Task<(SwitchOutcome, IReadOnlyList<ReferencingKey>)> switchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TableSwitchRequest request, SwitchChecks checks, Stopwatch clock, SwitchFindings findings, CancellationToken token)
    {
        var catalog = new TableCatalog(connection, transaction, token);
        var group = request.Group;

        // synchronous_commit: with remote_apply the switch would hold its locks until a replica has replayed it. The
        // timeouts: a default of the session or the role must not end the switch between its attempts
        await catalog.ExecuteAsync(
            "set local synchronous_commit = on; set local statement_timeout = 0; set local idle_in_transaction_session_timeout = 0"
            + (connection.PostgreSqlVersion.Major >= 17 ? "; set local transaction_timeout = 0" : string.Empty)).ConfigureAwait(false);

        try
        {
            var revision = await catalog.QueryAsync(
                $"select revision from {copies} where projection_name = $1 and version = $2 for update nowait",
                r => r.GetInt64(0), group.ProjectionName, (int)group.Version).ConfigureAwait(false);
            if (revision.Count == 0 || revision[0] != request.Revision) return (SwitchOutcome.NotSwitching, []);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return (SwitchOutcome.Busy, []);
        }

        // A shard that missed the pause and is in the middle of a batch holds its row until that batch is done
        var gotRows = await withRetriesAsync(catalog, request, clock, async () =>
        {
            await catalog.ExecuteAsync(
                $"{TenantChange.KeepOut(_eventSchema)}; insert into {generations} (projection_name, version) values {string.Join(", ", group.Members.Select(x => $"({Sql.Literal(x.Name)}, {x.RowVersion})"))} on conflict do nothing; " +
                $"select 1 from {generations} where {ProgressionRows.GenerationsOf(group.Members)} order by projection_name, version for update; " +
                $"select 1 from {progression} where {ProgressionRows.Of(group.Members)} or {ProgressionRows.Of(copyMembers(group))} order by name for update").ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (!gotRows)
        {
            findings.Refuse("lock-timeout", $"The progress rows of projection {group} stayed locked. A shard of it is still running a batch, or tenants are being added or removed.");
            return (SwitchOutcome.Refused, []);
        }

        var behind = await comparePositionsAsync(catalog, request, findings).ConfigureAwait(false);
        await parkedIdentitiesAsync(catalog, group, findings).ConfigureAwait(false);
        if (!findings.Ok) return (SwitchOutcome.Refused, []);

        if (!await endAutovacuumAsync(catalog, request, clock).ConfigureAwait(false))
        {
            await refuseForLocksAsync(catalog, request, findings).ConfigureAwait(false);
            return (SwitchOutcome.Refused, []);
        }

        List<ReferencingKey> keys = [];
        var gotTables = await withRetriesAsync(catalog, request, clock, async () =>
        {
            keys = await outsideKeysAsync(catalog, group).ConfigureAwait(false);

            // One statement for all of them. PostgreSQL's lock timeout counts for each table, so the statement has one as
            // well: with the first tables locked, everybody is waiting
            await catalog.ExecuteAsync($"set local statement_timeout = {2 * lockTimeout}").ConfigureAwait(false);
            await catalog.ExecuteAsync($"lock table only {string.Join(", only ", tablesOf(request).Concat(keys.Select(x => Sql.Name(x.Schema, x.Table)).Distinct()))} in access exclusive mode").ConfigureAwait(false);
            await catalog.ExecuteAsync($"set local statement_timeout = {Math.Max(1, (long)(request.TimeLimit - clock.Elapsed).TotalMilliseconds)}").ConfigureAwait(false);

            // Nobody can change the tables any more. What came in since the first check, a view for one, still counts
            await checks.LiveTablesAsync(connection, transaction, request.LiveGoesTo, findings, token).ConfigureAwait(false);
            await checks.CopyAsync(connection, transaction, request.CopyIsIn, findings, token).ConfigureAwait(false);
            if (!keys.SequenceEqual(await outsideKeysAsync(catalog, group).ConfigureAwait(false)))
            {
                findings.Refuse("foreign-key-changed", "A foreign key to the tables was added or removed while the switch was waiting. Switch again.");
            }

            // Adding a foreign key can wait for a partition, so the moves are part of what is tried again
            if (findings.Ok) await catalog.ExecuteAsync(await movesAsync(catalog, request, keys).ConfigureAwait(false)).ConfigureAwait(false);
            await catalog.ExecuteAsync("set local statement_timeout = 0").ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (!gotTables) await refuseForLocksAsync(catalog, request, findings).ConfigureAwait(false);
        if (!findings.Ok) return (SwitchOutcome.Refused, []);

        // One number for all members, above all of theirs, because a composite's agent carries one number for its batch. The
        // progression rows are touched so that a batch above read committed that waits for one of them fails as well
        await catalog.ExecuteAsync(
            $"update {generations} set generation = (select max(generation) + 1 from {generations} where {ProgressionRows.GenerationsOf(group.Members)}), guarded = true where {ProgressionRows.GenerationsOf(group.Members)}; " +
            $"update {progression} set last_updated = pg_catalog.transaction_timestamp() where {ProgressionRows.Of(group.Members)}").ConfigureAwait(false);

        if (behind.Count > 0)
        {
            await catalog.ExecuteAsync(
                $"{ProgressionGuard.NameAnyone()}; insert into {progression} as p (name, last_seq_id) values {string.Join(", ", behind.Select(x => $"({Sql.Literal(x.Shard!)}, {x.Count})"))} " +
                "on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = pg_catalog.transaction_timestamp()").ConfigureAwait(false);
            foreach (var row in behind)
            {
                findings.Notice(row with
                {
                    Message = $"{row.Shard} had no position or an old one, although its documents were up to date. That happens when a composite doesn't start at the first event. It has the composite's position now."
                });
            }
        }

        await catalog.ExecuteAsync(
            $"update {copies} set revision = revision + 1, data = $1::text::jsonb, following = true where projection_name = $2 and version = $3",
            request.CompletedRecord(findings), group.ProjectionName, (int)group.Version).ConfigureAwait(false);

        if (BeforeCommit != null) await BeforeCommit(connection, transaction).ConfigureAwait(false);

        // Not the caller's token: once the commit is sent, only its answer says what happened
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return (SwitchOutcome.Switched, keys.Where(x => x.IsValidated).ToList());
    }

    private string generations => Sql.Name(_eventSchema, ProjectionGenerationsTable.Name);
    private string progression => Sql.Name(_eventSchema, EventProgressionTable.Name);
    private string copies => Sql.Name(_eventSchema, ProjectionCopiesTable.Name);
    private long lockTimeout => Math.Max(1, (long)_options.LockTimeout.TotalMilliseconds);

    private static IEnumerable<SwitchoverMember> copyMembers(SwitchoverGroup group) => group.Members.Select(x => x.ForCopy());

    private static IEnumerable<string> tablesOf(TableSwitchRequest request)
        => request.Group.Tables.SelectMany(x => new[] { x.In(TablePlace.Live), x.In(request.CopyIsIn) });

    private static async Task<List<ReferencingKey>> outsideKeysAsync(TableCatalog catalog, SwitchoverGroup group)
        => await catalog.ReferencingKeysAsync(TableCatalog.Oids(await catalog.MembersAsync(group.Tables, TablePlace.Live).ConfigureAwait(false))).ConfigureAwait(false);

    // Long enough for PostgreSQL to end an autovacuum, which it does after deadlock_timeout. Readers and writers go on
    private async Task<bool> endAutovacuumAsync(TableCatalog catalog, TableSwitchRequest request, Stopwatch clock)
    {
        var deadlockTimeout = await catalog.ScalarAsync<long>("select setting::bigint from pg_catalog.pg_settings where name = 'deadlock_timeout'").ConfigureAwait(false);
        var timeLeft = Math.Max(1, (long)(request.TimeLimit * ForLocks - clock.Elapsed).TotalMilliseconds);
        await catalog.ExecuteAsync($"savepoint before_tables; set local lock_timeout = {Math.Max(3000, deadlockTimeout + 2000)}; set local statement_timeout = {timeLeft}").ConfigureAwait(false);
        try
        {
            await catalog.ExecuteAsync($"lock table only {string.Join(", only ", tablesOf(request))} in share update exclusive mode").ConfigureAwait(false);
            await catalog.ExecuteAsync("set local statement_timeout = 0").ConfigureAwait(false);
            return true;
        }
        catch (PostgresException e) when (gaveWay(e))
        {
            await catalog.ExecuteAsync("rollback to savepoint before_tables").ConfigureAwait(false);
            return false;
        }
    }

    private static async Task<string> movesAsync(TableCatalog catalog, TableSwitchRequest request, List<ReferencingKey> keys)
    {
        var live = (await catalog.MembersAsync(request.Group.Tables, TablePlace.Live).ConfigureAwait(false)).Where(x => x.IsRoot).ToList();
        var copy = (await catalog.MembersAsync(request.Group.Tables, request.CopyIsIn).ConfigureAwait(false)).Where(x => x.IsRoot).ToList();
        var pairs = live.Select(x => (x.Oid, copy.Single(c => c.Table == x.Table).Oid)).ToList();

        var sql = new StringBuilder();
        foreach (var key in keys)
        {
            sql.Append($"alter table {Sql.Name(key.Schema, key.Table)} drop constraint {Sql.Name(key.Name)};\n");
        }

        foreach (var statement in await catalog.StatementsToCopyRightsAsync(pairs).ConfigureAwait(false))
        {
            sql.Append(statement).Append(";\n");
        }

        foreach (var table in request.Group.Tables)
        {
            sql.Append($"alter table {table.In(TablePlace.Live)} set schema {Sql.Name(table.SchemaOf(request.LiveGoesTo))};\n");
            sql.Append($"alter table {table.In(request.CopyIsIn)} set schema {Sql.Name(table.Live)};\n");
        }

        // Checking every row happens after the commit. New rows are checked from here on
        foreach (var key in keys)
        {
            var definition = key.IsValidated ? key.Definition + " not valid" : key.Definition;
            sql.Append($"alter table {Sql.Name(key.Schema, key.Table)} add constraint {Sql.Name(key.Name)} {definition};\n");
        }

        return sql.ToString();
    }

    /// <summary>
    ///     After the commit, checks the rows that were there before. The switch is done, so whatever goes wrong is a notice.
    /// </summary>
    public static async Task ValidateAsync(NpgsqlConnection connection, IReadOnlyList<ReferencingKey> keys, SwitchFindings findings, CancellationToken token)
    {
        foreach (var key in keys)
        {
            var statement = $"alter table {Sql.Name(key.Schema, key.Table)} validate constraint {Sql.Name(key.Name)}";
            try
            {
                await new TableCatalog(connection, null, token).ExecuteAsync(statement).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                findings.Notice("foreign-key-not-validated",
                    $"The switch is done. The foreign key {key} refers to the new table and checks new rows, but the existing ones could not be checked: {e.Message} Run: {statement};");
            }
        }
    }

    private static bool gaveWay(PostgresException e)
        => e.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.QueryCanceled;

    /// <summary>
    ///     Runs an attempt with a short lock timeout inside a savepoint. When it fails, what it had locked is given back,
    ///     so readers and writers go on until the next one.
    /// </summary>
    private async Task<bool> withRetriesAsync(TableCatalog catalog, TableSwitchRequest request, Stopwatch clock, Func<Task> attempt, CancellationToken token)
    {
        for (var i = 1; ; i++)
        {
            await catalog.ExecuteAsync($"savepoint attempt; set local lock_timeout = {lockTimeout}").ConfigureAwait(false);
            try
            {
                await attempt().ConfigureAwait(false);
                await catalog.ExecuteAsync("release savepoint attempt").ConfigureAwait(false);
                return true;
            }
            catch (PostgresException e) when (gaveWay(e))
            {
                await catalog.ExecuteAsync("rollback to savepoint attempt").ConfigureAwait(false);
            }

            if (i >= _options.LockAttempts || clock.Elapsed + _options.LockRetryDelay >= request.TimeLimit * ForLocks) return false;
            await Task.Delay(_options.LockRetryDelay, token).ConfigureAwait(false);
        }
    }

    private static async Task refuseForLocksAsync(TableCatalog catalog, TableSwitchRequest request, SwitchFindings findings)
    {
        var members = await catalog.MembersAsync(request.Group.Tables, TablePlace.Live).ConfigureAwait(false);
        members.AddRange(await catalog.MembersAsync(request.Group.Tables, request.CopyIsIn).ConfigureAwait(false));
        var tables = string.Join(", ", request.Group.Tables);
        var holders = await catalog.HoldingLocksAsync(TableCatalog.Oids(members)).ConfigureAwait(false);
        if (holders.Count == 0)
        {
            findings.Refuse("lock-timeout", $"The exclusive lock on {tables} could not be had, and whoever was in the way is gone now. Switch again.");
        }

        foreach (var holder in holders)
        {
            findings.Refuse("lock-timeout", $"The exclusive lock on {tables} could not be had, because of this session: {holder}.");
        }
    }

    // No row and a row at 0 are the same: there is no progress. ShardLayout's fences are no positions either. The members of
    // a composite write their rows in its batches, so each has to be exactly where the composite is.
    //
    // One exception on the live side. When a composite starts at a later event or its position is set, Marten writes only the
    // composite's row. Its members' rows are missing or behind from then on, and nothing ever moves them, while their
    // documents are right. After the switch the live rows are about the copy's tables, which are where the composite is. So
    // the switch writes that, and this gives back what to write. A copy's members get their rows with the composite's, so a
    // member of it without a row may never have stored anything
    private async Task<List<SwitchProblem>> comparePositionsAsync(TableCatalog catalog, TableSwitchRequest request, SwitchFindings findings)
    {
        var behind = new List<SwitchProblem>();
        var group = request.Group;
        var rows = (await catalog.QueryAsync(
                $"select name::text, last_seq_id from {progression} where last_seq_id > 0 and last_seq_id < {ShardLayout.RebuildFence} and ({ProgressionRows.Of(group.Members)} or {ProgressionRows.Of(copyMembers(group))})",
                r => (Name: r.GetString(0), Position: r.GetInt64(1))).ConfigureAwait(false))
            .ToDictionary(x => x.Name, x => x.Position);

        var expected = request.Expected.Where(x => x.Position > 0)
            .ToDictionary(x => ProgressionRows.SlotOf(group.Projection, x.Shard), x => x.Position);

        foreach (var member in group.Members)
        {
            var copyMember = member.ForCopy();
            var slots = rows.Keys.Where(x => x.StartsWith(member.RowPrefix, StringComparison.Ordinal) && isRowOf(member, x)).Select(x => ProgressionRows.SlotOf(member, x))
                .Union(rows.Keys.Where(x => x.StartsWith(copyMember.RowPrefix, StringComparison.Ordinal) && isRowOf(copyMember, x)).Select(x => ProgressionRows.SlotOf(copyMember, x)))
                .Union(expected.Keys);

            foreach (var slot in slots.Order(StringComparer.Ordinal))
            {
                var name = member.RowPrefix + slot;
                var tenant = ShardName.TryParse(name, out var parsed) ? parsed?.TenantId : null;
                if (tenant != null && request.Tenants?.Contains(tenant) == false) continue;

                var live = rows.GetValueOrDefault(name);
                var copy = rows.GetValueOrDefault(copyMember.RowPrefix + slot);
                var wanted = expected.GetValueOrDefault(slot);
                if (live == wanted && copy == wanted) continue;
                if (member != group.Projection && live < wanted && copy == wanted)
                {
                    behind.Add(new SwitchProblem("member-positions-set", string.Empty) { Shard = name, Tenant = tenant, Member = member.Name, Count = wanted });
                    continue;
                }

                static string at(long position) => position == 0 ? "no progress" : position.ToString();
                findings.Refuse(new SwitchProblem("not-same-position",
                    $"The copy is not where the live side is. {name}: live {at(live)}, copy {at(copy)}, expected {at(wanted)}.")
                {
                    Shard = name, Tenant = tenant, Member = member == group.Projection ? null : member.Name
                });
            }
        }

        return behind;
    }

    // Version 1 writes no version, so "Trip:" is also the start of "Trip:V2:All"
    private static bool isRowOf(SwitchoverMember member, string row)
        => ShardName.TryParse(row, out var parsed) && parsed!.Name == member.Name && Math.Max(1, parsed.Version) == member.RowVersion;

    private async Task parkedIdentitiesAsync(TableCatalog catalog, SwitchoverGroup group, SwitchFindings findings)
    {
        foreach (var member in group.Members)
        {
            var parked = await catalog.ScalarAsync<long>(
                $"select count(*) from {Sql.Name(_eventSchema, ParkedIdentitiesTable.Name)} where projection_name = $1 and greatest(projection_version, 1) = $2",
                member.Name, (int)member.RowVersion).ConfigureAwait(false);
            if (parked == 0) continue;

            findings.Refuse(new SwitchProblem("parked-identities",
                $"Projection {member.Name} has {parked} parked identities. The copy already has the events they hold back, so a replay after the switch would apply them twice. Replay or discard them first.")
            {
                Count = parked, Member = member == group.Projection ? null : member.Name
            });
        }
    }
}
