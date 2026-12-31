#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections.Definitions;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Exceptions;
using Npgsql;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Storage;

/// <summary>
/// marten#6006: this database's stored projection definitions, over <see cref="ProjectionDefinitionsTable" />.
/// The rules for what a row means are JasperFx's <see cref="StoredProjectionDefinition" />; this is only the
/// reading and the writing. Nothing here is called unless the store tracks definitions
/// (<see cref="ProjectionOptions.TrackDefinitions" />).
/// </summary>
public partial class MartenDatabase
{
    private const string DefinitionColumns =
        "name, version, clean::text, current::text, history::text, registered_by, revision, created_at, changed_at, clean_at";

    private string definitionsTable => $"{Options.EventGraph.DatabaseSchemaName}.{ProjectionDefinitionsTable.Name}";

    /// <summary>
    /// marten#6006: what this database has stored for every projection name and version, and whether the documents
    /// of each are a mix of two definitions. Empty when the store does not track definitions, and when the table
    /// has not been created yet.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionDefinitionState>> FetchProjectionDefinitionsAsync(
        CancellationToken token = default)
    {
        return await fetchProjectionDefinitionsAsync(true, token).ConfigureAwait(false);
    }

    /// <summary>
    /// marten#5247: the same, without creating or migrating anything. For a report that a build makes before it is
    /// deployed, on a database that another build is still using.
    /// </summary>
    internal Task<IReadOnlyList<ProjectionDefinitionState>> ReadProjectionDefinitionsAsItIsAsync(CancellationToken token)
        => fetchProjectionDefinitionsAsync(false, token);

    /// <summary>
    /// jasperfx#1569: the same rows as <see cref="FetchProjectionDefinitionsAsync" />, for a monitoring tool that reads
    /// them through <see cref="IEventStore.FetchRecordedProjectionDefinitionsAsync" />. It creates and migrates nothing.
    /// </summary>
    public async Task<IReadOnlyList<RecordedProjectionDefinition>> ReadRecordedProjectionDefinitionsAsync(
        CancellationToken token = default)
    {
        var states = await ReadProjectionDefinitionsAsItIsAsync(token).ConfigureAwait(false);
        return states.Select(x => new RecordedProjectionDefinition(x.DatabaseIdentifier, x.Name, x.Version, x.Stored,
            x.RegisteredBy, x.CreatedAt, x.ChangedAt, x.CleanAt)).ToArray();
    }

    private async Task<IReadOnlyList<ProjectionDefinitionState>> fetchProjectionDefinitionsAsync(bool migrate,
        CancellationToken token)
    {
        if (Options.Projections.DefinitionTracking == null) return [];

        IReadOnlyList<StoredDefinitionRow> rows;
        try
        {
            rows = await readDefinitionsAsync(null, null, token, migrate).ConfigureAwait(false);
        }
        catch (ProjectionDefinitionStorageMissingException)
        {
            return [];
        }

        var states = new List<ProjectionDefinitionState>(rows.Count);
        foreach (var row in rows) states.Add(row.State);
        return states;
    }

    /// <summary>
    /// One stored row, or null when there is none, or when the table does not exist.
    /// </summary>
    internal async Task<StoredDefinitionRow?> ReadProjectionDefinitionAsync(string name, uint version,
        CancellationToken token)
    {
        var rows = await readDefinitionsAsync(name, version, token).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Every stored row of one projection name, whatever its version.
    /// </summary>
    internal Task<IReadOnlyList<StoredDefinitionRow>> ReadProjectionDefinitionsAsync(string name,
        CancellationToken token)
        => readDefinitionsAsync(name, null, token);

    private async Task<IReadOnlyList<StoredDefinitionRow>> readDefinitionsAsync(string? name, uint? version,
        CancellationToken token, bool migrate = true)
    {
        if (migrate) await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var rows = new List<StoredDefinitionRow>();

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand();
            var sql = $"select {DefinitionColumns} from {definitionsTable}";
            if (name != null)
            {
                sql += " where name = :name";
                command.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, name);

                if (version.HasValue)
                {
                    sql += " and version = :version";
                    command.Parameters.AddWithValue("version", NpgsqlDbType.Integer, (int)version.Value);
                }
            }

            command.CommandText = sql + " order by name, version";

            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var stored = StoredProjectionDefinition.FromJson(
                    await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<string>(3, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<string>(4, token).ConfigureAwait(false));

                var state = new ProjectionDefinitionState(
                    Identifier,
                    await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                    (uint)await reader.GetFieldValueAsync<int>(1, token).ConfigureAwait(false),
                    stored,
                    await reader.IsDBNullAsync(5, token).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<string>(5, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<DateTimeOffset>(8, token).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<DateTimeOffset>(9, token).ConfigureAwait(false));

                rows.Add(new StoredDefinitionRow(state,
                    await reader.GetFieldValueAsync<int>(6, token).ConfigureAwait(false)));
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // The store tracks definitions and this database has not been migrated since it started to
            logMissingEventStorage(e, nameof(FetchProjectionDefinitionsAsync));
            throw new ProjectionDefinitionStorageMissingException(Identifier, e);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return rows;
    }

    /// <summary>
    /// Store the first definition seen for a projection name and version. False when another node stored one
    /// first, and the caller reads and compares again.
    /// </summary>
    internal async Task<bool> TryInsertProjectionDefinitionAsync(StoredProjectionDefinition stored,
        string? registeredBy, CancellationToken token)
    {
        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                $"insert into {definitionsTable} (name, version, scheme, clean, current, history, registered_by) values (:name, :version, :scheme, :clean, :current, :history, :registered_by) on conflict (name, version) do nothing");

            bindDefinition(command, stored, registeredBy);

            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Replace a stored row, if nothing has written it since it was read. False when another node did, and the
    /// caller reads and compares again.
    /// </summary>
    /// <param name="read">The row as it was read.</param>
    /// <param name="stored">The state to store.</param>
    /// <param name="registeredBy">Who is writing, when the current definition changes. Null keeps what is stored.</param>
    internal async Task<bool> TryUpdateProjectionDefinitionAsync(StoredDefinitionRow read,
        StoredProjectionDefinition stored, string? registeredBy, CancellationToken token)
    {
        // Not for a row that only gets the components it was recorded without: nothing changed at this moment
        var currentChanged = !stored.Current.IsSameAs(read.State.Stored.Current);
        var cleanChanged = !stored.Clean.IsSameAs(read.State.Stored.Clean);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                $"update {definitionsTable} set scheme = :scheme, clean = :clean, current = :current, history = :history, " +
                "registered_by = coalesce(:registered_by, registered_by), revision = revision + 1, " +
                "changed_at = case when :current_changed then transaction_timestamp() else changed_at end, " +
                "clean_at = case when :clean_changed then transaction_timestamp() else clean_at end " +
                "where name = :name and version = :version and revision = :revision");

            bindDefinition(command, stored, currentChanged ? registeredBy : null);
            command.Parameters.AddWithValue("current_changed", NpgsqlDbType.Boolean, currentChanged);
            command.Parameters.AddWithValue("clean_changed", NpgsqlDbType.Boolean, cleanChanged);
            command.Parameters.AddWithValue("revision", NpgsqlDbType.Integer, read.Revision);

            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Does this database hold any event of these types? Null when the answer did not come back within
    /// <paramref name="timeout" />: without <c>opts.Events.EnableEventTypeIndex</c> the question is a scan of
    /// <c>mt_events</c>, and it is asked while a shard starts.
    /// </summary>
    internal async Task<bool?> AnyEventsOfTypesAsync(string[] eventTypeNames, TimeSpan timeout,
        CancellationToken token)
    {
        if (eventTypeNames.Length == 0) return false;

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                $"select exists (select 1 from {Options.EventGraph.DatabaseSchemaName}.mt_events where type = any(:types))");
            command.Parameters.AddWithValue("types", NpgsqlDbType.Array | NpgsqlDbType.Varchar, eventTypeNames);
            command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));

            return (bool)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }
        catch (Exception e) when (!token.IsCancellationRequested && isTimeout(e))
        {
            return null;
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            // No events table, no events
            return false;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static bool isTimeout(Exception e)
    {
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is TimeoutException) return true;
            if (current is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }) return true;
        }

        return false;
    }

    private static void bindDefinition(NpgsqlCommand command, StoredProjectionDefinition stored, string? registeredBy)
    {
        command.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, stored.Current.Name);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Integer, (int)stored.Current.Version);
        command.Parameters.AddWithValue("scheme", NpgsqlDbType.Integer, stored.Current.Scheme);
        command.Parameters.AddWithValue("clean", NpgsqlDbType.Jsonb, stored.Clean.ToJson());
        command.Parameters.AddWithValue("current", NpgsqlDbType.Jsonb, stored.Current.ToJson());
        command.Parameters.AddWithValue("history", NpgsqlDbType.Jsonb, stored.HistoryToJson());
        command.Parameters.Add(new NpgsqlParameter("registered_by", NpgsqlDbType.Varchar)
        {
            Value = (object?)registeredBy ?? DBNull.Value
        });
    }
}

/// <summary>
/// A stored definition row as it was read, with the revision the next write has to find unchanged.
/// </summary>
internal sealed record StoredDefinitionRow(ProjectionDefinitionState State, int Revision);

/// <summary>
/// marten#6006: the store tracks projection definitions and this database has no
/// <c>mt_projection_definitions</c> table: the schema has not been migrated since tracking was turned on, and
/// the store does not create schema objects by itself.
/// </summary>
internal sealed class ProjectionDefinitionStorageMissingException: MartenException
{
    public ProjectionDefinitionStorageMissingException(string databaseIdentifier, Exception inner): base(
        $"Projection definitions are tracked, but database '{databaseIdentifier}' has no {ProjectionDefinitionsTable.Name} table. Apply the schema migration.",
        inner)
    {
        DatabaseIdentifier = databaseIdentifier;
    }

    public string DatabaseIdentifier { get; }
}
