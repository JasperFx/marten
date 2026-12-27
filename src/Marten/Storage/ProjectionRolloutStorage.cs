#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using Npgsql;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Storage;

/// <summary>
/// #6420: the rollout states of the whole store, in the <see cref="ProjectionRolloutTable" /> of one database.
/// <see cref="ProjectionRollouts" /> is what reads and writes it.
/// </summary>
/// <remarks>
/// Every node of every release that runs at the same time has to come to the same database, without asking the others.
/// That is the master database of a tenancy that has one, the default database otherwise, and the first database that
/// was registered when there is no default. Adding a database changes none of these.
/// </remarks>
internal sealed class ProjectionRolloutStorage: IProjectionRolloutStorage
{
    private const string Columns =
        "name, version, scope, state, prior_version, behind, detail, state_since, last_updated";

    // The batch as rows, in the order of the key: two batches that touch the same rows then never deadlock. It ends with
    // the time of each record, twice: for state_since and last_updated. What was observed before it is written has the
    // time of the observation, but never one after now, because that comes from another clock when there was no table yet
    private const string Batch =
        """
        select name, version, scope, state, prior_version, behind, detail, observed as state_since, observed as last_updated
        from (select name, version, scope, state, prior_version, behind, detail, least(observed_at, clock_timestamp()) as observed
              from unnest(:names, :versions, :scopes, :states, :priors, :behinds, :details, :observed)
                  as record(name, version, scope, state, prior_version, behind, detail, observed_at)) as record
        order by name, version, scope
        """;

    private readonly StoreOptions _options;
    private PostgresqlDatabase? _home;
    private volatile bool _ensured;

    public ProjectionRolloutStorage(StoreOptions options)
    {
        _options = options;
    }

    private string table => $"{_options.EventGraph.DatabaseSchemaName}.{ProjectionRolloutTable.Name}";

    internal async ValueTask<PostgresqlDatabase> FindHomeAsync()
        => _home ??= _options.Tenancy switch
        {
            ITenancyWithMasterDatabase master => master.TenantDatabase,
            StaticMultiTenancy { Default: null } many => many.FirstDatabase,
            { Default.Database: PostgresqlDatabase database } => database,
            // Somebody else's tenancy without a default. The order it returns them in may be any
            var other => (await other.BuildDatabases().ConfigureAwait(false)).OfType<PostgresqlDatabase>()
                .MinBy(x => x.Identifier, StringComparer.Ordinal)
        } ?? throw new InvalidOperationException(
            "This store has no database yet, so there is no place for the rollout state of its projections");

    /// <summary>
    /// The home database, with the tables of this store in it. For what else is kept once for the whole store.
    /// </summary>
    internal async ValueTask<PostgresqlDatabase> FindReadyHomeAsync(CancellationToken token)
    {
        var home = await FindHomeAsync().ConfigureAwait(false);
        await ensureStorageAsync(home, token).ConfigureAwait(false);
        return home;
    }

    /// <remarks>
    /// Creates nothing: a node reads this when it starts, and most stores have nothing in it. A missing table answers
    /// with nothing, because a schema that was not migrated yet can't hold a state either.
    /// </remarks>
    public async Task<ProjectionRolloutSnapshot> FetchAsync(CancellationToken token)
    {
        var home = await FindHomeAsync().ConfigureAwait(false);
        await using var conn = home.CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            // The time comes with it, also when there is nothing else
            await using var command = conn.CreateCommand(
                $"select clock_timestamp(), {Columns} from (values (1)) as one left join {table} on true");
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var records = new List<ProjectionRolloutRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                now = await reader.GetFieldValueAsync<DateTimeOffset>(0, token).ConfigureAwait(false);
                if (!await reader.IsDBNullAsync(1, token).ConfigureAwait(false)) records.Add(read(reader));
            }

            return new ProjectionRolloutSnapshot(now, records);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UndefinedTable)
        {
            return new ProjectionRolloutSnapshot(DateTimeOffset.UtcNow, []);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // The row was read as a whole, so there is nothing left to wait for
    private static ProjectionRolloutRecord read(DbDataReader reader)
        => new(reader.GetString(1), (uint)reader.GetInt64(2), reader.GetString(3), reader.GetString(4))
        {
            PriorVersion = reader.IsDBNull(5) ? null : (uint)reader.GetInt64(5),
            Behind = reader.IsDBNull(6) ? null : reader.GetInt64(6),
            Detail = reader.IsDBNull(7) ? null : reader.GetString(7),
            StateSince = reader.GetFieldValue<DateTimeOffset>(8),
            LastUpdated = reader.GetFieldValue<DateTimeOffset>(9)
        };

    public async Task<bool> TryChangeStateAsync(ProjectionRolloutRecord record, string? expectedState,
        CancellationToken token)
    {
        var sql = expectedState == null
            ? $"insert into {table} ({Columns}) {Batch} on conflict (name, version, scope) do nothing"
            : $"""
               update {table} as stored
               set state = batch.state, prior_version = batch.prior_version, behind = batch.behind, detail = batch.detail,
                   state_since = case when stored.state = batch.state then stored.state_since else clock_timestamp() end,
                   last_updated = clock_timestamp()
               from ({Batch}) as batch
               where stored.name = batch.name and stored.version = batch.version and stored.scope = batch.scope and stored.state = :expected
               """;

        return await executeAsync(sql, [record], expectedState, token).ConfigureAwait(false) > 0;
    }

    /// <remarks>
    /// Another node can have written something newer since this was observed. That stays.
    /// </remarks>
    public Task WriteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
        => executeAsync($"""
                         insert into {table} as stored ({Columns})
                         {Batch}
                         on conflict (name, version, scope) do update
                         set state = excluded.state, prior_version = excluded.prior_version, behind = excluded.behind, detail = excluded.detail,
                             state_since = case when stored.state = excluded.state then stored.state_since else excluded.state_since end,
                             last_updated = excluded.last_updated
                         where stored.last_updated <= excluded.last_updated
                         """, records, null, token);

    public Task DeleteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
        => executeAsync(
            $"delete from {table} as stored using ({Batch}) as batch where stored.name = batch.name and stored.version = batch.version and stored.scope = batch.scope",
            records, null, token);

    /// <summary>
    /// Forget everything. Only for removing the whole store.
    /// </summary>
    internal async Task ClearAsync(CancellationToken token)
    {
        try
        {
            var home = await FindHomeAsync().ConfigureAwait(false);
            await using var conn = home.CreateConnection();
            await conn.OpenAsync(token).ConfigureAwait(false);
            await conn.CreateCommand($"delete from {table}").ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UndefinedTable)
        {
        }
    }

    private async Task<int> executeAsync(string sql, IReadOnlyList<ProjectionRolloutRecord> records, string? expected,
        CancellationToken token)
    {
        if (records.Count == 0) return 0;

        var home = await FindHomeAsync().ConfigureAwait(false);
        await ensureStorageAsync(home, token).ConfigureAwait(false);

        await using var conn = home.CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(sql)
                .With("names", records.Select(x => x.ProjectionName).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar)
                .With("versions", records.Select(x => (long)x.Version).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bigint)
                .With("scopes", records.Select(x => x.Scope).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar)
                .With("states", records.Select(x => x.State).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar)
                .With("priors", records.Select(x => (long?)x.PriorVersion).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bigint)
                .With("behinds", records.Select(x => x.Behind).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bigint)
                .With("details", records.Select(x => x.Detail).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar)
                .With("observed", records.Select(x => x.ObservedAt?.ToUniversalTime()).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.TimestampTz);

            if (expected != null) command.With("expected", expected, NpgsqlDbType.Varchar);

            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task ensureStorageAsync(PostgresqlDatabase home, CancellationToken token)
    {
        if (home is MartenDatabase database)
        {
            await database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);
            return;
        }

        if (_ensured) return;

        if (_options.Tenancy is SingleServerMultiTenancy)
        {
            if (_options.AutoCreateSchemaObjects != AutoCreate.None)
            {
                await home.ApplyAllConfiguredChangesToDatabaseAsync(_options.AutoCreateSchemaObjects, ct: token)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            // The tenancy migrates its own master database, under its own setting, before it reads its tenants from it
            await _options.Tenancy.BuildDatabases().ConfigureAwait(false);
        }

        _ensured = true;
    }
}
