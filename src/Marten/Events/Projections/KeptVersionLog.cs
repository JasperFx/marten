#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten.Events.Schema;
using Marten.Storage;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: one version of a projection that kept a prior version, in one database.
/// </summary>
/// <param name="ProjectionName"></param>
/// <param name="Version">The version that is built to take over</param>
/// <param name="PriorVersion">The version that is served meanwhile</param>
/// <param name="HasCaughtUp">Whether <paramref name="Version" /> has caught up with the prior version once</param>
internal sealed record KeptVersion(string ProjectionName, uint Version, uint PriorVersion, bool HasCaughtUp);

/// <summary>
///     marten#6420: all the durable state that keeping a prior version needs. It is separate from everything that uses
///     it, so that it can become part of the rollout state of a projection version when that exists.
/// </summary>
internal interface IKeptVersionLog
{
    /// <summary>
    ///     What earlier and current releases recorded for these projections in a database. Empty when none of them ever
    ///     kept a prior version.
    /// </summary>
    Task<IReadOnlyList<KeptVersion>> FetchAsync(IMartenDatabase database, IReadOnlyCollection<string> projectionNames,
        CancellationToken token);

    /// <summary>
    ///     Record that a version is served while another one is built. Does nothing when that is recorded already.
    /// </summary>
    Task RecordAsync(IMartenDatabase database, KeptProjection projection, CancellationToken token);

    /// <summary>
    ///     Record that the version that is built has caught up. That stays so when it falls behind for a moment.
    /// </summary>
    Task MarkCaughtUpAsync(IMartenDatabase database, string projectionName, uint version, CancellationToken token);

    /// <summary>
    ///     The version is going to be rebuilt in the transaction of this session, so it is not caught up any more.
    /// </summary>
    void ForgetCaughtUp(IDocumentOperations operations, string projectionName, uint version);
}

internal sealed class KeptVersionLog: IKeptVersionLog
{
    private readonly string _table;

    public KeptVersionLog(EventGraph events)
    {
        _table = $"{events.DatabaseSchemaName}.{KeptProjectionVersionTable.Name}";
    }

    public async Task<IReadOnlyList<KeptVersion>> FetchAsync(IMartenDatabase database,
        IReadOnlyCollection<string> projectionNames, CancellationToken token)
    {
        await using var conn = database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);

        // A release that keeps no prior version does not have the table in its schema, and most databases never had it
        await using var exists = conn.CreateCommand("select to_regclass(@table) is not null");
        exists.Parameters.AddWithValue("table", _table);
        if (!(bool)(await exists.ExecuteScalarAsync(token).ConfigureAwait(false))!) return [];

        await using var command = conn.CreateCommand(
            $"select projection_name, version, prior_version, caught_up_at is not null from {_table} where projection_name = any(@names)");
        command.Parameters.AddWithValue("names", NpgsqlDbType.Array | NpgsqlDbType.Varchar, projectionNames.ToArray());

        var versions = new List<KeptVersion>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            versions.Add(new KeptVersion(reader.GetString(0), checked((uint)reader.GetInt64(1)),
                checked((uint)reader.GetInt64(2)), reader.GetBoolean(3)));
        }

        return versions;
    }

    public Task RecordAsync(IMartenDatabase database, KeptProjection projection, CancellationToken token)
    {
        return executeAsync(database,
            $"insert into {_table} as t (projection_name, version, prior_version) values (@name, @version, @prior) " +
            "on conflict (projection_name, version) do update set prior_version = excluded.prior_version, caught_up_at = null " +
            "where t.prior_version <> excluded.prior_version",
            projection.Name, projection.Version, projection.PriorVersion, token);
    }

    public Task MarkCaughtUpAsync(IMartenDatabase database, string projectionName, uint version,
        CancellationToken token)
    {
        return executeAsync(database,
            $"update {_table} set caught_up_at = transaction_timestamp() where projection_name = @name and version = @version and caught_up_at is null",
            projectionName, version, null, token);
    }

    public void ForgetCaughtUp(IDocumentOperations operations, string projectionName, uint version)
    {
        operations.QueueSqlCommand(
            $"update {_table} set caught_up_at = null where projection_name = ? and version = ?", projectionName,
            (long)version);
    }

    private static async Task executeAsync(IMartenDatabase database, string sql, string name, uint version,
        uint? priorVersion, CancellationToken token)
    {
        await using var conn = database.CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        await using var command = conn.CreateCommand(sql);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("version", (long)version);
        if (priorVersion is { } prior) command.Parameters.AddWithValue("prior", (long)prior);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
