#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten.Exceptions;
using Marten.Services;
using Marten.Storage;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: every projection of a store that keeps its prior version, and the sets sessions are bound to.
/// </summary>
internal sealed class ProjectionVersionSets
{
    private readonly DocumentStore _store;
    private readonly IKeptVersionLog _log;
    private readonly Dictionary<string, KeptProjection> _projections;
    private readonly Lock _lock = new();
    private ImHashMap<string, ProjectionVersionSet> _sets = ImHashMap<string, ProjectionVersionSet>.Empty;
    private Task? _started;

    public ProjectionVersionSets(DocumentStore store)
    {
        _store = store;
        _log = new KeptVersionLog(store.Options.EventGraph);
        Readiness = new ProjectionVersionReadiness(store, _log);
        _projections = store.Options.Projections.KeptProjections()
            .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
    }

    public ProjectionVersionReadiness Readiness { get; }

    /// <summary>
    ///     The set the daemon runs a shard with. Null for everything but the new version of a projection that keeps its
    ///     prior version.
    /// </summary>
    public ProjectionVersionSet? ForShard(ShardName shard)
    {
        return _projections.Count > 0 && _projections.TryGetValue(shard.Name, out var projection) &&
               shard.Version == projection.Version
            ? setOf([projection])
            : null;
    }

    /// <summary>
    ///     The set to rebuild a projection with, since a rebuild is of the version the code moves to. Null for a
    ///     projection that does not keep its prior version.
    /// </summary>
    public ProjectionVersionSet? ForRebuild(string projectionName)
    {
        return _projections.TryGetValue(projectionName, out var projection) ? setOf([projection]) : null;
    }

    /// <summary>
    ///     The projection that is rebuilt has incomplete data from the commit of this session on.
    /// </summary>
    public void RebuildStarts(IDocumentOperations operations, string projectionName)
    {
        if (!_projections.TryGetValue(projectionName, out var projection)) return;

        _log.ForgetCaughtUp(operations, projection.Name, projection.Version);
        Readiness.Forget(projection.Name);
    }

    /// <summary>
    ///     What a session that asks for certain versions works with. Null when that is the version that is served anyway.
    /// </summary>
    public ProjectionVersionSet? Select(IReadOnlyCollection<ProjectionVersionSelector> selectors)
    {
        var selected = new List<KeptProjection>();
        foreach (var selector in selectors)
        {
            if (_projections.TryGetValue(selector.ProjectionName, out var projection))
            {
                if (selected.Contains(projection))
                {
                    throw new ArgumentException(
                        $"There is more than one {nameof(ProjectionVersionSelector)} for projection '{projection.Name}'");
                }

                if (!selector.OnlyWhenReady || Readiness.IsKnownToBeReady(projection)) selected.Add(projection);
            }
            else if (!_store.Options.Projections.All.Any(x => x.Name.EqualsIgnoreCase(selector.ProjectionName)))
            {
                throw new ArgumentOutOfRangeException(nameof(selectors),
                    $"There is no projection '{selector.ProjectionName}'. The registered projections are {_store.Options.Projections.All.Select(x => x.Name).Join(", ")}");
            }
        }

        return selected.Count == 0 ? null : setOf(selected);
    }

    /// <summary>
    ///     Throw a <see cref="ProjectionVersionNotReadyException" /> for a version that has incomplete data.
    /// </summary>
    public async ValueTask AssertReadyAsync(ProjectionVersionSet set, CancellationToken token)
    {
        foreach (var projection in set.Projections)
        {
            if (!await Readiness.IsReadyAsync(projection, token).ConfigureAwait(false))
            {
                throw new ProjectionVersionNotReadyException(projection.Name, projection.Version,
                    projection.PriorVersion);
            }
        }
    }

    private ProjectionVersionSet setOf(IReadOnlyList<KeptProjection> projections)
    {
        var key = projections.Count == 1
            ? projections[0].Name
            : projections.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).Join("\n");

        if (_sets.TryFind(key, out var set)) return set;

        lock (_lock)
        {
            if (_sets.TryFind(key, out set)) return set;

            set = new ProjectionVersionSet(_store, projections);
            _sets = _sets.AddOrUpdate(key, set);
            return set;
        }
    }

    /// <summary>
    ///     Compare the versions in the code with what the databases have, once for a store: refuse a release that dropped
    ///     the version that is being served, find out what the tables of the prior versions look like, and record what
    ///     this release keeps. Does not touch the database for a store without versioned async aggregates.
    /// </summary>
    public Task StartAsync(CancellationToken token)
    {
        lock (_lock)
        {
            if (_started is null or { IsFaulted: true } or { IsCanceled: true })
            {
                _started = Task.Run(startAsync, CancellationToken.None);
            }

            return _started.WaitAsync(token);
        }
    }

    private async Task startAsync()
    {
        var versioned = _store.Options.Projections.All
            .Where(x => x is IAggregateProjection { Version: > 1, Lifecycle: ProjectionLifecycle.Async })
            .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);

        if (versioned.Count == 0) return;

        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        if (_projections.Count == 0 && !await hasEverKeptAsync(databases, versioned.Keys).ConfigureAwait(false)) return;

        var parallel = new ParallelOptions { MaxDegreeOfParallelism = 8 };

        await Parallel.ForEachAsync(databases, parallel, async (database, token) =>
        {
            var recorded = await _log.FetchAsync(database, versioned.Keys, token).ConfigureAwait(false);
            foreach (var versions in recorded.GroupBy(x => x.ProjectionName, StringComparer.OrdinalIgnoreCase))
            {
                await assertServedVersionIsNotDroppedAsync(database, versioned[versions.Key], versions, token)
                    .ConfigureAwait(false);
            }
        }).ConfigureAwait(false);

        if (_projections.Count == 0) return;

        var tables = new ConcurrentBag<(Type DocumentType, Table Table)>();

        await Parallel.ForEachAsync(databases, parallel, async (database, token) =>
        {
            await using var conn = database.CreateConnection();
            await conn.OpenAsync(token).ConfigureAwait(false);

            foreach (var projection in _projections.Values)
            {
                var name = _store.Options.Storage.MappingFor(projection.DocumentType).TableName;
                var table = await new Table(name).FetchExistingAsync(conn, token).ConfigureAwait(false);
                if (table != null) tables.Add((projection.DocumentType, table));
            }
        }).ConfigureAwait(false);

        foreach (var projection in _projections.Values)
        {
            _store.Options.Storage.FitPriorVersionToItsTable(projection.DocumentType,
                tables.Where(x => x.DocumentType == projection.DocumentType).Select(x => x.Table).ToArray());
        }

        await Parallel.ForEachAsync(databases, parallel, async (database, token) =>
        {
            await database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);
            await RecordAsync(database, token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        // So that the first session that wants the newest version that is ready does not have to guess
        foreach (var projection in _projections.Values)
        {
            await Readiness.IsReadyAsync(projection, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // A release that keeps a prior version records that in every database, so for everybody else one query is enough,
    // however many databases there are
    private async Task<bool> hasEverKeptAsync(IReadOnlyList<IMartenDatabase> databases,
        IReadOnlyCollection<string> projectionNames)
    {
        const int attempts = 3;
        for (var i = 0; i < databases.Count; i++)
        {
            try
            {
                return (await _log.FetchAsync(databases[i], projectionNames, CancellationToken.None)
                    .ConfigureAwait(false)).Count > 0;
            }
            catch (NpgsqlException) when (i + 1 < Math.Min(attempts, databases.Count))
            {
                // Any other database has the same answer
            }
        }

        return false;
    }

    /// <summary>
    ///     A database can be added while the application runs
    /// </summary>
    public async Task RecordAsync(IMartenDatabase database, CancellationToken token)
    {
        foreach (var projection in _projections.Values)
        {
            await _log.RecordAsync(database, projection, token).ConfigureAwait(false);
        }
    }

    private async Task assertServedVersionIsNotDroppedAsync(IMartenDatabase database,
        IProjectionSource<IDocumentOperations, IQuerySession> registered, IEnumerable<KeptVersion> recorded,
        CancellationToken token)
    {
        // A later one was recorded by a release that has been rolled back to this one
        var last = recorded.Where(x => x.Version <= registered.Version).MaxBy(x => x.Version);
        if (last == null || last.HasCaughtUp || isRegistered(last.PriorVersion)) return;

        if (isRegistered(last.Version) && await Readiness.CatchesUpInAsync(database, registered.Name, last.Version,
                last.PriorVersion, registered.Options.BatchSize, token).ConfigureAwait(false))
        {
            return;
        }

        throw new PriorProjectionVersionRemovedException(registered.Name, last.Version, last.PriorVersion,
            registered.Version, database.Identifier);

        bool isRegistered(uint version) => registered.Version == version ||
                                           registered is IAggregateProjection aggregate &&
                                           aggregate.PriorVersion == version;
    }
}
