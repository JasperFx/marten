#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Schema;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;

namespace Marten.Storage;

/// <summary>
/// #6420: this database's copy of the projection rollout states, over <see cref="ProjectionRolloutTable" />.
/// <see cref="ProjectionRollouts" /> is what reads and writes it.
/// </summary>
public partial class MartenDatabase
{
    private string rolloutTable => $"{Options.EventGraph.DatabaseSchemaName}.{ProjectionRolloutTable.Name}";

    /// <summary>
    /// Every rollout state stored in this database.
    /// </summary>
    /// <remarks>
    /// A missing <c>mt_event_projection_rollouts</c> answers with nothing rather than throwing, like the projection
    /// floors (#5511): a schema that has not been migrated yet can't hold a release either.
    /// </remarks>
    public async Task<IReadOnlyList<ProjectionRollout>> FetchProjectionRolloutsAsync(CancellationToken token = default)
    {
        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var rollouts = new List<ProjectionRollout>();
        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand($"select name, version, state, last_updated from {rolloutTable}");
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                rollouts.Add(new ProjectionRollout(
                    await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                    (uint)await reader.GetFieldValueAsync<long>(1, token).ConfigureAwait(false),
                    ProjectionRollout.ParseState(await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false)),
                    await reader.GetFieldValueAsync<DateTimeOffset>(3, token).ConfigureAwait(false)));
            }
        }
        catch (Exception e) when (isMissingEventStorage(e))
        {
            logMissingEventStorage(e, nameof(FetchProjectionRolloutsAsync));
            return [];
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return rollouts;
    }

    /// <summary>
    /// Store the state of one projection version only if none is stored yet. True when this call stored it.
    /// </summary>
    public async Task<bool> TryAddProjectionRolloutAsync(string projectionName, uint version,
        ProjectionRolloutState state, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        await EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        await using var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                    $"insert into {rolloutTable} (name, version, state) values (:name, :version, :state) on conflict (name, version) do nothing")
                .With("name", projectionName, NpgsqlDbType.Varchar)
                .With("version", (long)version, NpgsqlDbType.Bigint)
                .With("state", state.ToString(), NpgsqlDbType.Varchar);

            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
