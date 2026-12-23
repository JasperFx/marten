#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Postgresql;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: whether the version a projection's code moves to can be read instead of the prior version. That is
///     so from the moment it is within one batch of the prior version, for every tenant and in every database.
/// </summary>
internal sealed class ProjectionVersionReadiness
{
    // Another node may start a rebuild of the version, which makes it incomplete again
    private static readonly TimeSpan RefreshAfter = 10.Seconds();

    private readonly DocumentStore _store;
    private readonly IKeptVersionLog _log;
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<bool>> _refreshing = new(StringComparer.OrdinalIgnoreCase);

    public ProjectionVersionReadiness(DocumentStore store, IKeptVersionLog log)
    {
        _store = store;
        _log = log;
    }

    private readonly record struct Known(bool IsReady, long At);

    private TimeProvider time => _store.Options.Events.TimeProvider;

    /// <summary>
    ///     The answer without waiting for the database: the last one that is known, and "no" before there is one. Finds
    ///     out again in the background when that answer is old.
    /// </summary>
    public bool IsKnownToBeReady(KeptProjection projection)
    {
        if (_known.TryGetValue(projection.Name, out var known) && !isOld(known)) return known.IsReady;

        _ = refreshInBackgroundAsync(projection);

        return known.IsReady;
    }

    public ValueTask<bool> IsReadyAsync(KeptProjection projection, CancellationToken token)
    {
        // Only "yes" is worth remembering. A caller that is told "no" stops there, and wants to know as soon as it changes
        return _known.TryGetValue(projection.Name, out var known) && known.IsReady && !isOld(known)
            ? new ValueTask<bool>(true)
            : new ValueTask<bool>(refreshAsync(projection).WaitAsync(token));
    }

    /// <summary>
    ///     This node starts a rebuild of the version
    /// </summary>
    public void Forget(string projectionName) => _known.TryRemove(projectionName, out _);

    private bool isOld(Known known) => time.GetElapsedTime(known.At) > RefreshAfter;

    private async Task refreshInBackgroundAsync(KeptProjection projection)
    {
        try
        {
            await refreshAsync(projection).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The caller reads the version it knows to be complete, and the next one tries again
            _store.Options.LogFactory?.CreateLogger<ProjectionVersionReadiness>()
                .LogWarning(e, "Could not find out whether version {Version} of projection {Name} has caught up",
                    projection.Version, projection.Name);
        }
    }

    // One at a time for a projection, whoever asks
    private Task<bool> refreshAsync(KeptProjection projection)
    {
        lock (_refreshing)
        {
            if (_refreshing.TryGetValue(projection.Name, out var running) && !running.IsCompleted) return running;

            return _refreshing[projection.Name] = Task.Run(() => askEveryDatabaseAsync(projection));
        }
    }

    private async Task<bool> askEveryDatabaseAsync(KeptProjection projection)
    {
        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        var answers = new ConcurrentBag<bool>();

        await Parallel.ForEachAsync(databases, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (database, token) => answers.Add(await HasCaughtUpInAsync(database, projection, token)
                .ConfigureAwait(false))).ConfigureAwait(false);

        var ready = answers.All(x => x);
        _known[projection.Name] = new Known(ready, time.GetTimestamp());
        return ready;
    }

    private async Task<bool> HasCaughtUpInAsync(IMartenDatabase database, KeptProjection projection,
        CancellationToken token)
    {
        var recorded = (await _log.FetchAsync(database, [projection.Name], token).ConfigureAwait(false))
            .FirstOrDefault(x => x.Version == projection.Version && x.PriorVersion == projection.PriorVersion);

        if (recorded is { HasCaughtUp: true }) return true;

        if (recorded == null)
        {
            // A database that was added or wiped since the store started
            await database.EnsureStorageExistsAsync(typeof(JasperFx.Events.IEvent), token).ConfigureAwait(false);
            await _log.RecordAsync(database, projection, token).ConfigureAwait(false);
        }

        return await CatchesUpInAsync(database, projection.Name, projection.Version, projection.PriorVersion,
            projection.Options.BatchSize, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Compare the progress of two versions in one database now, and record it when the new version has caught up.
    /// </summary>
    public async Task<bool> CatchesUpInAsync(IMartenDatabase database, string projectionName, uint version,
        uint priorVersion, int smallDistance, CancellationToken token)
    {
        var progress = new Dictionary<ShardName, long>();
        bool hasEvents;

        await using (var conn = database.CreateConnection())
        {
            await conn.OpenAsync(token).ConfigureAwait(false);

            await using var command = conn.CreateCommand(
                $"select name, last_seq_id from {_store.Options.EventGraph.ProgressionTable} where starts_with(name, @prefix)");
            command.Parameters.AddWithValue("prefix", projectionName + ":");

            await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (ShardName.TryParse(reader.GetString(0), out var shard) && shard != null &&
                        shard.Name.EqualsIgnoreCase(projectionName))
                    {
                        progress[shard] = await reader.IsDBNullAsync(1, token).ConfigureAwait(false) ? 0 : reader.GetInt64(1);
                    }
                }
            }

            await using var events = conn.CreateCommand(
                $"select exists(select 1 from {_store.Options.EventGraph.DatabaseSchemaName}.mt_events)");
            hasEvents = (bool)(await events.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }

        if (!HasCaughtUp(progress, version, priorVersion, smallDistance, hasEvents)) return false;

        await _log.MarkCaughtUpAsync(database, projectionName, version, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    ///     Every shard of the prior version, which is one for each tenant when events are partitioned by tenant, has a
    ///     shard of the new version that is at most a small distance behind it.
    /// </summary>
    internal static bool HasCaughtUp(IReadOnlyDictionary<ShardName, long> progress, uint version, uint priorVersion,
        int smallDistance, bool hasEvents)
    {
        var ahead = progress.Where(x => x.Key.Version == priorVersion).ToArray();

        // The prior version did not get anywhere here, so its progress says nothing unless there is nothing to do
        if (ahead.Length == 0) return !hasEvents;

        var behind = progress.Where(x => x.Key.Version == version)
            .ToDictionary(x => (x.Key.ShardKey, x.Key.TenantId), x => x.Value);

        // A row for the whole store is a leftover from before the store was partitioned by tenant when there are tenants
        if (ahead.Any(x => x.Key.TenantId != null)) ahead = ahead.Where(x => x.Key.TenantId != null).ToArray();

        return ahead.All(x =>
            x.Value - behind.GetValueOrDefault((x.Key.ShardKey, x.Key.TenantId)) <= smallDistance &&
            behind.ContainsKey((x.Key.ShardKey, x.Key.TenantId)));
    }
}
