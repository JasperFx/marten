#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using Marten.Events.Schema;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Storage;

/// <summary>
/// #6420: divides the slots of a database server for building new projection versions over the nodes, in the
/// <see cref="ProjectionBuildSlotTable" /> of one database.
/// </summary>
/// <remarks>
/// A node only asks while it builds or waits to, once per database server and not per database. The time is that of the
/// database, so the clocks of the nodes don't matter.
/// </remarks>
internal sealed class ProjectionBuildSlotStorage: IProjectionBuildSlotStorage
{
    private const string Limits = "";
    private readonly StoreOptions _options;
    private readonly ProjectionRolloutStorage _rollouts;

    public ProjectionBuildSlotStorage(StoreOptions options, ProjectionRolloutStorage rollouts)
    {
        _options = options;
        _rollouts = rollouts;
    }

    private string table => $"{_options.EventGraph.DatabaseSchemaName}.{ProjectionBuildSlotTable.Name}";

    public async Task<ProjectionBuildGrant> ClaimAsync(ProjectionBuildClaim claim, int? defaultLimit, TimeSpan lease,
        CancellationToken token)
    {
        var home = await _rollouts.FindReadyHomeAsync(token).ConfigureAwait(false);
        await using var conn = home.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

        // One claim at a time per server. The lock and the read are separate statements, so the read sees what the
        // claim before this one committed
        var read = conn.CreateCommand($"""
                                       select pg_advisory_xact_lock(hashtextextended(:lock, 0));
                                       select server, owner, running, wanted, granted, max_per_database, max_per_server from {table}
                                       where server = '{Limits}' or (server = :server and owner <> :owner and expires > clock_timestamp());
                                       """, tx)
            .With("lock", $"{table}:{claim.Server}", NpgsqlDbType.Varchar)
            .With("server", claim.Server, NpgsqlDbType.Varchar)
            .With("owner", claim.Owner, NpgsqlDbType.Uuid);

        var limits = new ProjectionBuildLimits(null, null);
        var others = new List<ProjectionBuildClaim>();
        await using (read.ConfigureAwait(false))
        await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            await reader.NextResultAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (reader.GetString(0) == Limits)
                {
                    limits = readLimits(reader, 5);
                }
                else
                {
                    others.Add(new ProjectionBuildClaim(reader.GetString(0), reader.GetGuid(1), reader.GetInt32(2),
                        reader.GetInt32(3), reader.GetInt32(4)));
                }
            }
        }

        var slots = ProjectionBuildGrant.SlotsFor(limits.PerDatabaseServer ?? defaultLimit, claim, others);

        await using var write = conn.CreateCommand(claim.Wanted > 0
                ? $"""
                   delete from {table} where server = :server and owner <> :owner and expires <= clock_timestamp();
                   insert into {table} (server, owner, running, wanted, granted, expires)
                   values (:server, :owner, :running, :wanted, :granted, clock_timestamp() + :lease)
                   on conflict (server, owner) do update
                   set running = excluded.running, wanted = excluded.wanted, granted = excluded.granted, expires = excluded.expires;
                   """
                : $"delete from {table} where server = :server and (owner = :owner or expires <= clock_timestamp())", tx)
            .With("server", claim.Server, NpgsqlDbType.Varchar)
            .With("owner", claim.Owner, NpgsqlDbType.Uuid);

        if (claim.Wanted > 0)
        {
            write.With("running", claim.Running, NpgsqlDbType.Integer)
                .With("wanted", claim.Wanted, NpgsqlDbType.Integer)
                .With("granted", slots ?? 0, NpgsqlDbType.Integer)
                .With("lease", lease, NpgsqlDbType.Interval);
        }

        await write.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);

        return new ProjectionBuildGrant(slots, limits);
    }

    public async Task<ProjectionBuildLimits> FetchLimitsAsync(CancellationToken token)
    {
        var home = await _rollouts.FindReadyHomeAsync(token).ConfigureAwait(false);
        await using var conn = home.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var command = conn.CreateCommand(
            $"select max_per_database, max_per_server from {table} where server = '{Limits}'");
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? readLimits(reader, 0)
            : new ProjectionBuildLimits(null, null);
    }

    public async Task SetLimitsAsync(ProjectionBuildLimits limits, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var home = await _rollouts.FindReadyHomeAsync(token).ConfigureAwait(false);
        await using var conn = home.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var command = conn.CreateCommand($"""
                                                      insert into {table} (server, owner, running, wanted, granted, max_per_database, max_per_server)
                                                      values ('{Limits}', :owner, 0, 0, 0, :database, :perserver)
                                                      on conflict (server, owner) do update
                                                      set max_per_database = excluded.max_per_database, max_per_server = excluded.max_per_server
                                                      """)
            .With("owner", Guid.Empty, NpgsqlDbType.Uuid)
            .With("database", limits.PerDatabase, NpgsqlDbType.Integer)
            .With("perserver", limits.PerDatabaseServer, NpgsqlDbType.Integer);

        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static ProjectionBuildLimits readLimits(System.Data.Common.DbDataReader reader, int column) =>
        new(reader.IsDBNull(column) ? null : reader.GetInt32(column),
            reader.IsDBNull(column + 1) ? null : reader.GetInt32(column + 1));
}
