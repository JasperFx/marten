#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using Marten.Storage;
using Microsoft.Extensions.Logging;

namespace Marten.Events.Projections;

/// <summary>
/// marten#6006: compares the definition a projection has in this build with the one a database has stored for it,
/// stores what changed, and reports it the way <see cref="ProjectionOptions.TrackDefinitions" /> asked for. One per
/// store. The rules for a stored definition are JasperFx's <see cref="StoredProjectionDefinition" />; this class
/// supplies the database and the logging.
/// </summary>
/// <remarks>
/// <para>
/// Three entry points, each one thin call from where it happens: <see cref="BeforeShardStartAsync" /> when an async
/// shard starts on a database, <see cref="BeforeInlineProjectionsAsync" /> when a session is about to run inline
/// projections, and <see cref="AfterProjectionRebuiltAsync" /> when a rebuild of a whole projection finished.
/// <see cref="AcceptAsync" /> is the explicit way to clear a mixed state.
/// </para>
/// <para>
/// Every entry point returns at once when the store does not track definitions, so such a store runs no query and
/// writes no log line.
/// </para>
/// </remarks>
internal sealed class ProjectionDefinitionTracker
{
    private const int MaxAttempts = 5;

    private readonly DocumentStore _store;
    private readonly ConcurrentDictionary<(string Name, uint Version), ProjectionDefinition> _running = new();
    private readonly ConcurrentDictionary<string, Task> _inline = new();
    private readonly ConcurrentDictionary<string, bool> _reported = new();
    private readonly ConcurrentDictionary<string, bool> _missingStorage = new();

    public ProjectionDefinitionTracker(DocumentStore store)
    {
        _store = store;
    }

    /// <summary>
    /// How long the question "does the store hold events of the added types" may take while a shard starts. It is
    /// answered from an index with <c>opts.Events.EnableEventTypeIndex</c>, and is a scan of the events table
    /// without it.
    /// </summary>
    internal TimeSpan StoredEventCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private ProjectionDefinitionTracking? mode => _store.Options.Projections.DefinitionTracking;

    /// <summary>
    /// An async shard is about to start on a database. Throws <see cref="ProjectionDefinitionChangedException" />
    /// under <see cref="ProjectionDefinitionTracking.Throw" /> when the projection's documents would be a mix of two
    /// definitions.
    /// </summary>
    /// <remarks>
    /// The mode makes no difference. The replay of a projection rebuild does not come through here, and a shard
    /// that follows the store in rebuild mode tears nothing down, so it writes documents beside the ones that
    /// are there like a continuous shard does.
    /// </remarks>
    public Task BeforeShardStartAsync(IEventDatabase database, ShardName name, ShardExecutionMode executionMode,
        CancellationToken token)
    {
        if (mode is not { } tracking) return Task.CompletedTask;
        if (database is not MartenDatabase martenDatabase) return Task.CompletedTask;

        var source = findSource(name.Name, name.Version);
        return source == null ? Task.CompletedTask : evaluateAsync(martenDatabase, source, name, tracking, token);
    }

    /// <summary>
    /// A session is about to run the store's inline projections against a database. The inline projections are
    /// compared once per database in the life of this store, and again on every save while one of them is refused.
    /// </summary>
    public ValueTask BeforeInlineProjectionsAsync(IMartenDatabase database, CancellationToken token)
    {
        if (mode is not { } tracking) return default;
        if (database is not MartenDatabase martenDatabase) return default;

        if (_inline.TryGetValue(martenDatabase.Identifier, out var done) && done.IsCompletedSuccessfully)
        {
            return default;
        }

        return new ValueTask(evaluateInlineOnceAsync(martenDatabase, tracking, token));
    }

    private async Task evaluateInlineOnceAsync(MartenDatabase database, ProjectionDefinitionTracking tracking,
        CancellationToken token)
    {
        // Shared by the sessions that save at the same moment, so it does not run on any one caller's token
        var task = _inline.GetOrAdd(database.Identifier, _ => evaluateInlineAsync(database, tracking));

        try
        {
            await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not remembered: a refused projection is compared again on the next save, so that accepting the
            // change or rebuilding the projection lets the sessions through without a restart
            _inline.TryRemove(new KeyValuePair<string, Task>(database.Identifier, task));
            throw;
        }
    }

    private async Task evaluateInlineAsync(MartenDatabase database, ProjectionDefinitionTracking tracking)
    {
        foreach (var source in _store.Options.Projections.All)
        {
            if (source.Lifecycle != ProjectionLifecycle.Inline || !ProjectionDefinition.HasDefinition(source)) continue;

            // An inline projection has no shard. A refusal names the one it would have as an async projection
            var shard = new ShardName(source.Name, ShardName.All, source.Version);

            await evaluateAsync(database, source, shard, tracking, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A rebuild of a projection finished on a database. When it rebuilt every tenant of the database, the stored
    /// documents were all built under this build's definition, which becomes the clean one.
    /// </summary>
    public async Task AfterProjectionRebuiltAsync(IEventDatabase database, string projectionName, string? tenantId,
        CancellationToken token)
    {
        if (mode == null) return;
        if (database is not MartenDatabase martenDatabase) return;

        // One tenant's documents were rebuilt. The row is for the projection in the whole database
        if (tenantId != null) return;

        foreach (var source in sourcesNamed(projectionName))
        {
            try
            {
                await markRebuiltAsync(martenDatabase, source, token).ConfigureAwait(false);
            }
            catch (ProjectionDefinitionStorageMissingException e)
            {
                reportMissingStorage(martenDatabase, e);
                return;
            }
        }
    }

    private async Task markRebuiltAsync(MartenDatabase database, ISubscriptionSource source, CancellationToken token)
    {
        var running = definitionFor(source);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await database.ReadProjectionDefinitionAsync(running.Name, running.Version, token)
                .ConfigureAwait(false);

            if (row == null)
            {
                var first = new StoredProjectionDefinition(running, running);
                if (await database.TryInsertProjectionDefinitionAsync(first, registeredBy(source), token)
                        .ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            var stored = row.State.Stored;
            var evaluation = StoredProjectionDefinition.Evaluate(stored, running);

            StoredProjectionDefinition? toStore;
            switch (evaluation.Finding)
            {
                case ProjectionDefinitionFinding.StillMixed:
                    toStore = stored.Accept();
                    break;

                case ProjectionDefinitionFinding.Changed:
                    toStore = evaluation.ToStore!.Accept();
                    break;

                case ProjectionDefinitionFinding.Superseded:
                    // The rebuild ran under older code than another node has already run. What the row says about
                    // the newer definition stands, so the state stays as it is rather than being called clean
                    database.Logger.LogWarning(
                        "Projection {Projection} (version {Version}) was rebuilt in database {Database} by a node that runs a definition the database has seen replaced by a later one. The stored definition is left as it is.",
                        running.Name, running.Version, database.Identifier);
                    return;

                default:
                    return;
            }

            if (await database.TryUpdateProjectionDefinitionAsync(row, toStore, registeredBy(source), token)
                    .ConfigureAwait(false))
            {
                database.Logger.LogInformation(
                    "Projection {Projection} (version {Version}) was rebuilt in database {Database}. Its stored documents are built under one definition again.",
                    running.Name, running.Version, database.Identifier);
                return;
            }
        }
    }

    /// <summary>
    /// Take the definition a projection runs under now as the one its documents in one database were built under,
    /// without a rebuild. Returns how many stored definitions that changed: 0 when nothing was mixed.
    /// </summary>
    /// <remarks>
    /// For a projection this build registers, "now" is this build's definition, so a change can be accepted before
    /// any node has run the new build, as a step of a deployment. For a name this build does not register, the
    /// stored rows of that name are accepted as they are.
    /// </remarks>
    public async Task<int> AcceptAsync(MartenDatabase database, string projectionName, CancellationToken token)
    {
        AssertTracking(_store.Options);

        try
        {
            var sources = sourcesNamed(projectionName).ToArray();
            var accepted = 0;

            if (sources.Length > 0)
            {
                foreach (var source in sources)
                {
                    if (await acceptRunningAsync(database, source, token).ConfigureAwait(false)) accepted++;
                }

                return accepted;
            }

            foreach (var row in await database.ReadProjectionDefinitionsAsync(projectionName, token)
                         .ConfigureAwait(false))
            {
                if (await acceptStoredAsync(database, row, token).ConfigureAwait(false)) accepted++;
            }

            return accepted;
        }
        catch (ProjectionDefinitionStorageMissingException e)
        {
            reportMissingStorage(database, e);
            return 0;
        }
    }

    private async Task<bool> acceptRunningAsync(MartenDatabase database, ISubscriptionSource source,
        CancellationToken token)
    {
        var running = definitionFor(source);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await database.ReadProjectionDefinitionAsync(running.Name, running.Version, token)
                .ConfigureAwait(false);

            if (row == null)
            {
                // Never seen in this database, so nothing is mixed. Record it as a first start would
                var first = new StoredProjectionDefinition(running, running);
                if (await database.TryInsertProjectionDefinitionAsync(first, registeredBy(source), token)
                        .ConfigureAwait(false))
                {
                    return false;
                }

                continue;
            }

            var stored = row.State.Stored;
            var evaluation = StoredProjectionDefinition.Evaluate(stored, running);

            var toStore = evaluation.Finding switch
            {
                ProjectionDefinitionFinding.Changed => evaluation.ToStore!.Accept(),

                // A node that runs older code than the database has seen accepts what is stored
                _ => stored.IsMixed ? stored.Accept() : null
            };

            if (toStore == null) return false;

            if (await database.TryUpdateProjectionDefinitionAsync(row, toStore, registeredBy(source), token)
                    .ConfigureAwait(false))
            {
                logAccepted(database, running.Name, running.Version);
                return true;
            }
        }

        return false;
    }

    private async Task<bool> acceptStoredAsync(MartenDatabase database, StoredDefinitionRow? row,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < MaxAttempts && row is { State.IsMixed: true }; attempt++)
        {
            if (await database.TryUpdateProjectionDefinitionAsync(row, row.State.Stored.Accept(), null, token)
                    .ConfigureAwait(false))
            {
                logAccepted(database, row.State.Name, row.State.Version);
                return true;
            }

            // Another node wrote the row in between. Accept what is there now
            row = await database.ReadProjectionDefinitionAsync(row.State.Name, row.State.Version, token)
                .ConfigureAwait(false);
        }

        return false;
    }

    private static void logAccepted(MartenDatabase database, string name, uint version)
    {
        database.Logger.LogInformation(
            "The definition of projection {Projection} (version {Version}) was accepted as it is in database {Database}.",
            name, version, database.Identifier);
    }

    /// <summary>
    /// Refuse, with the exception <c>projections definitions --accept</c> prints, on a store that does not track
    /// projection definitions.
    /// </summary>
    internal static void AssertTracking(StoreOptions options)
    {
        if (options.Projections.DefinitionTracking == null)
        {
            throw new NotSupportedException(
                $"This store does not track projection definitions, so there is nothing to accept. Turn it on with opts.Projections.{nameof(ProjectionOptions.TrackDefinitions)}().");
        }
    }

    private async Task evaluateAsync(MartenDatabase database, ISubscriptionSource source, ShardName shard,
        ProjectionDefinitionTracking tracking, CancellationToken token)
    {
        var running = definitionFor(source);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            StoredDefinitionRow? row;
            try
            {
                row = await database.ReadProjectionDefinitionAsync(running.Name, running.Version, token)
                    .ConfigureAwait(false);
            }
            catch (ProjectionDefinitionStorageMissingException e)
            {
                reportMissingStorage(database, e);
                return;
            }

            var evaluation = StoredProjectionDefinition.Evaluate(row?.State.Stored, running);

            switch (evaluation.Finding)
            {
                case ProjectionDefinitionFinding.Unchanged:
                    // marten#5247: recorded before all of today's components were part of a definition. Nothing to
                    // report. When another node writes the row at the same moment, the next start does this
                    if (evaluation.ToStore != null)
                    {
                        await database.TryUpdateProjectionDefinitionAsync(row!, evaluation.ToStore, null, token)
                            .ConfigureAwait(false);
                    }

                    return;

                case ProjectionDefinitionFinding.FirstSeen:
                    if (!await database
                            .TryInsertProjectionDefinitionAsync(evaluation.ToStore!, registeredBy(source), token)
                            .ConfigureAwait(false))
                    {
                        // Another node stored one in between. Compare with that
                        continue;
                    }

                    report(database, running, "FirstSeen", LogLevel.Information,
                        "Recorded the definition of projection {Projection} (version {Version}) in database {Database}: {Components} components, code {Code}.",
                        running.Name, running.Version, database.Identifier, running.Components.Count,
                        describe(running.Code));
                    return;

                case ProjectionDefinitionFinding.Superseded:
                    // Decision for the first slice: detected and logged, never refused
                    report(database, running, "Superseded",
                        tracking == ProjectionDefinitionTracking.Record ? LogLevel.Information : LogLevel.Warning,
                        "This node runs a definition of projection {Projection} (version {Version}) that database {Database} has seen replaced by a later one: another node has already run newer code. The projection runs here anyway, so its documents are written by two definitions.\n{Description}",
                        running.Name, running.Version, database.Identifier, evaluation.AgainstClean!.Describe());
                    return;

                case ProjectionDefinitionFinding.StillMixed:
                {
                    // Settled when the change was first seen: had the store held no events of the added types, the
                    // change would have been recorded as clean then
                    var comparison = evaluation.AgainstClean!.WithStoredEvents(true);

                    if (tracking == ProjectionDefinitionTracking.Throw)
                    {
                        throw refusal(database, shard, comparison.Describe());
                    }

                    report(database, running, "StillMixed:" + comparison.Answer, levelFor(tracking),
                        "The stored documents of projection {Projection} (version {Version}) in database {Database} are still a mix of two definitions. Its definition changed without a version bump at {ChangedAt}, and the projection has not been rebuilt, nor the change accepted, since.\n{Description}\n{HowToClear}",
                        running.Name, running.Version, database.Identifier, row!.State.ChangedAt,
                        comparison.Describe(), howToClear(running.Name));
                    return;
                }

                case ProjectionDefinitionFinding.Changed:
                {
                    var (comparison, note) =
                        await settleAsync(database, source, evaluation.AgainstClean!, token).ConfigureAwait(false);

                    // An earlier change left the documents a mix, and one that needs nothing doesn't undo that
                    if (row!.State.IsMixed &&
                        comparison.Answer is ProjectionChangeAnswer.Nothing or ProjectionChangeAnswer.Unknown)
                    {
                        comparison = ProjectionDefinitionComparison
                            .Compare(row.State.Stored.Clean, row.State.Stored.Current).WithStoredEvents(true);
                        note = "This is the earlier change that the projection was not rebuilt for.";
                    }

                    // Nothing is needed for the stored documents, so they are not a mix: the new definition is the
                    // clean one. The same when it can't be told: a renamed class, or a definition that an earlier
                    // version recorded in another way or without seeing the projection (marten#6532), is no reason to
                    // call the documents a mix or to stop the projection. It is said once
                    var nothingNeeded = comparison.Answer == ProjectionChangeAnswer.Nothing;
                    var unknown = comparison.Answer == ProjectionChangeAnswer.Unknown;
                    var toStore = nothingNeeded || unknown ? evaluation.ToStore!.Accept() : evaluation.ToStore!;

                    if (!await database.TryUpdateProjectionDefinitionAsync(row!, toStore, registeredBy(source), token)
                            .ConfigureAwait(false))
                    {
                        continue;
                    }

                    var description = note == null ? comparison.Describe() : comparison.Describe() + "\n  Note: " + note;

                    if (nothingNeeded)
                    {
                        report(database, running, "Changed:Nothing", LogLevel.Information,
                            "The definition of projection {Projection} (version {Version}) changed in a way that needs nothing for the documents stored in database {Database}. The new definition was recorded.\n{Description}",
                            running.Name, running.Version, database.Identifier, description);
                        return;
                    }

                    if (comparison.OnlyTheFormatDiffers)
                    {
                        report(database, running, "Changed:Format", LogLevel.Information,
                            "The definition of projection {Projection} (version {Version}) was recorded in database {Database} by another version of Marten, which hashes code differently. Its structure is the same. Whether its code changed at the same time as Marten can't be told. The definition was recorded anew, and changes are found again from now on.",
                            running.Name, running.Version, database.Identifier);
                        return;
                    }

                    if (unknown)
                    {
                        report(database, running, "Changed:Unknown",
                            wasNotSeenBefore(comparison) ? LogLevel.Information : levelFor(tracking),
                            "Marten couldn't fully compare the two definitions of projection {Projection} (version {Version}) in database {Database}, so it doesn't know whether the stored documents need anything. The projection keeps running. The new definition was recorded, and this is not logged again. If the projection did change, rebuild it or bump its version. The reason:\n{Description}\n{HowToSeeMore}",
                            running.Name, running.Version, database.Identifier, description, howToSeeMore(running.Name));
                        return;
                    }

                    if (tracking == ProjectionDefinitionTracking.Throw)
                    {
                        throw refusal(database, shard, description);
                    }

                    report(database, running, "Changed:" + comparison.Answer, levelFor(tracking),
                        "The definition of projection {Projection} (version {Version}) changed without a version bump. From now on its stored documents in database {Database} are a mix of two definitions.\n{Description}\n{HowToClear}",
                        running.Name, running.Version, database.Identifier, description,
                        howToClear(running.Name));
                    return;
                }
            }
        }

        database.Logger.LogWarning(
            "The definition of projection {Projection} (version {Version}) could not be compared in database {Database}: its stored row changed {Attempts} times in a row while it was being written. It is compared again at the next start.",
            running.Name, running.Version, database.Identifier, MaxAttempts);
    }

    // The one place the Throw mode's exception is made, for a shard start and for an inline save alike. It is
    // JasperFx's type: thrown from BeforeShardStartAsync, the daemon reports the start as refused
    // (ShardStartFailureReason.DefinitionChanged) and not as faulted, and logs it as a warning once for each
    // description. So nothing that differs from one attempt to the next goes into the description.
    private static ProjectionDefinitionChangedException refusal(MartenDatabase database, ShardName shard,
        string whatChanged)
    {
        return new ProjectionDefinitionChangedException(shard,
            $"Its documents in database '{database.Identifier}' were built under another definition, and the store " +
            $"runs under {nameof(ProjectionDefinitionTracking)}.{nameof(ProjectionDefinitionTracking.Throw)}, so the " +
            $"projection does not run.\n{whatChanged}\n{howToClear(shard.Name)}");
    }

    private static string howToClear(string projectionName)
    {
        return
            $"To clear it: rebuild the projection ('projections rebuild --projection {projectionName}', or IProjectionDaemon.RebuildProjectionAsync), " +
            $"bump its version, or accept the change as it is with 'projections definitions --accept {projectionName}' " +
            $"or store.Advanced.AcceptProjectionDefinitionAsync(\"{projectionName}\", token).";
    }

    // The database holds the new definition as the clean one by now, so only a lock file still has the earlier one
    private static string howToSeeMore(string projectionName)
    {
        return
            $"To see more: 'projections definitions --projection \"{projectionName}\"' shows what the definition of this build holds, " +
            "and 'projections definitions --check <lock file>' compares this build with the lock file of the version before.";
    }

    // Nothing hints at a change when it is only that the earlier definition, or the one of a member, has no code to compare
    // with. A renamed class does, and so does code that was seen before and isn't now
    private static bool wasNotSeenBefore(ProjectionDefinitionComparison comparison)
    {
        if (!comparison.CodeCompared)
        {
            return comparison is { Before: { } before, After: { HasCode: true } after } &&
                   (!before.HasCode || before.Scheme != after.Scheme);
        }

        var unknown = comparison.Members.Where(x => x.Answer == ProjectionChangeAnswer.Unknown).ToArray();
        return comparison.Changes.Count == 0 && unknown.Length > 0 && unknown.All(wasNotSeenBefore);
    }

    private static LogLevel levelFor(ProjectionDefinitionTracking tracking)
        => tracking == ProjectionDefinitionTracking.Record ? LogLevel.Information : LogLevel.Warning;

    private static string describe(ProjectionCodeVisibility code) => code switch
    {
        ProjectionCodeVisibility.Visible => "visible",
        ProjectionCodeVisibility.Partial => "partly visible",
        _ => "not visible"
    };

    // One line per projection and finding in full, however many databases a store has. The databases after the
    // first are logged at debug level, and store.Advanced.FetchProjectionDefinitionsAsync() lists them all.
    private void report(MartenDatabase database, ProjectionDefinition running, string finding, LogLevel level,
        string message, params object?[] args)
    {
        var logger = database.Logger;

        if (_reported.TryAdd($"{running.Name}:{running.Version}:{finding}", true))
        {
            logger.Log(level, message, args);
            return;
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Projection {Projection} (version {Version}) has the same finding in database {Database} as already reported for another database: {Finding}",
                running.Name, running.Version, database.Identifier, finding);
        }
    }

    private void reportMissingStorage(MartenDatabase database, ProjectionDefinitionStorageMissingException e)
    {
        if (_missingStorage.TryAdd(database.Identifier, true))
        {
            database.Logger.LogWarning(
                "{Message} Until then the projection definitions of this database are not compared.", e.Message);
        }
    }

    /// <summary>
    /// When the only reason for a re-fold is that event types were added, ask the database whether it holds any
    /// event of those types. With none, nothing is needed. When it cannot be asked, or does not answer in time, it
    /// is taken that it does.
    /// </summary>
    private async Task<(ProjectionDefinitionComparison Comparison, string? Note)> settleAsync(MartenDatabase database,
        ISubscriptionSource source, ProjectionDefinitionComparison comparison, CancellationToken token)
    {
        if (!comparison.DependsOnStoredEvents) return (comparison, null);

        var added = new List<string>();
        collectAddedEventTypes(comparison, added);

        var known = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var eventType in eventTypesOf(source))
        {
            known[DefinitionTypeNames.For(eventType)] = eventType;
        }

        var names = new List<string>();
        foreach (var typeName in added.Distinct(StringComparer.Ordinal))
        {
            if (!known.TryGetValue(typeName, out var eventType) || eventType.IsAbstract || eventType.IsInterface)
            {
                return (comparison.WithStoredEvents(true),
                    $"Whether the store holds events of {typeName} was not checked, because it is not one concrete event type. It is taken that it does.");
            }

            names.Add(_store.Options.EventGraph.EventMappingFor(eventType).EventTypeName);
        }

        if (names.Count == 0) return (comparison.WithStoredEvents(true), null);

        var any = await database.AnyEventsOfTypesAsync(names.ToArray(), StoredEventCheckTimeout, token)
            .ConfigureAwait(false);

        if (any == null)
        {
            return (comparison.WithStoredEvents(true),
                $"Whether the store holds events of the added types did not come back within {StoredEventCheckTimeout.TotalSeconds:0.#} seconds, so it is taken that it does. opts.Events.EnableEventTypeIndex answers it from an index.");
        }

        if (any.Value) return (comparison.WithStoredEvents(true), null);

        // A composite takes the answer of the member that needs the most. With no stored events for that member,
        // the others still stand
        if (comparison.Members.Any(x => !x.DependsOnStoredEvents && x.Answer is not (ProjectionChangeAnswer.Nothing or ProjectionChangeAnswer.Unknown)))
        {
            return (comparison, "The store holds no events of the added types, and another member of the composite changed as well.");
        }

        return (comparison.WithStoredEvents(false), null);
    }

    private static void collectAddedEventTypes(ProjectionDefinitionComparison comparison, List<string> added)
    {
        added.AddRange(comparison.AddedEventTypes);

        foreach (var member in comparison.Members)
        {
            if (member.DependsOnStoredEvents) collectAddedEventTypes(member, added);
        }
    }

    private static IEnumerable<Type> eventTypesOf(object source)
    {
        if (source is CompositeProjection<IDocumentOperations, IQuerySession> composite)
        {
            return composite.AllProjections().SelectMany(eventTypesOf);
        }

        return source switch
        {
            IAggregateProjection aggregate => aggregate.AllEventTypes,
            EventFilterable filterable => filterable.IncludedEventTypes,
            _ => []
        };
    }

    private ProjectionDefinition definitionFor(ISubscriptionSource source)
        => _running.GetOrAdd((source.Name, source.Version), static (_, s) => ProjectionDefinition.For(s), source);

    private ISubscriptionSource? findSource(string name, uint version)
    {
        foreach (var source in _store.Options.Projections.All)
        {
            if (source.Name == name && source.Version == version && ProjectionDefinition.HasDefinition(source))
            {
                return source;
            }
        }

        return null;
    }

    private IEnumerable<ISubscriptionSource> sourcesNamed(string projectionName)
    {
        return _store.Options.Projections.All
            .Where(x => x.Name.Equals(projectionName, StringComparison.OrdinalIgnoreCase) &&
                        ProjectionDefinition.HasDefinition(x))
            .ToArray();
    }

    // "Orders 2.3.1+4f2a9c1": the assembly that holds the projection, for a person to read. Nothing compares it.
    private static string registeredBy(ISubscriptionSource source)
    {
        var assembly = source.ImplementationType.Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString();

        return version == null ? assembly.GetName().Name ?? "unknown" : $"{assembly.GetName().Name} {version}";
    }
}
