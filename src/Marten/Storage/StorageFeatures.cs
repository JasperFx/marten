#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Marten.Events;
using Marten.Events.Daemon;
using StreamState = JasperFx.Events.StreamState;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Schema;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Storage;

[UnconditionalSuppressMessage("Trimming", "IL2070",
    Justification = "Class-level: reflects PublicMethods/PublicProperties on a Type whose runtime instance is preserved at the StoreOptions / projection-registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2087",
    Justification = "Class-level: generic method/type argument flows reflective Type values into a DAM-annotated target. Source preserved at the registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2090",
    Justification = "Class-level: generic class type-argument flow on the aggregator / storage instantiation. Types preserved at the projection-registration boundary.")]
public class StorageFeatures: IFeatureSchema, IDescribeMyself
{
    private readonly Ref<ImHashMap<Type, IDocumentMappingBuilder>> _builders =
        Ref.Of(ImHashMap<Type, IDocumentMappingBuilder>.Empty);

    private readonly ThreadLocal<IList<Type>> _buildingList = new();

    private readonly Ref<ImHashMap<Type, DocumentMapping>> _documentMappings =
        Ref.Of(ImHashMap<Type, DocumentMapping>.Empty);

    // #6293: every first build of a document mapping runs under this lock, so each type is built exactly once and
    // published only once it is validated. It is reentrant, which a mapping that builds another one on the same
    // thread (a foreign key) needs. One lock rather than one Lazy per type: two threads building two types that
    // need each other would wait on each other forever, where one thread reports the cycle.
    private readonly Lock _mappingBuildLock = new();

    private readonly Ref<ImHashMap<Type, IFeatureSchema>> _features =
        Ref.Of(ImHashMap<Type, IFeatureSchema>.Empty);

    private readonly Ref<ImHashMap<Type, IDocumentMapping>> _mappings =
        Ref.Of(ImHashMap<Type, IDocumentMapping>.Empty);

    private readonly StoreOptions _options;

    private ImHashMap<Type, IEnumerable<Type>> _typeDependencies = ImHashMap<Type, IEnumerable<Type>>.Empty;

    internal StorageFeatures(StoreOptions options)
    {
        _options = options;

        SystemFunctions = new SystemFunctions(options);
    }

    /// <summary>
    ///     Additional Postgresql tables, functions, or sequences to be managed by this DocumentStore
    /// </summary>
    public List<ISchemaObject> ExtendedSchemaObjects { get; } = new();

    /// <summary>
    ///     #6273: whether a unit of work carrying an operation that reports <paramref name="featureType" /> as its
    ///     document type has any storage to check at runtime. Queued SQL (<c>QueueSqlCommand</c>), flat table
    ///     writes and natural key claims all report <see cref="StorageFeatures" />, whose only schema objects are
    ///     <see cref="ExtendedSchemaObjects" />. With none of those there is nothing to create, and
    ///     <see cref="AllActiveFeatures" /> leaves this feature out, so an eager apply never marks it checked.
    ///     Asking Weasel anyway cost a migration with zero objects behind the in-process migration lock on the
    ///     first commit of every process, which timed out other committing threads when the database stalled.
    /// </summary>
    internal bool HasRuntimeStorageFor(Type featureType)
    {
        return featureType != typeof(StorageFeatures) || ExtendedSchemaObjects.Count > 0;
    }

    private readonly List<Weasel.Postgresql.Tables.Table> _tablesPartitionedPerTenant = new();

    /// <summary>
    ///     Partition one of your own tables per tenant, the same way Marten partitions its document tables
    ///     under Marten-managed tenant partitioning: LIST partitions on <c>tenant_id</c>, one per tenant, created
    ///     when a tenant is added. The table gets the store's tenant partition manager, <c>tenant_id</c> joins its
    ///     primary key (PostgreSQL requires the partition key in it), and schema migrations leave the per-tenant
    ///     partitions alone, so re-applying the schema to a database that already has tenants never rebuilds the
    ///     table. The table is added to <see cref="ExtendedSchemaObjects" /> if it is not there already.
    /// </summary>
    /// <remarks>
    ///     The store must use Marten-managed tenant partitioning
    ///     (<c>Policies.PartitionMultiTenantedDocumentsUsingMartenManagement()</c>,
    ///     <c>Events.UseTenantPartitionedEvents</c> or sharded tenancy), otherwise building the store throws.
    /// </remarks>
    /// <param name="table">A table with a <c>tenant_id</c> column</param>
    public void PartitionPerTenant(Weasel.Postgresql.Tables.Table table)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (!table.HasColumn(TenantIdColumn.Name))
        {
            throw new ArgumentException(
                $"Table {table.Identifier} needs a '{TenantIdColumn.Name}' column to be partitioned per tenant", nameof(table));
        }

        if (!_tablesPartitionedPerTenant.Contains(table))
        {
            _tablesPartitionedPerTenant.Add(table);
        }

        if (!ExtendedSchemaObjects.Contains(table))
        {
            ExtendedSchemaObjects.Add(table);
        }
    }

    // #5684: applied from StoreOptions.Validate(), once every way of turning on Marten-managed tenant
    // partitioning has had its chance to create the partition manager
    internal void ApplyTenantPartitioning(MartenManagedTenantListPartitions? tenantPartitions)
    {
        if (_tablesPartitionedPerTenant.Count == 0) return;

        if (tenantPartitions == null)
        {
            var tables = _tablesPartitionedPerTenant.Select(x => x.Identifier.QualifiedName).Join(", ");
            throw new InvalidOperationException(
                $"Storage.PartitionPerTenant() was called for {tables}, but this store does not use Marten-managed tenant partitioning. " +
                $"Turn it on with {nameof(StoreOptions.Policies)}.{nameof(StoreOptions.PoliciesExpression.PartitionMultiTenantedDocumentsUsingMartenManagement)}(), " +
                $"Events.UseTenantPartitionedEvents or sharded tenancy.");
        }

        foreach (var table in _tablesPartitionedPerTenant)
        {
            if (table.Partitioning is Weasel.Postgresql.Tables.Partitioning.ListPartitioning list &&
                ReferenceEquals(list.PartitionManager, tenantPartitions.Partitions))
            {
                continue;
            }

            table.PartitionByList(TenantIdColumn.Name).UsePartitionManager(tenantPartitions.Partitions);

            // The same exemption Marten's own tables get (#4706, #4753): the per-tenant partitions are created
            // as tenants are added, so the schema diff must not treat them as unexpected and rebuild the table
            table.IgnorePartitionsInMigration = true;

            if (table.PrimaryKeyColumns.Count > 0 && !table.PrimaryKeyColumns.Contains(TenantIdColumn.Name))
            {
                table.ModifyColumn(TenantIdColumn.Name).AsPrimaryKey();
            }
        }
    }

    internal SystemFunctions SystemFunctions { get; }

    internal IEnumerable<DocumentMapping> AllDocumentMappings =>
        _documentMappings.Value.Enumerate().Select(x => x.Value);

    internal IEnumerable<DocumentMapping> DocumentMappingsWithSchema =>
        _documentMappings.Value.Enumerate().Where(x => !x.Value.SkipSchemaGeneration).Select(x => x.Value);

    /// <summary>
    ///     Registered document types — i.e. anything that <see cref="MartenRegistry.For{T}"/>
    ///     queued for mapping, plus anything Marten itself registered (e.g. DeadLetterEvent).
    ///     Reads only the registration map; does <b>not</b> trigger <see cref="DocumentMapping.CompileAndValidate"/>
    ///     and therefore preserves the lazy-materialisation invariant from
    ///     <see href="https://github.com/JasperFx/marten/issues/4303">marten#4303</see>
    ///     (configuration errors must surface on first session use, not at <c>DocumentStore.For</c>).
    ///     Order is registration order, which is not stable across runs — callers that hash
    ///     this list must sort it.
    /// </summary>
    internal IEnumerable<Type> RegisteredDocumentTypes =>
        _builders.Value.Enumerate().Select(pair => pair.Key);

    void IFeatureSchema.WritePermissions(Migrator rules, TextWriter writer)
    {
        // Nothing
    }

    IEnumerable<Type> IFeatureSchema.DependentTypes()
    {
        yield break;
    }

    ISchemaObject[] IFeatureSchema.Objects => ExtendedSchemaObjects.ToArray();

    string IFeatureSchema.Identifier => "Extended";

    Migrator IFeatureSchema.Migrator => _options.Advanced.Migrator;

    Type IFeatureSchema.StorageType => typeof(StorageFeatures);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal DocumentMapping Build(Type type, StoreOptions options)
    {
        if (_buildingList.IsValueCreated)
        {
            if (_buildingList.Value!.Contains(type))
            {
                throw new InvalidOperationException(
                    $"Cyclic dependency between documents detected. The types are: {_buildingList.Value.Select(x => x.FullNameInCode()).Join(", ")}");
            }
        }
        else
        {
            _buildingList.Value = new List<Type>();
        }

        if (_builders.Value.TryFind(type, out var builder))
        {
            _buildingList.Value.Add(type);

            // The list is per thread and outlives this call. A build that throws has to take its
            // type back out, or the next build of that type on this thread is reported as a cycle.
            try
            {
                var mapping = builder.Build(options);
                _options.applyPostPolicies(mapping);
                return mapping;
            }
            finally
            {
                _buildingList.Value.Remove(type);
            }
        }

        var fallbackBuilder = typeof(DocumentMappingBuilder<>)
            .CloseAndBuildAs<IDocumentMappingBuilder>(type);
        var m = fallbackBuilder.Build(options);
        _options.applyPostPolicies(m);
        return m;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal void RegisterDocumentType(Type documentType)
    {
        if (!_builders.Value.Contains(documentType))
        {
            _builders.Swap(d => d.AddOrUpdate(documentType,
                typeof(DocumentMappingBuilder<>).CloseAndBuildAs<IDocumentMappingBuilder>(documentType))
            );
        }
    }

    internal DocumentMappingBuilder<T> BuilderFor<T>()
    {
        if (_builders.Value.TryFind(typeof(T), out var builder))
        {
            return (DocumentMappingBuilder<T>)builder;
        }

        // #5328: Schema.For<T>() is the earliest generic mention of a document type, so it is
        // the widest net for the AOT Type -> StorageFor<T>() bridge. Covers the Type-keyed
        // admin paths (document cleaner, TruncateTable, DeleteAllForTenant) that a read or
        // write of T may never have warmed.
        DocumentStorageResolvers.Register<T>();

        builder = new DocumentMappingBuilder<T>();
        _builders.Swap(d => d.AddOrUpdate(typeof(T), builder));

        return (DocumentMappingBuilder<T>)builder;
    }

    /// <summary>
    ///     marten#6420: change the mapping of a document type, and the one of its new version if there is one. That
    ///     happens when they are built, because it isn't known before that how many there are, or right away for a type
    ///     that was mapped already.
    /// </summary>
    internal void AlterMappingOf<T>(Action<DocumentMapping> alteration)
    {
        lock (_mappingBuildLock)
        {
            BuilderFor<T>().Alter = alteration;
            if (!_documentMappings.Value.TryFind(typeof(T), out var mapping)) return;

            alteration(mapping);
            if (mapping.NewVersion != null) alteration(mapping.NewVersion);
        }
    }

    internal void BuildAllMappings()
    {
        foreach (var pair in _builders.Value.ToArray())
        {
            // 9.0: DeadLetterEvent is registered unconditionally in
            // ApplyConfiguration but is only meant to participate in schema
            // generation when the event store is active (#4303). The eager
            // pre-#4303 path skipped this implicitly because materialization
            // was driven by AllActiveFeatures' conditional MappingFor call;
            // now that we're forcing materialization explicitly, replicate
            // that gate here so we don't conjure a dlq table for stores that
            // never use the event store.
            if (pair.Key == typeof(DeadLetterEvent)
                && !_options.Events.As<EventGraph>().IsActive(_options))
            {
                continue;
            }

            // Just forcing them all to be built
            FindMapping(pair.Key);
        }

        // This needs to be done second so that it can pick up any subclass
        // relationships. #5351: a published type backed by custom projection storage still
        // materializes here -- PublishedTypes() is deliberately untouched -- but MappingFor
        // marks its mapping SkipSchemaGeneration so no mt_doc_ table is emitted for it.
        foreach (var documentType in _options.Projections.AllPublishedTypes()) FindMapping(documentType);
    }

    /// <summary>
    ///     Register custom storage features
    /// </summary>
    /// <param name="feature"></param>
    public void Add(IFeatureSchema feature)
    {
        if (!_features.Value.Contains(feature.StorageType))
        {
            _features.Swap(d => d.AddOrUpdate(feature.StorageType, feature));
        }
    }

    /// <summary>
    ///     Register custom storage features by type. Type must have either a no-arg, public
    ///     constructor or a constructor that takes in a single StoreOptions parameter
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void Add<T>() where T : IFeatureSchema
    {
        var ctor = typeof(T).GetTypeInfo().GetConstructor(new[] { typeof(StoreOptions) });

        IFeatureSchema feature;
        if (ctor != null)
        {
            feature = Activator.CreateInstance(typeof(T), _options)!
                .As<IFeatureSchema>();
        }
        else
        {
            feature = Activator.CreateInstance(typeof(T))!.As<IFeatureSchema>();
        }

        Add(feature);
    }

    internal DocumentMapping MappingFor(Type documentType)
    {
        if (_documentMappings.Value.TryFind(documentType, out var value)) return value;

        lock (_mappingBuildLock)
        {
            if (_documentMappings.Value.TryFind(documentType, out value)) return value;

            return buildAndPublishMapping(documentType);
        }
    }

    private readonly ThreadLocal<Type?> _newVersionBeingBuilt = new();

    /// <summary>
    ///     marten#6420: whether the mapping this thread is building for a document type is the one for the version the
    ///     code moves to, rather than for the prior version that is kept.
    /// </summary>
    internal bool IsBuildingNewVersionOf(Type documentType) => _newVersionBeingBuilt.Value == documentType;

    /// <summary>
    ///     marten#6420: whether a document type has a mapping already, and one that knows nothing about the versions of
    ///     its projection
    /// </summary>
    internal bool IsMappedWithoutVersions(Type documentType) =>
        _documentMappings.Value.TryFind(documentType, out var mapping) &&
        mapping is { IsKeptPriorVersion: false, IsOnlyInNewVersion: false };

    /// <summary>
    ///     marten#6420: a mapping as the configuration has it, before a version is added to the name of its table
    /// </summary>
    internal DocumentMapping BuildWithoutVersion(Type documentType)
    {
        var before = _withoutVersion.Value;
        _withoutVersion.Value = documentType;
        try
        {
            return Build(documentType, _options);
        }
        finally
        {
            _withoutVersion.Value = before;
        }
    }

    private readonly ThreadLocal<Type?> _withoutVersion = new();

    internal bool IsBuildingWithoutVersion(Type documentType) => _withoutVersion.Value == documentType;

    // marten#6420: built from the same configuration as the type's own mapping, except for the name of the table
    private void addNewVersion(DocumentMapping mapping)
    {
        if (_options.Projections?.FindKeptDocument(mapping.DocumentType) is not { } kept) return;

        mapping.IsOnlyInNewVersion = kept.Prior == null;
        mapping.IsKeptPriorVersion = kept.Prior != null;
        if (kept.Prior == null || kept.Current == null) return;

        _newVersionBeingBuilt.Value = mapping.DocumentType;
        try
        {
            mapping.NewVersion = Build(mapping.DocumentType, _options);
            mapping.NewVersion.CompileAndValidate();
        }
        finally
        {
            _newVersionBeingBuilt.Value = null;
        }

        PriorVersionMapping.SeparateIndexNames(mapping, mapping.NewVersion, kept.PriorVersion, kept.Version);
    }

    /// <summary>
    ///     marten#6420: leave everything out of the mapping of a prior version that its table does not have. The table was
    ///     built by an earlier release, and it is not altered to match what the current code would have built.
    /// </summary>
    /// <param name="documentType">The document of a projection that keeps its prior version</param>
    /// <param name="tables">The table of the prior version in every database that has it</param>
    internal void FitPriorVersionToItsTable(Type documentType, IReadOnlyCollection<Table> tables)
    {
        lock (_mappingBuildLock)
        {
            var mapping = MappingFor(documentType);
            if (mapping.FitsItsTable) return;

            var columns = tables.SelectMany(x => PriorVersionMapping.ColumnsToLeaveOut(mapping, x)).ToHashSet();
            if (columns.Count == 0)
            {
                mapping.FitsItsTable = true;
                return;
            }

            buildAndPublishMapping(documentType, columns).FitsItsTable = true;
        }

        ((ProviderGraph)_options.Providers).Forget(documentType);
    }

    /// <summary>
    ///     marten#6420: the same for a store that was not started by a host and is used without a daemon. Finding out
    ///     cannot wait for an asynchronous call, because the SQL of a query is written before there is one.
    /// </summary>
    internal void EnsurePriorVersionFitsItsTable(DocumentMapping mapping)
    {
        // With several databases there is no telling which one to ask here
        if (!mapping.IsKeptPriorVersion || mapping.FitsItsTable || _options.Tenancy is not DefaultTenancy tenancy) return;

        var table = new Table(mapping.TableName);
        using var conn = tenancy.Default.Database.CreateConnection();
        conn.Open();

        var delta = SynchronousFeatureMigration.Determine(conn, _options.Advanced.Migrator, [table]).Deltas
            .OfType<TableDelta>().Single();

        FitPriorVersionToItsTable(mapping.DocumentType, delta.Actual == null ? [] : [delta.Actual]);
    }

    private DocumentMapping buildAndPublishMapping(Type documentType, IReadOnlySet<string>? leaveOut = null)
    {
        // Whether this type was explicitly registered (via Schema.For<T>()
        // or AddMappingFor) decides whether we apply CompileAndValidate.
        // Master's eager pre-#4303 path only validated registered types;
        // fallback-built mappings for live-aggregation-only targets (no
        // Id, no persistence) deliberately skipped validation. Preserve
        // that distinction now that validation is lazy.
        var explicitlyRegistered = _builders.Value.TryFind(documentType, out _);

        var value = Build(documentType, _options);

        // #5351: a type whose projection storage was substituted is not a Marten document at
        // all -- an EF Core projection's aggregate lives in a DbContext-mapped table, and
        // Marten never reads or writes mt_doc_<tdoc> for it. Left in schema generation it
        // produces an empty table nothing uses, and under the ordinary AutoCreate.None
        // deployment shape AssertDatabaseMatchesConfigurationAsync then reports that table
        // MISSING against a schema built by a migration pass that did not register the
        // projection. Worse, an EF entity keyed on anything but Id -- which EF Core is
        // perfectly happy with -- has no IdMember for Marten's document conventions to find,
        // so DocumentTable's constructor throws InvalidDocumentException out of *every*
        // full-schema operation: ApplyAllConfiguredChangesToDatabaseAsync,
        // AssertDatabaseMatchesConfigurationAsync, CreateMigrationAsync, ResetAllData and the
        // db-apply / db-patch commands.
        //
        // CustomProjectionStorageProviders is the authoritative "this type's data is NOT in
        // Marten document storage" registry: RegisterEfCoreStorage writes it, the write path
        // (DocumentSessionBase.FetchProjectionStorageAsync) reads it to skip
        // EnsureStorageExistsAsync, and rebuild teardown reads it too since #5329/#5350.
        // Keying off it here puts all three on one source of truth, and fixes the class of
        // defect rather than the EF Core instance of it -- the registry is public API, so any
        // future custom storage provider would otherwise re-import this bug.
        //
        // Marking the mapping is the shape #5264 settled on for the same failure mode, and
        // DocumentMappingsWithSchema already honours the flag. Doing it here, at the one
        // point where every mapping is born, makes it independent of whether a full-schema
        // operation ran first -- unlike a filter in BuildAllMappings, which would leave
        // DeleteDocumentsExceptAsync (it enumerates DocumentMappingsWithSchema directly)
        // still trying to truncate a table that was never created.
        //
        // Note that ProjectionBase.PublishedTypes() is deliberately NOT narrowed to achieve
        // this: #5169 is the cautionary tale, and composite projection teardown depends on
        // that traversal yielding the full set.
        if (_options.CustomProjectionStorageProviders.ContainsKey(documentType))
        {
            value.SkipSchemaGeneration = true;
        }

        // 9.0: Validation moved here from ApplyConfiguration's eager loop
        // (#4303). Each newly-materialized mapping is validated on first
        // access so AddMarten no longer has to walk every registered
        // document type, but configuration errors still surface — they
        // surface on the first session that touches the affected type
        // rather than at host build time. Documented in the 9.0 migration
        // guide as a behavioral shift. Live-aggregation-only types
        // (e.g. an aggregate without an Id used solely with
        // AggregateStreamAsync<T>) are not validated to match master.
        //
        // #6293: validated BEFORE it is published. Published first, a mapping that then failed validation was
        // already visible to every other thread, and stayed cached, so only the first caller saw the error.
        // And CompileAndValidate swaps in the strong-typed id member, which a LINQ query on another thread
        // could miss, querying the id through a JSON locator instead.
        if (explicitlyRegistered)
        {
            value.CompileAndValidate();
        }

        addNewVersion(value);

        if (leaveOut != null)
        {
            if (_documentMappings.Value.TryFind(documentType, out var before))
            {
                PriorVersionMapping.TakeOverIndexes(before, value);
            }

            PriorVersionMapping.LeaveOut(value, leaveOut);
            _mappings.Swap(d => d.AddOrUpdate(documentType, value));
        }

        _documentMappings.Swap(d => d.AddOrUpdate(documentType, value));

        // 9.0: Flatten this mapping's SubClasses into _mappings and
        // _features as part of materialization so subclass-only callers
        // (FindMapping, FindFeature, BulkInsertAsync<SubClass>, schema
        // migration for a sub-type) don't need a prior eager pass.
        // Mirrors what PostProcessConfiguration used to do up-front.
        if (!value.SkipSchemaGeneration)
        {
            foreach (var subClass in value.SubClasses)
            {
                _mappings.Swap(d => d.AddOrUpdate(subClass.DocumentType, subClass));
                _features.Swap(d => d.AddOrUpdate(subClass.DocumentType, subClass.Parent.Schema));
            }
        }

        return value;
    }

    /// <summary>
    ///     The mapping that owns the table <paramref name="documentType" /> is stored in: the hierarchy's root
    ///     mapping for a registered sub-class, else the type's own mapping. Used where only the table matters,
    ///     such as the target of a foreign key, where building the sub-class a mapping of its own would name an
    ///     empty table no document is stored in (#6448).
    /// </summary>
    internal DocumentMapping MappingForStorageTable(Type documentType)
    {
        ArgumentNullException.ThrowIfNull(documentType);

        if (_documentMappings.Value.TryFind(documentType, out var existing)) return existing;

        var candidates = new List<Type>();
        for (var ancestor = documentType.BaseType;
             ancestor != null && ancestor != typeof(object);
             ancestor = ancestor.BaseType)
        {
            candidates.Add(ancestor);
        }

        candidates.AddRange(documentType.GetInterfaces());

        foreach (var candidate in candidates)
        {
            if (!_builders.Value.TryFind(candidate, out _)) continue;

            var root = MappingFor(candidate);
            if (root.SubClasses.Any(x => x.DocumentType == documentType))
            {
                return root;
            }
        }

        return MappingFor(documentType);
    }

    internal IDocumentMapping FindMapping(Type documentType)
    {
        ArgumentNullException.ThrowIfNull(documentType);

        if (!_mappings.Value.TryFind(documentType, out var value))
        {
            // 9.0: BuildAllMappings is no longer eager (#4303), so a subclass
            // looked up on its own (without the parent ever being touched)
            // wouldn't show up in AllDocumentMappings. Walk the type chain
            // and the implemented-interfaces set, force-materializing any
            // registered ancestor so its SubClasses declarations populate.
            // This is targeted: we only materialize candidates that the
            // queried type actually inherits from, not every builder.
            for (var ancestor = documentType.BaseType;
                 ancestor != null && ancestor != typeof(object);
                 ancestor = ancestor.BaseType)
            {
                if (_builders.Value.TryFind(ancestor, out _))
                {
                    MappingFor(ancestor);
                }
            }
            foreach (var iface in documentType.GetInterfaces())
            {
                if (_builders.Value.TryFind(iface, out _))
                {
                    MappingFor(iface);
                }
            }

            var subclass = AllDocumentMappings.SelectMany(x => x.SubClasses)
                .FirstOrDefault(x => x.DocumentType == documentType) as IDocumentMapping;

            value = subclass ?? MappingFor(documentType);
            _mappings.Swap(d => d.AddOrUpdate(documentType, value));

            assertNoDuplicateDocumentAliases();
        }

        return value;
    }

    internal void AddMapping(IDocumentMapping mapping)
    {
        _mappings.Swap(d => d.AddOrUpdate(mapping.DocumentType, mapping));
    }


    private void assertNoDuplicateDocumentAliases()
    {
        var duplicates =
            AllDocumentMappings.Where(x => !x.StructuralTyped)
                .GroupBy(x => $"{x.DatabaseSchemaName}.{x.Alias}")
                .Where(x => x.Count() > 1)
                .ToArray();

        if (duplicates.Length != 0)
        {
            var message = duplicates
                    // We are making it legal to use the same document alias across different schemas
                .Select(group =>
            {
                return
                    $"Document types {group.Select(x => x.DocumentType.FullName!).Join(", ")} all have the same document alias '{group.Key}'. You must explicitly make document type aliases to disambiguate the database schema objects";
            }).Join("\n");

            throw new AmbiguousDocumentTypeAliasesException(message);
        }
    }

    /// <summary>
    ///     Retrieve an IFeatureSchema for the designated type
    /// </summary>
    /// <param name="featureType"></param>
    /// <returns></returns>
    public IFeatureSchema FindFeature(Type featureType)
    {
        if (_features.Value.TryFind(featureType, out var schema))
        {
            return schema;
        }

        if (_options.EventGraph.AllEvents().Any(x => x.DocumentType == featureType))
        {
            return _options.EventGraph;
        }

        if (featureType == typeof(StorageFeatures))
        {
            return this;
        }

        // 9.0: With lazy mapping materialization (#4303) a subclass-only
        // feature lookup (e.g. EnsureStorageExistsAsync(typeof(SuperUser))
        // when User is the registered parent) can't be served from
        // _features yet. Route through FindMapping so its type-chain walk
        // materializes the parent, populates _features for the subclass,
        // and we can complete the lookup correctly. If that still doesn't
        // produce a feature entry the type is genuinely a top-level
        // mapping and MappingFor.Schema is the right answer.
        FindMapping(featureType);
        if (_features.Value.TryFind(featureType, out schema))
        {
            return schema;
        }

        return MappingFor(featureType).Schema;
    }

    internal void PostProcessConfiguration()
    {
        if (_options.Advanced.UseNGramSearchWithUnaccent)
            ExtendedSchemaObjects.Add(new Extension("unaccent"));

        SystemFunctions.AddSystemFunction(_options, "mt_immutable_timestamp", "text");
        SystemFunctions.AddSystemFunction(_options, "mt_immutable_timestamptz", "text");
        SystemFunctions.AddSystemFunction(_options, "mt_immutable_time", "text");
        SystemFunctions.AddSystemFunction(_options, "mt_immutable_date", "text");
        SystemFunctions.AddSystemFunction(_options, "mt_grams_vector", "text,boolean");
        SystemFunctions.AddSystemFunction(_options, "mt_grams_query", "text,boolean");
        SystemFunctions.AddSystemFunction(_options, "mt_grams_array", "text,boolean");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_append", "jsonb,text[],jsonb,boolean,jsonb");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_append_key_value", "jsonb,text[],jsonb,boolean");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_copy", "jsonb,text[],text[]");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_duplicate", "jsonb,text[],jsonb");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_fix_null_parent", "jsonb,text[]");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_increment", "jsonb,text[],numeric");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_insert", "jsonb,text[],jsonb,integer,boolean");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_move", "jsonb,text[],text");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_path_to_array", "text,char(1)");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_remove", "jsonb,text[],jsonb");
        // GH-6383: Remove by value under the default RemoveAction.RemoveFirst
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_remove_first", "jsonb,text[],jsonb");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_remove_key", "jsonb,text[],text");
        SystemFunctions.AddSystemFunction(_options, "mt_jsonb_patch", "jsonb,jsonb");
        SystemFunctions.AddSystemFunction(_options, "mt_safe_unaccent", "boolean,text");

        Add(SystemFunctions);

        Add(_options.EventGraph);


        _features.Swap(d => d.AddOrUpdate(typeof(StreamState), _options.EventGraph));
        _features.Swap(d => d.AddOrUpdate(typeof(StreamAction), _options.EventGraph));
        _features.Swap(d => d.AddOrUpdate(typeof(IEvent), _options.EventGraph));

        _mappings.Swap(d => d.AddOrUpdate(typeof(IEvent), new EventQueryMapping(_options)));

        foreach (var mapping in DocumentMappingsWithSchema)
        {
            foreach (var subClass in mapping.SubClasses)
            {
                _mappings.Swap(d => d.AddOrUpdate(subClass.DocumentType, subClass));
                _features.Swap(d => d.AddOrUpdate(subClass.DocumentType, subClass.Parent.Schema));
            }
        }
    }

    internal IEnumerable<IFeatureSchema> AllActiveFeatures(IMartenDatabase database)
    {
        // 9.0: AllActiveFeatures is the entry point for full-schema operations
        // (ApplyAllConfiguredChangesToDatabaseAsync, the CLI tools). Force every
        // registered document type to materialize before enumerating
        // DocumentMappingsWithSchema so we don't silently miss types after #4303
        // moved BuildAllMappings off the cold-start path.
        BuildAllMappings();

        yield return SystemFunctions;

        if (_options.Events.As<EventGraph>().IsActive(_options))
        {
            MappingFor(typeof(DeadLetterEvent)).DatabaseSchemaName = _options.Events.DatabaseSchemaName;
        }

        var mappings = DocumentMappingsWithSchema
            .OrderBy(x => x.DocumentType.Name)
            .TopologicalSort(m => m.ReferencedTypes()
                .Select(MappingFor));

        if (ExtendedSchemaObjects.Any())
        {
            yield return this;
        }

        foreach (var mapping in mappings) yield return mapping.Schema;

        if (SequenceIsRequired())
        {
            // #5665: SequenceFeature, not Sequences. This method is the enumeration path — it feeds
            // AllObjects(), ToDatabaseScript() and so db-dump — and reading `database.Sequences`
            // applies the mt_hilo DDL as a side effect of its Lazy. One int-id document was enough
            // to make listing the schema connect to the database and provision. The feature still
            // appears in the list, so an apply or a patch covers mt_hilo exactly as before.
            yield return database.SequenceFeature;
        }

        if (_options.Events.As<EventGraph>().IsActive(_options))
        {
            yield return _options.EventGraph;
        }

        // Features explicitly registered via Storage.Add() that aren't one of Marten's built-ins already
        // yielded above. The assembly check is the proxy for "built-in": SystemFunctions, the EventGraph,
        // and every document mapping schema live in the Marten assembly and are yielded directly above, so
        // they must not be re-emitted here (a double-yield reruns their DDL — e.g. "column already exists").
        // A feature FOLDED INTO the Marten assembly but contributed by an opt-in extension carries the
        // IExtensionFeatureSchema marker (e.g. TimescaleDBFeatureSchema, #4980) so it is still yielded here,
        // after the document/event tables, so its create_hypertable / continuous-aggregate DDL lands once the
        // underlying tables exist.
        var custom = _features.Value.ToArray().Select(e => e.Value)
            .Where(x => x.GetType().Assembly != GetType().Assembly || x is IExtensionFeatureSchema).ToArray();

        foreach (var featureSchema in custom) yield return featureSchema;

        // #4863/#4855: the Marten-managed tenant partition registry (mt_tenant_partitions) is
        // registered as a feature, but its type — DatabaseScopedTenantPartitions — now lives in the
        // Marten assembly, so the assembly-based `custom` filter above excludes it (the plain Weasel
        // ManagedListPartitions it replaced was in the Weasel assembly and so slipped through). Yield
        // it explicitly so the registry table is materialized on EVERY database of the store during a
        // full apply, not only on databases that happen to get an explicit provisioning touch. Under
        // sharded tenancy the projection coordinator reads each shard's own mt_tenant_partitions to
        // expand per-tenant agents; a shard that never had that table created would fail every
        // leadership polling cycle with 42P01. Guard against a double-yield in case a future partition
        // manager type lands back in a non-Marten assembly (then `custom` would already include it).
        var tenantPartitions = _options.TenantPartitions?.Partitions;
        if (tenantPartitions != null && !custom.Contains(tenantPartitions))
        {
            yield return tenantPartitions;
        }
    }

    internal bool SequenceIsRequired()
    {
        return DocumentMappingsWithSchema.Any(x => x.IdStrategy.IsNumeric);
    }

    internal IEnumerable<Type> GetTypeDependencies(Type type)
    {
        if (_typeDependencies.TryFind(type, out var deps))
        {
            return deps;
        }

        deps = determineTypeDependencies(type);
        _typeDependencies = _typeDependencies.AddOrUpdate(type, deps);

        return deps;
    }

    private IEnumerable<Type> determineTypeDependencies(Type type)
    {
        if (type == typeof(StorageFeatures)) return Array.Empty<Type>();

        var mapping = FindMapping(type);
        var documentMapping = mapping as DocumentMapping ?? (mapping as SubClassMapping)?.Parent;
        if (documentMapping == null)
        {
            return Enumerable.Empty<Type>();
        }


        return documentMapping.ReferencedTypes()
            .SelectMany(keyDefinition =>
            {
                var results = new List<Type>();
                // If the reference type has sub-classes, also need to insert/update them first too
                if (FindMapping(keyDefinition) is DocumentMapping referenceMappingType &&
                    referenceMappingType.SubClasses.Any())
                {
                    results.AddRange(referenceMappingType.SubClasses.Select(s => s.DocumentType));
                }

                results.Add(keyDefinition);
                return results;
            });
    }


    /// <summary>
    ///     Used to support MartenRegistry.Include()
    /// </summary>
    /// <param name="includedStorage"></param>
    internal void IncludeDocumentMappingBuilders(StorageFeatures includedStorage)
    {
        foreach (var builder in includedStorage._builders.Value.ToArray().Select(x => x.Value))
        {
            if (_builders.Value.TryFind(builder.DocumentType, out var existing))
            {
                existing.Include(builder);
            }
            else
            {
                _builders.Swap(d => d.AddOrUpdate(builder.DocumentType, builder));
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    OptionsDescription IDescribeMyself.ToDescription()
    {
        var description = new OptionsDescription(this);
        foreach (var mapping in AllDocumentMappings)
        {
            description.Children[mapping.DocumentType.FullNameInCode()] = new OptionsDescription(mapping);
        }

        return description;
    }
}
