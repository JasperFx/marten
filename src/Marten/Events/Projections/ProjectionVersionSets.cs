#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Services;
using Marten.Storage;
using Npgsql;
using Weasel.Postgresql.Tables;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: every projection of a store that keeps its prior version, and the sets sessions are bound to. Which
///     version is served and how far the other one is comes from <see cref="ProjectionRollouts" />.
/// </summary>
internal sealed class ProjectionVersionSets
{
    // The table of the prior version has the same shape in every database that its last release migrated
    private const int MaximumSampledDatabases = 8;

    private readonly DocumentStore _store;
    private readonly ProjectionRollouts _rollouts;
    private readonly Dictionary<string, KeptProjection> _projections;

    // The same, also by the names of the members of a composite, which have their own progression, documents and parked
    // identities, but no shard and no version of their own
    private readonly Dictionary<string, KeptProjection> _byMember = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    private ImHashMap<string, ProjectionVersionSet> _sets = ImHashMap<string, ProjectionVersionSet>.Empty;
    private Task? _starting;

    // The projections that this process serves the new version of, although the code still keeps the prior one
    private IReadOnlyList<KeptProjection>? _servedNew;

    public ProjectionVersionSets(DocumentStore store, ProjectionRollouts rollouts)
    {
        _store = store;
        _rollouts = rollouts;
        _projections = store.Options.Projections.KeptProjections()
            .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        if (!store.Options.Projections.KeepsAnyPriorVersion()) _servedNew = [];

        foreach (var projection in _projections.Values)
        {
            foreach (var member in projection.MemberNames) _byMember.TryAdd(member, projection);
        }

        foreach (var projection in _projections.Values) _byMember[projection.Name] = projection;

        ((ProviderGraph)store.Options.Providers).IsReady = isReady;
    }

    // For a document type that only the new version of a projection has
    private bool isReady(Type documentType, out KeptProjection projection)
    {
        projection = _projections.Values.First(x => x.DocumentTypes.Contains(documentType));
        return isKnownToBeReady(projection);
    }

    /// <summary>
    ///     Whether this process has two versions of a projection, or of the composite it is a member of
    /// </summary>
    public bool IsKept(string projectionName)
        => _byMember.TryGetValue(projectionName, out var projection) && !servedNew().Contains(projection);

    /// <summary>
    ///     The set the daemon runs a shard with. Null for a shard that needs no new version of anything.
    /// </summary>
    public ProjectionVersionSet? ForShard(ShardName shard)
        => _byMember.TryGetValue(shard.Name, out var projection) && shard.Version == projection.Version
            ? setOf([projection])
            : setOf([]);

    /// <summary>
    ///     The set to rebuild a projection with, since a rebuild is of the version the code moves to. A member of a
    ///     composite is rebuilt with that composite.
    /// </summary>
    public ProjectionVersionSet? ForRebuild(string projectionName)
        => _byMember.TryGetValue(projectionName, out var projection) ? setOf([projection]) : setOf([]);

    /// <summary>
    ///     What a session that asks for certain versions works with. Null when that is the prior version of everything.
    /// </summary>
    public ProjectionVersionSet? Select(IReadOnlyCollection<ProjectionVersionSelector> selectors)
    {
        if (selectors.Count == 0) return setOf([]);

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

                if (!selector.OnlyWhenReady || isKnownToBeReady(projection)) selected.Add(projection);
            }
            else if (!_store.Options.Projections.All.Any(x => x.Name.EqualsIgnoreCase(selector.ProjectionName)))
            {
                throw new ArgumentOutOfRangeException(nameof(selectors),
                    $"There is no projection '{selector.ProjectionName}'. The registered projections are {_store.Options.Projections.All.Select(x => x.Name).Join(", ")}");
            }
        }

        return setOf(selected);
    }

    /// <summary>
    ///     Throw a <see cref="ProjectionVersionNotReadyException" /> for a version that has incomplete data.
    /// </summary>
    public async ValueTask AssertReadyAsync(ProjectionVersionSet set, CancellationToken token)
    {
        foreach (var projection in set.Projections)
        {
            if (isKnownToBeReady(projection)) continue;

            // Only "yes" is worth remembering. A caller that is told "no" wants to know as soon as it changes
            var state = await _rollouts.FetchStateAsync(projection.Name, projection.Version, token).ConfigureAwait(false);
            if (!isComplete(state))
            {
                throw new ProjectionVersionNotReadyException(projection.Name, projection.Version,
                    projection.PriorVersion);
            }
        }
    }

    // As far as this process knows, which is never more than a few seconds old
    private bool isKnownToBeReady(KeptProjection projection)
        => servedNew().Contains(projection) ||
           isComplete(_rollouts.StateOf(ShardName.Compose(projection.Name, version: projection.Version)));

    private static bool isComplete(ProjectionRolloutState? state)
        => state is ProjectionRolloutState.CaughtUp or ProjectionRolloutState.Promoted or ProjectionRolloutState.Retired;

    private ProjectionVersionSet? setOf(IReadOnlyCollection<KeptProjection> asked)
    {
        // Every session of every store comes by here
        if (asked.Count == 0 && servedNew().Count == 0) return null;

        var projections = asked.Union(servedNew()).ToArray();

        var key = projections.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).Join("\n");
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
    ///     For a session that can wait for it
    /// </summary>
    public Task EnsureStartedAsync(CancellationToken token)
        => _servedNew == null ? StartAsync(token) : Task.CompletedTask;

    // The host decides this before the application accepts traffic, and building a daemon does. A store that is used
    // without either has to wait for it once, because a session can't open before it is known what it reads
    private IReadOnlyList<KeptProjection> servedNew()
    {
        if (_servedNew == null) StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return _servedNew!;
    }

    /// <summary>
    ///     Decide which versions this process serves, once for a store. Refuses a release that does not fit what is
    ///     served here, and finds out what the tables of the prior versions look like. That takes the same few queries
    ///     for any number of databases, and none for a store without versioned async aggregates.
    /// </summary>
    /// <exception cref="ProjectionVersionNotServedException"></exception>
    public Task StartAsync(CancellationToken token)
    {
        lock (_lock)
        {
            if (_starting is null or { IsFaulted: true } or { IsCanceled: true })
            {
                _starting = Task.Run(startAsync, CancellationToken.None);
            }

            return _starting.WaitAsync(token);
        }
    }

    private async Task startAsync()
    {
        if (_projections.Count == 0 && !_store.Options.Projections.All.Any(IsVersioned)) return;

        await _rollouts.StartAsync(CancellationToken.None).ConfigureAwait(false);

        var servedNew = _projections.Values.Where(x => _rollouts.ServedVersionOf(x.Name) == x.Version).ToArray();
        var servedPrior = _projections.Values.Except(servedNew).ToArray();
        await fitPriorVersionsAsync(servedPrior).ConfigureAwait(false);

        _servedNew = servedNew;

        // A later release removes the version it does not know any more, and has to know what that consisted of
        if (servedPrior.Length > 0 && ProjectionVersionCleanup.For(_store) is { } cleanup)
        {
            await cleanup.RecordContentsAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static bool IsVersioned(IProjectionSource<IDocumentOperations, IQuerySession> source)
        => source.KeepsServedVersion ||
           source is { Version: > 1, Lifecycle: ProjectionLifecycle.Async } and (IAggregateProjection or CompositeProjection);

    private async Task fitPriorVersionsAsync(IReadOnlyList<KeptProjection> projections)
    {
        var missing = projections.SelectMany(x => x.DocumentTypes)
            .Where(x => _store.Options.Storage.MappingFor(x).IsKeptPriorVersion).ToHashSet();
        if (missing.Count == 0) return;

        var databases = await _store.Storage.AllDatabases().ConfigureAwait(false);
        foreach (var database in databases.Take(MaximumSampledDatabases))
        {
            await using var conn = database.CreateConnection();
            await conn.OpenAsync(CancellationToken.None).ConfigureAwait(false);

            foreach (var documentType in missing.ToArray())
            {
                var name = _store.Options.Storage.MappingFor(documentType).TableName;
                if (await new Table(name).FetchExistingAsync(conn, CancellationToken.None).ConfigureAwait(false) is not
                    { } table) continue;

                _store.Options.Storage.FitPriorVersionToItsTable(documentType, [table]);
                missing.Remove(documentType);
            }

            if (missing.Count == 0) return;
        }

        // Nothing to fit, so it is built like any other table
        foreach (var documentType in missing) _store.Options.Storage.FitPriorVersionToItsTable(documentType, []);
    }
}
