using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten.Events.Archiving;
using Marten.Events.Daemon.Switchover;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Storage;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;

namespace Marten.Events;

public partial class EventGraph: IFeatureSchema
{
    internal DbObjectName ProgressionTable => new PostgresqlObjectName(DatabaseSchemaName, "mt_event_progression");
    internal DbObjectName StreamsTable => new PostgresqlObjectName(DatabaseSchemaName, "mt_streams");

    // 9.0: cache the schema-object enumeration (#4304). Construction iterates
    // every registered projection, every aggregate's NaturalKeyDefinition, and
    // every tag registration — work that's only meaningful for full-schema
    // operations like ApplyAllConfiguredChangesToDatabaseAsync or the CLI
    // tools, but the IFeatureSchema.Objects getter is reachable from
    // dependency-graph traversal at boot. Compute once on first read.
    //
    // #6298: cached per published Projections.All, the way the inline projections are. The natural-key
    // auto-registration adds a projection, and so a natural key table, after the store is built; a cache computed
    // once before that (by the first save) left the table out of every later migration, so it was never created.
    private SchemaObjectSet? _objectsCache;

    private sealed record SchemaObjectSet(object Source, ISchemaObject[] Objects);

    IEnumerable<Type> IFeatureSchema.DependentTypes()
    {
        yield return typeof(DeadLetterEvent);
    }

    ISchemaObject[] IFeatureSchema.Objects
    {
        get
        {
            var all = Options.Projections.All;
            var current = Volatile.Read(ref _objectsCache);
            if (current != null && ReferenceEquals(current.Source, all)) return current.Objects;

            var built = new SchemaObjectSet(all, createAllSchemaObjects().ToArray());
            var witnessed = Interlocked.CompareExchange(ref _objectsCache, built, current);

            // Lost the race: share the winner's objects when it was built from the same list
            return witnessed != current && witnessed != null && ReferenceEquals(witnessed.Source, all)
                ? witnessed.Objects
                : built.Objects;
        }
    }

    Type IFeatureSchema.StorageType => typeof(EventGraph);
    string IFeatureSchema.Identifier { get; } = "eventstore";
    Migrator IFeatureSchema.Migrator => Options.Advanced.Migrator;

    void IFeatureSchema.WritePermissions(Migrator rules, TextWriter writer)
    {
        // Nothing
    }

    /// <summary>
    /// marten#6003: the registered multi-stream projections that keep a slice index, with the table each one writes. A
    /// member of a composite has a table of its own (jasperfx#1571).
    /// </summary>
    internal IEnumerable<(IAggregateProjection Projection, SliceIndexTable Table)> SliceIndexedProjections()
    {
        foreach (var source in Options.Projections.All.SelectMany(leavesOf))
        {
            if (source is IAggregateProjection { Scope: AggregationScope.MultiStream } aggregate &&
                source.Options.SliceIndex != null)
            {
                yield return (aggregate, new SliceIndexTable(this, source.Name, source.Version, aggregate.IdentityType));
            }
        }
    }

    private static IEnumerable<IProjectionSource<IDocumentOperations, IQuerySession>> leavesOf(
        IProjectionSource<IDocumentOperations, IQuerySession> source)
        => source is CompositeProjection composite ? composite.AllProjections() : [source];

    internal IEnumerable<SliceIndexTable> SliceIndexTables() => SliceIndexedProjections().Select(x => x.Table);

    /// <summary>jasperfx#1573: does any registered composite projection ask to be rebuilt by identity?</summary>
    internal bool RebuildsCompositesByIdentity()
        => Options.Projections.All.OfType<CompositeProjection>().Any(x =>
            (x.Options.RebuildStrategy ?? Options.Projections.DefaultRebuildStrategy) == RebuildStrategy.ByIdentity);

    private IEnumerable<ISchemaObject> createAllSchemaObjects()
    {
        // DCB in HStore mode requires the Postgres hstore extension. Register it before
        // any table that depends on the hstore type is created.
        if (DcbStorageMode == DcbStorageMode.HStore && TagTypes.Count > 0)
        {
            yield return new Extension("hstore");
        }

        // #5812: must come before any event table, so a migration that rebuilds mt_events cannot take an owned
        // mt_events_sequence down with it
        yield return new EventSequenceOwnershipRelease(DatabaseSchemaName);

        yield return new StreamsTable(this);

        if (EnableStrictStreamIdentityEnforcement)
        {
            // Non-partitioned tracking table for cross-partition stream-identity
            // uniqueness. See StreamIdentityEnforcementTable for the rationale.
            yield return new StreamIdentityEnforcementTable(this);
        }

        // Before the event table, like the sequence above: a migration that rebuilds mt_events replaces the index
        if (DcbStorageMode == DcbStorageMode.HStore && !IgnoredIndexes.Contains(HStoreTagIndexName))
        {
            yield return new HStoreTagIndexFastUpdate(DatabaseSchemaName);
        }

        var eventsTable = new EventsTable(this, true);
        yield return eventsTable;

        #region sample_using-sequence

        // Deliberately not OWNED BY mt_events.seq_id (#5812): a rebuild of mt_events would drop it.
        // See EventSequenceOwnershipRelease.
        var sequence = new Sequence(new PostgresqlObjectName(DatabaseSchemaName, "mt_events_sequence"));

        #endregion

        yield return sequence;

        // #4596 Phase 1 Session 2: per-tenant sequences for the
        // UseTenantPartitionedEvents path live alongside the global sequence.
        // The wrapper yields one Sequence per partition currently registered on
        // the shared MartenManagedTenantListPartitions; tenants joining later
        // are picked up automatically because the wrapper walks the live
        // partitions dictionary on each access.
        if (UseTenantPartitionedEvents)
        {
            yield return new PerTenantEventSequences(this);
        }

        yield return new EventProgressionTable(this);

        // jasperfx#809 (#5740): persisted projection start floors, which outlive rebuild teardown
        yield return new ProjectionFloorTable(this);

        // jasperfx#1215 / #1222: the ceilings and cursors of stored-event rewrites and backfills, which outlive
        // rebuild teardown and data resets like the floors
        yield return new EventRangeMarkTable(this);

        // marten#6212 / jasperfx#1321: the plan and queue of a rebuild by identity. Storage only until that rebuild
        // is built; always created (#5309), and empty on a store that never rebuilds by identity
        yield return new RebuildPlanTable(this);
        yield return new RebuildQueueTable(this);

        // jasperfx#1573: what the members of a composite hand to later stages in such a rebuild. Only for a store that
        // rebuilds a composite by identity: everybody else gets no migration for it
        if (RebuildsCompositesByIdentity())
        {
            yield return new RebuildOutputTable(this);
            yield return new RebuildInputTable(this);
        }

        // marten#6003: the parked identities of async projections. Always created (#5309), so two stores over one
        // schema never disagree about it
        yield return new ParkedIdentitiesTable(this);

        // marten#6006: the stored projection definitions. Only for a store that tracks them
        // (opts.Projections.TrackDefinitions()), by decision: a store that never opts in gets no table
        if (Options.Projections.DefinitionTracking != null)
        {
            yield return new ProjectionDefinitionsTable(this);
        }

        // marten#6519: the switchover of a projection to another copy of its table. Only for a store that turns it on,
        // like the definitions above. The guard is a trigger on the progression table and reads the generations, so
        // both tables come first
        if (Options.Projections.EnableSwitchover)
        {
            yield return new ProjectionGenerationsTable(this);
            yield return new ProjectionCopiesTable(this);
            yield return new ProjectionCopyShardsTable(this);
            yield return new ProgressionGuard(DatabaseSchemaName);
        }

        // marten#6003: one slice index per multi-stream projection version that opts in with UseSliceIndex()
        foreach (var table in SliceIndexTables())
        {
            yield return table;
        }

        yield return new SystemFunction(DatabaseSchemaName, "mt_mark_event_progression", "varchar, bigint");

        yield return new ArchiveStreamFunction(this);

        // marten#5476: the reverse of mt_archive_stream, behind IEventStoreOperations.UnArchiveStream
        yield return new ArchiveStreamFunction(this, unarchive: true);

        yield return new QuickAppendEventFunction(this);

        foreach (var schemaSource in Options.Projections.All.OfType<IProjectionSchemaSource>())
        {
            var objects = schemaSource.CreateSchemaObjects(this);
            foreach (var schemaObject in objects) yield return schemaObject;
        }

        // Natural key tables for aggregates with NaturalKeyDefinition
        foreach (var aggregate in Options.Projections.All.OfType<IAggregateProjection>())
        {
            if (aggregate.NaturalKeyDefinition != null)
            {
                yield return new NaturalKeyTable(this, aggregate.NaturalKeyDefinition);
            }
        }

        // #5765: always created. EnableAdvancedAsyncTracking governs whether the daemon USES the skip
        // table and function, not whether they exist, so a store with it off cannot drop them from a
        // schema another store has it on for.
        yield return new EventProgressionSkippingTable(this);

        // #6007: the ledger of events that committed inside a skipped range
        yield return new LateEventsTable(this);
        yield return new SystemFunction(DatabaseSchemaName, "mt_mark_progression_with_skip",
            "varchar, bigint, bigint");

        // In HStore mode tags live inline on mt_events.tags; no per-type tag tables exist.
        if (DcbStorageMode != DcbStorageMode.HStore)
        {
            foreach (var tagRegistration in TagTypes)
            {
                yield return new EventTagTable(this, tagRegistration);
            }
        }

        // #4591: side-table that serializes truly-concurrent DCB tag appends.
        // Only relevant if at least one DCB tag type is registered (since the
        // table is keyed by tag_table/tag_value and would be dead weight in
        // event stores that don't use tags at all).
        if (TagTypes.Count > 0)
        {
            yield return new DcbTagVersionTable(this);

            // #6035: every value that table holds comes from here, so a row deleted by a tombstone and
            // created again can never match a capture of the old one.
            yield return DcbTagVersionTable.BuildSequence(this);
        }
    }
}
