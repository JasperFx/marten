#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using JasperFx.MultiTenancy;
using Marten.Events.Projections;
using Marten.Storage;

namespace Marten;

// marten#6006 / jasperfx#1575: projection definitions. What a definition is and how two are compared is
// JasperFx's. This is Marten's side: the list of definitions for the check that runs in CI, and, for a store that
// tracks them (opts.Projections.TrackDefinitions()), the daemon's two steps and the accept.
public partial class DocumentStore
{
    private ProjectionDefinitionTracker? _definitionTracker;

    internal ProjectionDefinitionTracker DefinitionTracker
        => LazyInitializer.EnsureInitialized(ref _definitionTracker, () => new ProjectionDefinitionTracker(this));

    /// <summary>
    ///     The tracker is what runs every query of this feature, and a store that does not track definitions never
    ///     builds it. For tests of exactly that.
    /// </summary>
    internal bool DefinitionTrackerWasBuilt => Volatile.Read(ref _definitionTracker) != null;

    /// <summary>
    ///     The definition of every registered projection, inline and async, as this build has it. Overrides the
    ///     default, which answers from the async shards alone and so leaves the inline projections out. It reads
    ///     types and the assembly's attributes only: no database is opened, so <c>projections definitions</c> and
    ///     <c>AssertProjectionDefinitionsMatch</c> work for a Marten application with no database to reach.
    /// </summary>
    IReadOnlyList<ProjectionDefinition> IEventStore.ProjectionDefinitions()
        => Options.Projections.ProjectionDefinitions();

    /// <summary>
    ///     marten#5247: which members of each composite projection could keep their documents under a new version of it,
    ///     and why the others couldn't, compared with definitions from a lock file. Only a report, and no database is
    ///     opened. Overrides the default to say which documents aren't in tables of Marten's own.
    /// </summary>
    IReadOnlyList<CompositeKeepReport> IEventStore.CompositeKeepReports(IEnumerable<ProjectionDefinition> earlier)
    {
        var store = ((IEventStore)this).Subject.ToString();
        return CompositeKeepReport.ForAll(Options.Projections.All, earlier, whyDocumentsCantBeCopied)
            .Select(x => x with { Store = store }).ToArray();
    }

    /// <summary>
    ///     marten#5247: the same reports, compared with what the databases of this store have recorded. It reads
    ///     <c>mt_projection_definitions</c> and changes nothing: no schema object is created or migrated either, because
    ///     it is meant to be read before this build is deployed.
    /// </summary>
    async Task<IReadOnlyList<CompositeKeepReport>> IEventStore.CompositeKeepReportsAsync(string? databaseIdentifier,
        CancellationToken token)
    {
        if (Options.Projections.DefinitionTracking == null)
        {
            throw new NotSupportedException(
                $"This store does not track projection definitions, so no database has one to compare with. Compare with a lock file, or turn it on with opts.Projections.{nameof(ProjectionOptions.TrackDefinitions)}().");
        }

        var store = ((IEventStore)this).Subject.ToString();
        var reports = new List<CompositeKeepReport>();
        foreach (var database in await definitionDatabasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            var states = await database.ReadProjectionDefinitionsAsItIsAsync(token).ConfigureAwait(false);
            foreach (var composite in Options.Projections.All.OfType<CompositeProjection>())
            {
                if (CompositeKeepReport.PickEarlier(states, x => x.Stored.Current, composite) is not { } state) continue;

                if (CompositeKeepReport.For(composite, state.Stored.Current, state.IsMixed, whyDocumentsCantBeCopied) is
                    { } report)
                {
                    reports.Add(report with { Store = store, Database = database.Identifier });
                }
            }
        }

        return reports;
    }

    // What a definition doesn't show. The documents of an EF Core projection are rows of its DbContext
    private string? whyDocumentsCantBeCopied(ISubscriptionSource member)
        => member is IAggregateProjection aggregate &&
           Options.CustomProjectionStorageProviders.ContainsKey(aggregate.AggregateType)
            ? "keeps its documents outside Marten's document tables"
            : null;

    /// <summary>
    ///     The daemon is about to start a shard on a database: compare the projection's definition with the stored
    ///     one. Throws under <see cref="ProjectionDefinitionTracking.Throw" /> when the documents would be a mix
    ///     of two definitions, which the daemon takes as a failed start of that one shard.
    /// </summary>
    Task IEventStore<IDocumentOperations, IQuerySession>.BeforeShardStartAsync(IEventDatabase database,
        ShardName name, ShardExecutionMode mode, CancellationToken token)
        => Options.Projections.DefinitionTracking == null
            ? Task.CompletedTask
            : DefinitionTracker.BeforeShardStartAsync(database, name, mode, token);

    /// <summary>
    ///     A rebuild of a projection finished on a database, by sequence or by identity: its documents are built
    ///     under one definition again. A rebuild of one tenant (<paramref name="tenantId" /> not null) clears
    ///     nothing, because the stored definition is for the projection in the whole database.
    /// </summary>
    async Task IEventStore<IDocumentOperations, IQuerySession>.AfterProjectionRebuiltAsync(IEventDatabase database,
        string projectionName, string? tenantId, CancellationToken token)
    {
        // marten#6005: the shards of the projection can start again on every node
        await finishShardLayoutRebuildAsync(database, projectionName, token).ConfigureAwait(false);

        if (Options.Projections.DefinitionTracking != null)
        {
            await DefinitionTracker.AfterProjectionRebuiltAsync(database, projectionName, tenantId, token)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     What <c>projections definitions --accept</c> calls. Refused, before anything is asked of a database,
    ///     by a store that does not track projection definitions.
    /// </summary>
    /// <summary>
    /// jasperfx#1569: true when <c>opts.Projections.TrackDefinitions()</c> is on. A monitoring tool asks this before
    /// <see cref="IEventStore.FetchRecordedProjectionDefinitionsAsync" />. In 10.8 every member of a composite is
    /// rebuilt with its composite, so no member is reported as having kept its documents.
    /// </summary>
    bool IEventStore.TracksProjectionDefinitions => Options.Projections.DefinitionTracking != null;

    Task IEventStore.AcceptProjectionDefinitionAsync(string projectionName, string? databaseIdentifier,
        CancellationToken token)
    {
        ProjectionDefinitionTracker.AssertTracking(Options);
        return AcceptProjectionDefinitionAsync(projectionName, databaseIdentifier, token);
    }

    /// <summary>
    ///     Take the definition a projection runs under now as the one its documents were built under, in one
    ///     database or in all of them. Returns how many stored definitions that changed.
    /// </summary>
    internal async Task<int> AcceptProjectionDefinitionAsync(string projectionName,
        string? tenantIdOrDatabaseIdentifier, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ProjectionDefinitionTracker.AssertTracking(Options);

        var accepted = 0;
        foreach (var database in await definitionDatabasesAsync(tenantIdOrDatabaseIdentifier).ConfigureAwait(false))
        {
            accepted += await DefinitionTracker.AcceptAsync(database, projectionName, token).ConfigureAwait(false);
        }

        return accepted;
    }

    /// <summary>
    ///     What every database, or one, has stored for each projection name and version.
    /// </summary>
    internal async Task<IReadOnlyList<ProjectionDefinitionState>> FetchProjectionDefinitionsAsync(
        string? databaseIdentifier, CancellationToken token)
    {
        if (Options.Projections.DefinitionTracking == null) return [];

        var states = new List<ProjectionDefinitionState>();
        foreach (var database in await definitionDatabasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            states.AddRange(await database.FetchProjectionDefinitionsAsync(token).ConfigureAwait(false));
        }

        return states;
    }

    private async Task<IReadOnlyList<MartenDatabase>> definitionDatabasesAsync(string? tenantIdOrDatabaseIdentifier)
    {
        var all = (await Tenancy.BuildDatabases().ConfigureAwait(false)).OfType<MartenDatabase>().ToArray();
        if (tenantIdOrDatabaseIdentifier == null) return all;

        // A database by its identifier first, which is what the command line passes
        var named = all.FirstOrDefault(x =>
            x.Identifier.Equals(tenantIdOrDatabaseIdentifier, StringComparison.OrdinalIgnoreCase));
        if (named != null) return [named];

        var tenantId = Options.TenantIdStyle.MaybeCorrectTenantId(tenantIdOrDatabaseIdentifier);
        var database = await Tenancy.FindOrCreateDatabase(tenantId).ConfigureAwait(false);
        return database is MartenDatabase one ? [one] : [];
    }
}
