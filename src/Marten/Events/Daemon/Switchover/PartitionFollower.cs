#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Marten.Events.Schema;
using Npgsql;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: a switch moves the tables and leaves their partitions attached where they are. This brings each partition
///     into the schema of its table afterwards, in a transaction of its own that locks two of them for a moment.
/// </summary>
/// <remarks>
///     Nothing depends on when this happens, except what looks for a partition by its own name: adding and removing a tenant,
///     and another switch. What is left to do is read from the catalog, so any node can go on after a crash.
/// </remarks>
internal sealed class PartitionFollower
{
    private readonly IReadOnlyList<SwitchoverTable> _tables;
    private readonly SwitchoverSettings _options;

    public PartitionFollower(IReadOnlyList<SwitchoverTable> tables, SwitchoverSettings options)
    {
        _tables = tables;
        _options = options;
    }

    private static readonly TablePlace[] Places = [TablePlace.Live, TablePlace.Shadow, TablePlace.Retired];

    private sealed record Step(TableMember Partition, string Schema);

    // A partition that is not in the schema of its table. Those of the table that went out come first, because they are in
    // the way of the ones that came in
    private async Task<List<Step>> stepsAsync(TableCatalog catalog)
    {
        var steps = new List<Step>();
        foreach (var place in Places)
        {
            foreach (var member in await catalog.MembersAsync(_tables, place).ConfigureAwait(false))
            {
                var schema = _tables.First(x => x.Name == member.Table).SchemaOf(place);
                if (!member.IsRoot && member.Schema != schema) steps.Add(new Step(member, schema));
            }
        }

        return steps.OrderBy(x => _tables.Any(t => t.Name == x.Partition.Table && t.Live == x.Schema) ? 1 : 0).ToList();
    }

    /// <summary>How many partitions are not in the schema of their table yet.</summary>
    public async Task<int> CountAsync(NpgsqlConnection connection, CancellationToken token)
        => (await stepsAsync(new TableCatalog(connection, null, token)).ConfigureAwait(false)).Count;

    /// <summary>
    ///     Goes on until every partition has followed or the time is up. A partition that somebody uses is left for the next
    ///     round. Safe to run on several nodes at once.
    /// </summary>
    /// <returns>How many are left, with the sessions that were in the way in the findings.</returns>
    public async Task<int> FollowAsync(NpgsqlConnection connection, TimeSpan timeLimit, SwitchFindings findings, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var steps = await stepsAsync(new TableCatalog(connection, null, token)).ConfigureAwait(false);
            if (steps.Count == 0) return 0;

            // The old and the new partition of one name together, so that the name is never missing
            foreach (var pair in steps.GroupBy(x => (x.Partition.Table, x.Partition.Name)))
            {
                await moveAsync(connection, pair.ToList(), token).ConfigureAwait(false);
            }

            if (clock.Elapsed + _options.LockRetryDelay >= timeLimit)
            {
                var catalog = new TableCatalog(connection, null, token);
                var left = await stepsAsync(catalog).ConfigureAwait(false);
                if (left.Count == 0) return 0;

                var holders = await catalog.HoldingLocksAsync(left.Select(x => x.Partition.Oid).ToArray()).ConfigureAwait(false);
                findings.Notice(new SwitchProblem("partitions-to-follow",
                    $"The switch is done, and {left.Count} partitions still have to follow their table into its schema. In use by: {SwitchFindings.List(holders)}.") { Count = left.Count });
                return left.Count;
            }

            await Task.Delay(_options.LockRetryDelay, token).ConfigureAwait(false);
        }
    }

    private async Task moveAsync(NpgsqlConnection connection, List<Step> pair, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        var catalog = new TableCatalog(connection, transaction, token);
        try
        {
            await catalog.ExecuteAsync(
                $"set local synchronous_commit = on; set local lock_timeout = {Math.Max(1, (long)_options.LockTimeout.TotalMilliseconds)}; " +
                $"lock table only {string.Join(", only ", pair.Select(x => x.Partition.QualifiedName).Distinct())} in access exclusive mode").ConfigureAwait(false);

            // The names were read before the lock. Another node may have moved these in between, and then the same name is
            // another table now
            foreach (var step in pair)
            {
                var still = await catalog.ScalarAsync<bool>(
                    "select exists (select 1 from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace where c.oid = $1 and n.nspname = $2 and c.relname = $3)",
                    step.Partition.Oid, step.Partition.Schema, step.Partition.Name).ConfigureAwait(false);
                if (!still) return;
            }

            var sql = new StringBuilder();
            if (pair.Count == 2)
            {
                foreach (var statement in await catalog.StatementsToCopyRightsAsync([(pair[0].Partition.Oid, pair[1].Partition.Oid)]).ConfigureAwait(false))
                {
                    sql.Append(statement).Append(";\n");
                }
            }

            foreach (var step in pair)
            {
                sql.Append($"alter table {step.Partition.QualifiedName} set schema {Sql.Name(step.Schema)};\n");
            }

            await catalog.ExecuteAsync(sql.ToString()).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected
                                              or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.DuplicateTable)
        {
            // In use, dropped, or moved by another node. The next round reads the catalog again
        }
    }
}
