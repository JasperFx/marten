#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten.Events.Schema;
using Marten.Storage;
using Npgsql;
using Weasel.Postgresql;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: creating or removing the partitions of a tenant while projections have copies. Marten finds a partition
///     by the name of its table, and between a switch and the end of <see cref="PartitionFollower" /> that name belongs to
///     the partition of the table that went out. So every partition follows first, and no switch happens in between.
/// </summary>
/// <remarks>
///     The tables that are not live get the same change. A tenant that is missing there would stop the copy, and the data of
///     a removed one must not stay behind in it.
/// </remarks>
internal sealed class TenantChange: IAsyncDisposable
{
    private static readonly TimeSpan TimeToFollow = TimeSpan.FromSeconds(10);
    private static readonly TablePlace[] NotLive = [TablePlace.Shadow, TablePlace.Retired];

    private readonly MartenDatabase _database;
    private readonly NpgsqlConnection _connection;
    private readonly IReadOnlyList<CopiedTables> _copies;

    private TenantChange(MartenDatabase database, NpgsqlConnection connection, IReadOnlyList<CopiedTables> copies)
    {
        _database = database;
        _connection = connection;
        _copies = copies;
    }

    /// <summary>The tables of one copy, as they were recorded when it was made.</summary>
    internal sealed record CopiedTables(string ProjectionName, int Version, IReadOnlyList<SwitchoverTable> Tables, bool Following);

    // Shared for whoever changes tenants, exclusive for the transaction of a switch
    private static string lockKey(string eventSchema) => $"pg_catalog.hashtextextended({Sql.Literal("marten-switchover:" + eventSchema)}, 0)";

    /// <summary>In the transaction of a switch: waits for a change of the tenants, as long as the lock timeout says.</summary>
    public static string KeepOut(string eventSchema) => $"select pg_catalog.pg_advisory_xact_lock({lockKey(eventSchema)})";

    /// <returns>Null when this store doesn't use the switchover.</returns>
    public static async Task<TenantChange?> BeginAsync(PostgresqlDatabase database, CancellationToken token)
    {
        if (database is not MartenDatabase marten || !marten.Options.Projections.EnableSwitchover) return null;

        var eventSchema = marten.Options.EventGraph.DatabaseSchemaName;
        var connection = marten.CreateConnection();
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(false);
            var catalog = new TableCatalog(connection, null, token);
            await catalog.ExecuteAsync("set search_path = ''").ConfigureAwait(false);
            await catalog.ExecuteAsync($"select pg_catalog.pg_advisory_lock_shared({lockKey(eventSchema)})").ConfigureAwait(false);

            var copies = await ReadAsync(catalog, eventSchema).ConfigureAwait(false);
            var findings = new SwitchFindings();
            foreach (var copy in copies.Where(x => x.Following))
            {
                if (await FollowAsync(connection, eventSchema, copy, marten.Options.Projections.Switchover, TimeToFollow, findings, token).ConfigureAwait(false) > 0)
                {
                    throw new InvalidOperationException(
                        $"Projection {copy.ProjectionName} was switched to its new tables a moment ago, and their partitions are still being moved. Try to change the tenants again. {findings.Notices[^1].Message}");
                }
            }

            return new TenantChange(marten, connection, copies);
        }
        catch
        {
            await closeAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The copies in this database. None when its tables have not been created yet.</summary>
    public static async Task<IReadOnlyList<CopiedTables>> ReadAsync(TableCatalog catalog, string eventSchema)
    {
        var copies = Sql.Name(eventSchema, ProjectionCopiesTable.Name);
        if (!await catalog.ScalarAsync<bool>("select pg_catalog.to_regclass($1) is not null", copies).ConfigureAwait(false)) return [];

        return await catalog.QueryAsync($"select projection_name, version, tables::text, following from {copies} order by projection_name, version",
            r => new CopiedTables(r.GetString(0), r.GetInt32(1), SwitchoverGroup.TablesFromJson(r.GetString(2)), r.GetBoolean(3))).ConfigureAwait(false);
    }

    /// <summary>Moves the partitions that a switch left behind, and notes it when none is left.</summary>
    /// <returns>How many are left.</returns>
    public static async Task<int> FollowAsync(NpgsqlConnection connection, string eventSchema, CopiedTables copy, SwitchoverSettings options,
        TimeSpan timeLimit, SwitchFindings findings, CancellationToken token)
    {
        var left = await new PartitionFollower(copy.Tables, options).FollowAsync(connection, timeLimit, findings, token).ConfigureAwait(false);
        if (left == 0)
        {
            await new TableCatalog(connection, null, token).ExecuteAsync(
                $"update {Sql.Name(eventSchema, ProjectionCopiesTable.Name)} set following = false where projection_name = $1 and version = $2 and following",
                copy.ProjectionName, copy.Version).ConfigureAwait(false);
        }

        return left;
    }

    /// <summary>
    ///     Drops every copy and every table that a switch left behind, with their records. For the methods that empty the
    ///     whole database: a copy of what was there before would only bring it back. The generations stay, because a running
    ///     node may still have one.
    /// </summary>
    public static async Task RemoveAllCopiesAsync(MartenDatabase database, CancellationToken token)
    {
        await using var change = await BeginAsync(database, token).ConfigureAwait(false);
        if (change == null || change._copies.Count == 0) return;

        var eventSchema = database.Options.EventGraph.DatabaseSchemaName;
        foreach (var copy in change._copies)
        {
            var builder = new CopyTableBuilder(database.Options, copy.Tables);
            foreach (var place in NotLive) await builder.DropAsync(change._connection, place, database.Options.Projections.Switchover, token).ConfigureAwait(false);
        }

        await new TableCatalog(change._connection, null, token).ExecuteAsync(
            $"delete from {Sql.Name(eventSchema, EventProgressionTable.Name)} where pg_catalog.strpos(name, '{ProgressionRows.CopySuffix}:') > 0; " +
            $"delete from {Sql.Name(eventSchema, RebuildQueueTable.Name)} where pg_catalog.strpos(shard_name, '{ProgressionRows.CopySuffix}:') > 0; " +
            $"delete from {Sql.Name(eventSchema, RebuildPlanTable.Name)} where pg_catalog.strpos(shard_name, '{ProgressionRows.CopySuffix}:') > 0; " +
            $"delete from {Sql.Name(eventSchema, ProjectionCopyShardsTable.Name)}; delete from {Sql.Name(eventSchema, ProjectionCopiesTable.Name)}").ConfigureAwait(false);
    }

    /// <summary>The live tables have the partitions of the new tenants. Now the others get them.</summary>
    public async Task AddedAsync(CancellationToken token)
    {
        foreach (var copy in _copies)
        {
            var builder = new CopyTableBuilder(_database.Options, copy.Tables);
            foreach (var place in NotLive) await builder.AddMissingPartitionsAsync(_connection, place, token).ConfigureAwait(false);
        }
    }

    /// <summary>The live tables no longer have the partitions of the removed tenants. Now the others lose them.</summary>
    public async Task RemovedAsync(CancellationToken token)
    {
        foreach (var copy in _copies)
        {
            var builder = new CopyTableBuilder(_database.Options, copy.Tables);
            foreach (var place in NotLive)
            {
                await builder.DropPartitionsThatLiveHasNotAsync(_connection, place, _database.Options.Projections.Switchover, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Deletes the documents of one tenant from the tables that are not live, as they are deleted from the live ones.</summary>
    /// <param name="andWithoutTenant">Also everything in a table without a tenant id, because the database is the tenant's own.</param>
    public async Task DeleteDocumentsAsync(string tenantId, bool andWithoutTenant, CancellationToken token)
    {
        var catalog = new TableCatalog(_connection, null, token);
        foreach (var copy in _copies)
        {
            foreach (var place in NotLive)
            {
                foreach (var table in (await catalog.MembersAsync(copy.Tables, place).ConfigureAwait(false)).Where(x => x.IsRoot))
                {
                    if (await catalog.ScalarAsync<bool>("select exists (select 1 from pg_catalog.pg_attribute where attrelid = $1 and attname = 'tenant_id' and not attisdropped)", table.Oid).ConfigureAwait(false))
                    {
                        await catalog.ExecuteAsync($"delete from {table.QualifiedName} where tenant_id = $1", tenantId).ConfigureAwait(false);
                    }
                    else if (andWithoutTenant)
                    {
                        await catalog.ExecuteAsync($"delete from {table.QualifiedName}").ConfigureAwait(false);
                    }
                }
            }
        }
    }

    public async ValueTask DisposeAsync() => await closeAsync(_connection).ConfigureAwait(false);

    // Ends the session's lock whatever happens to the connection in the pool
    private static async Task closeAsync(NpgsqlConnection connection)
    {
        if (connection.FullState == System.Data.ConnectionState.Open)
        {
            try
            {
                await new TableCatalog(connection, null, CancellationToken.None).ExecuteAsync("select pg_catalog.pg_advisory_unlock_all(); reset search_path").ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
                // The connection is broken, and the lock went with it
            }
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
