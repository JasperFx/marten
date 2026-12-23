using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.ContainerScoped;
using JasperFx.Events.Subscriptions;
using Marten.Events.Aggregation;
using Marten.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Marten.Events.Projections;

[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "Class-level: parameter receives a DAM-annotated Type from a reflective lookup whose source type is preserved at the StoreOptions / projection-registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "Class-level: generic type argument doesn't carry the DAM annotation of its target. The argument types flow in from StoreOptions / projection-registration on the caller side and are preserved by the trimmer at that boundary.")]
internal interface ICompositeProjectionServiceSource
{
    void AttachServiceProvider(IServiceProvider services);
}

public class CompositeProjection : CompositeProjection<IDocumentOperations, IQuerySession>
{
    private readonly StoreOptions _options;
    private IServiceProvider? _services;

    internal CompositeProjection(string name, StoreOptions options, ProjectionOptions parent) : base(name)
    {
        _options = options;
    }

    internal void AttachServiceProvider(IServiceProvider services)
    {
        _services = services;

        // marten#6420: a member that only the prior version has needs them too
        foreach (var source in AllProjections().Concat(PriorProjections()).Concat(DescribedPriorProjections()).Distinct()
                     .OfType<ICompositeProjectionServiceSource>())
        {
            source.AttachServiceProvider(services);
        }
    }

    /// <summary>
    ///     marten#6420: keep running <paramref name="version" /> of this composite next to the current version, and keep
    ///     serving readers from it while the current version is built. Remove this call in a later deployment, once the
    ///     current version has caught up.
    /// </summary>
    /// <remarks>
    ///     Every member runs in both versions, with document tables and progression of its own in each. The members of a
    ///     later stage only see what the stages before it produced in the same version. The prior version performs the
    ///     side effects of all members, and the current version builds silently.
    /// </remarks>
    /// <param name="version">The version that is being served, lower than the current one</param>
    /// <param name="configure">
    ///     What is different about the members of the prior version. A member that is not mentioned runs the same code in
    ///     both versions.
    /// </param>
    public void KeepPriorVersion(uint version, Action<PriorCompositeVersion>? configure = null)
    {
        var prior = new PriorCompositeVersion(_options, () => _services);
        configure?.Invoke(prior);
        keepPriorVersion(version, prior);
    }

    /// <summary>
    ///     marten#6420: the members of this composite changed after <paramref name="version" />. It says what was different in
    ///     that version and in every version before it, so one release fits environments that serve different versions. Use it
    ///     once for each version after which something changed, and remove it when nothing serves that version anymore.
    /// </summary>
    /// <remarks>
    ///     It is about the members as they were in the version right after it. It only matters while a prior version is kept,
    ///     see <see cref="CompositeProjection{TOperations,TQuerySession}.KeepPriorVersion()" />.
    /// </remarks>
    /// <param name="version">The last version with these differences</param>
    /// <param name="configure">What was different about the members</param>
    public void UpToVersion(uint version, Action<PriorCompositeVersion> configure)
    {
        var prior = new PriorCompositeVersion(_options, () => _services);
        configure(prior);
        upToVersion(version, prior);
    }

    private readonly Dictionary<Type, uint> _versionedDocuments = new();

    /// <summary>
    ///     Give the documents of a member that is not an aggregate, like an event projection, a table for each version of
    ///     this composite. The table of version 5 is <c>mt_doc_[document]_5</c>, as it is for an aggregate.
    /// </summary>
    /// <remarks>
    ///     This is needed to use <see cref="KeepPriorVersion" /> with such a member, because both versions would write to
    ///     the same table without it. It has to stay in the configuration afterwards.
    /// </remarks>
    /// <param name="sinceVersion">
    ///     The first version of this composite with a table of its own. Every version before that has the table without a
    ///     version in its name.
    /// </param>
    /// <typeparam name="T">The document type that the member writes</typeparam>
    public void VersionDocument<T>(uint sinceVersion) where T : notnull => _versionedDocuments[typeof(T)] = sinceVersion;

    /// <summary>
    ///     marten#6420: whether the table of a document that is not an aggregate has the version in its name
    /// </summary>
    internal bool HasOwnTableFor(Type documentType, uint version) =>
        _versionedDocuments.TryGetValue(documentType, out var since) && version >= since;

    internal bool IsVersioned(Type documentType) => _versionedDocuments.ContainsKey(documentType);

    /// <summary>
    /// Add a snapshot (self-aggregating) projection to this composite.
    /// </summary>
    /// <param name="stageNumber">Optionally move the execution of this snapshot projection to a later stage. The default is 1</param>
    /// <typeparam name="T">The aggregated entity type</typeparam>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public MartenRegistry.DocumentMappingExpression<T> Snapshot<T>(int stageNumber = 1)
    {
        if (typeof(T).CanBeCastTo<ProjectionBase>())
        {
            throw new InvalidOperationException(
                $"This registration mechanism can only be used for an aggregate type that is 'self-aggregating'. Please use the Projections.Add() API instead to register {typeof(T).FullNameInCode()}");
        }

        // Make sure there's a DocumentMapping for the aggregate
        var expression = _options.Schema.For<T>();

        // Found out once: a mapping applies the policies, and those ask this composite for its prior version
        var identityType = new DocumentMapping(typeof(T), _options).IdType;
        StageFor(stageNumber).Add(SnapshotOf<T>(identityType), () => SnapshotOf<T>(identityType));

        return expression;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / Activator.CreateInstance. See Snapshot<T>().")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Document types are preserved at the projection registration boundary. See Snapshot<T>().")]
    internal static IProjectionSource<IDocumentOperations, IQuerySession> SnapshotOf<T>(Type identityType)
    {
        // jasperfx#1420: an [AggregateByTag] document is a single-tag projection over its identity member
        var source = AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag
            ? AggregateByTagProjections.Build(typeof(T), byTag.TagType, identityType)
            : typeof(SingleStreamProjection<,>).CloseAndBuildAs<ProjectionBase>(typeof(T), identityType);
        source.Lifecycle = ProjectionLifecycle.Async;

        source.AssembleAndAssertValidity();

        return (IProjectionSource<IDocumentOperations, IQuerySession>)source;
    }

    /// <summary>
    /// Add a projection to be executed within this composite. The stage number is optional
    /// </summary>
    /// <param name="projection"></param>
    /// <param name="stageNumber">Optionally move the execution of this snapshot projection to a later stage. The default is 1</param>
    public void Add(IProjectionSource<IDocumentOperations, IQuerySession> projection, int stageNumber = 1)
    {
        if (projection is ProjectionBase b) b.AssembleAndAssertValidity();

        StageFor(stageNumber).Add(projection);
    }

    /// <summary>
    /// Add a custom IProjection implementation to be executed within this composite.
    /// The projection will be wrapped internally for composite-safe execution.
    /// </summary>
    /// <param name="projection">The custom IProjection implementation</param>
    /// <param name="stageNumber">Optionally move the execution to a later stage. The default is 1</param>
    public void Add(IProjection projection, int stageNumber = 1)
    {
        var wrapper = new CompositeIProjectionSource(projection);
        StageFor(stageNumber).Add(wrapper);
    }

    /// <summary>
    /// Add a custom IProjection implementation to be executed within this composite, declaring what it
    /// writes so a rebuild can tear that data down first.
    /// </summary>
    /// <remarks>
    /// #5175: a raw <see cref="IProjection"/> describes neither its storage nor its teardown, so a
    /// composite rebuild has nothing to delete for it and would replay into surviving rows. Use this
    /// overload — typically <c>options => options.DeleteViewTypeOnTeardown&lt;MyView&gt;()</c> — for any
    /// custom projection that writes documents.
    /// </remarks>
    /// <param name="projection">The custom IProjection implementation</param>
    /// <param name="configure">Configure the member's async options, principally its teardown rules</param>
    /// <param name="stageNumber">Optionally move the execution to a later stage. The default is 1</param>
    public void Add(IProjection projection, Action<AsyncOptions> configure, int stageNumber = 1)
    {
        var wrapper = new CompositeIProjectionSource(projection);
        configure(wrapper.Options);
        StageFor(stageNumber).Add(wrapper);
    }

    /// <summary>
    /// Add a projection to be executed within this composite. The stage number is optional
    /// </summary>
    /// <param name="stageNumber">Optionally move the execution of this snapshot projection to a later stage. The default is 1</param>
    /// <typeparam name="T"></typeparam>
    public void Add<T>(int stageNumber = 1) where T : IProjectionSource<IDocumentOperations, IQuerySession>, new()
    {
        // marten#6420: the prior version that is kept gets an instance of its own
        StageFor(stageNumber).Add(create(), create);

        static IProjectionSource<IDocumentOperations, IQuerySession> create()
        {
            var projection = new T();
            if (projection is ProjectionBase b) b.AssembleAndAssertValidity();
            return projection;
        }
    }

    /// <summary>
    /// Add a projection that requires services from the application's IoC container to this composite.
    /// </summary>
    /// <param name="lifetime">
    /// The IoC lifecycle for the projection instance. Note that the Transient lifetime will still be
    /// treated as Scoped.
    /// </param>
    /// <param name="stageNumber">Optionally move the execution to a later stage. The default is 1</param>
    /// <param name="configure">Optional configuration of the projection name, version, event filtering, and async execution</param>
    /// <typeparam name="TProjection">The projection type to add</typeparam>
    public void AddProjectionWithServices<TProjection>(ServiceLifetime lifetime = ServiceLifetime.Scoped,
        int stageNumber = 1, Action<ProjectionBase>? configure = null) where TProjection : class, IMartenRegistrable
    {
        StageFor(stageNumber).Add(create(false), () => create(true));

        CompositeProjectionWithServicesSource<TProjection> create(bool forPriorVersion)
        {
            var source = new CompositeProjectionWithServicesSource<TProjection>(lifetime, configure, forPriorVersion);
            if (_services != null) source.AttachServiceProvider(_services);
            return source;
        }
    }
}

[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "Class-level: generic type argument doesn't carry the DAM annotation of its target. The argument types flow in from StoreOptions / projection-registration on the caller side and are preserved by the trimmer at that boundary.")]
internal class CompositeProjectionWithServicesSource<TProjection> :
    ProjectionBase,
    IProjectionSource<IDocumentOperations, IQuerySession>,
    ISubscriptionFactory<IDocumentOperations, IQuerySession>,
    IAggregateProjection,
    IMartenAggregateProjection,
    ICompositeMember,
    ICompositeProjectionServiceSource where TProjection : class, IMartenRegistrable
{
    private readonly Type? _aggregateType;
    private readonly Action<ProjectionBase>? _configure;
    private readonly Type? _identityType;
    private readonly ServiceLifetime _lifetime;
    private readonly AggregationScope _scope;
    private IProjectionSource<IDocumentOperations, IQuerySession>? _inner;
    private object? _innerLock;
    private IServiceProvider? _services;
    private readonly bool _forPriorVersion;

    /// <param name="lifetime"></param>
    /// <param name="configure"></param>
    /// <param name="forPriorVersion">
    ///     marten#6420: this runs in the prior version that a composite keeps, so it does not share a singleton with the
    ///     member of the current version
    /// </param>
    public CompositeProjectionWithServicesSource(ServiceLifetime lifetime, Action<ProjectionBase>? configure,
        bool forPriorVersion = false)
    {
        _forPriorVersion = forPriorVersion;
        _lifetime = lifetime;
        _configure = configure;
        Lifecycle = ProjectionLifecycle.Async;
        Name = typeof(TProjection).Name;
        Version = 1;

        if (typeof(TProjection).TryGetAttribute<ProjectionVersionAttribute>(out var att))
        {
            Version = att.Version;
        }

        _configure?.Invoke(this);

        if (tryFindAggregateTypes(typeof(TProjection), out var aggregateType, out var identityType, out var scope))
        {
            _aggregateType = aggregateType;
            _identityType = identityType;
            _scope = scope;
            RegisterPublishedType(aggregateType);
        }
    }

    Type ICompositeMember.ProjectionType => typeof(TProjection);

    public SubscriptionType Type => Source.Type;
    public ShardName[] ShardNames() => Source.ShardNames();
    public Type ImplementationType => Source.ImplementationType;
    public SubscriptionDescriptor Describe(IEventStore store) => Source.Describe(store);

    private IProjectionSource<IDocumentOperations, IQuerySession> Source
    {
        get
        {
            var inner = Volatile.Read(ref _inner);
            if (inner != null)
            {
                return inner;
            }

            var services = _services;
            if (services == null)
            {
                throw new InvalidOperationException(
                    $"Projection {typeof(TProjection).FullNameInCode()} requires application services, but no IServiceProvider has been attached. Use this registration through AddMarten() so Marten can resolve the projection from DI.");
            }

            return ensureSource(services);
        }
    }

    public void AttachServiceProvider(IServiceProvider services)
    {
        _services = services;
        ensureSource(services);
    }

    // #6294: built exactly once. The daemon can start several shards at once, so this getter and
    // AttachServiceProvider ran concurrently, and `_inner ??= buildSource(...)` built two sources.
    private IProjectionSource<IDocumentOperations, IQuerySession> ensureSource(IServiceProvider services)
    {
        return LazyInitializer.EnsureInitialized(ref _inner, ref _innerLock, () => buildSource(services));
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private IProjectionSource<IDocumentOperations, IQuerySession> buildSource(IServiceProvider services)
    {
        IProjectionSource<IDocumentOperations, IQuerySession> source;

        if (_lifetime == ServiceLifetime.Singleton)
        {
            source = asSource(_forPriorVersion ? createForPriorVersion(services) : findSingleton(services));
        }
        else if (typeof(TProjection).CanBeCastTo<IProjection>() &&
                 !typeof(TProjection).CanBeCastTo<IProjectionSource<IDocumentOperations, IQuerySession>>())
        {
            source = typeof(CompositeScopedIProjectionSource<>)
                .CloseAndBuildAs<ProjectionBase>(services, typeof(TProjection))
                .As<IProjectionSource<IDocumentOperations, IQuerySession>>();
        }
        else if (_aggregateType != null && _identityType != null)
        {
            var projectionServices = new ProjectionActivatingServiceProvider<TProjection>(services);
            source = ScopedAggregationWrapper.Build(projectionServices, typeof(TProjection), _aggregateType,
                    _identityType, typeof(IDocumentOperations), typeof(IQuerySession))
                .As<IProjectionSource<IDocumentOperations, IQuerySession>>();
        }
        else
        {
            var projectionServices = new ProjectionActivatingServiceProvider<TProjection>(services);
            source = typeof(ScopedProjectionWrapper<,,>)
                .CloseAndBuildAs<ProjectionBase>(projectionServices, typeof(TProjection), typeof(IDocumentOperations),
                    typeof(IQuerySession))
                .As<IProjectionSource<IDocumentOperations, IQuerySession>>();
        }

        if (source is ProjectionBase projection)
        {
            projection.Lifecycle = ProjectionLifecycle.Async;
            _configure?.Invoke(projection);
            projection.Name = Name;
            projection.OverwriteVersion(Version);

            // #5175: adopt the built projection's options, exactly as ProjectionWrapper /
            // ScopedProjectionWrapper do. Without this the wrapper keeps the empty AsyncOptions it was
            // constructed with, and the composite's rebuild teardown -- which reads each member's own
            // Options.CleanUps -- queues NOTHING for this member. The rebuild then restarts from zero
            // against a table that still holds the previous run's documents.
            replaceOptions(projection.Options);

            foreach (var publishedType in projection.PublishedTypes())
            {
                RegisterPublishedType(publishedType);
            }
        }

        return source;
    }

    private static TProjection findSingleton(IServiceProvider services) =>
        services.GetService<TProjection>() ?? ActivatorUtilities.CreateInstance<TProjection>(services);

    // What a singleton remembers of the documents of one version must not end up in the other version
    private static TProjection createForPriorVersion(IServiceProvider services)
    {
        try
        {
            return ActivatorUtilities.CreateInstance<TProjection>(services);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidProjectionException(
                $"{typeof(TProjection).FullNameInCode()} is a singleton in a composite projection that keeps its prior version. That version needs an instance of its own, and the container cannot create one: {e.Message} Register the projection as Scoped, or give the prior version its own instance with KeepPriorVersion(version, prior => prior.Replace<{typeof(TProjection).NameInCode()}>(...)).");
        }
    }

    private static IProjectionSource<IDocumentOperations, IQuerySession> asSource(TProjection projection)
    {
        if (projection is IProjection martenProjection &&
            projection is not IProjectionSource<IDocumentOperations, IQuerySession>)
        {
            return new CompositeIProjectionSource(martenProjection);
        }

        return projection.As<IProjectionSource<IDocumentOperations, IQuerySession>>();
    }

    private static bool tryFindAggregateTypes(Type projectionType, out Type aggregateType, out Type identityType,
        out AggregationScope scope)
    {
        var type = projectionType;
        while (type != null && type != typeof(object))
        {
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(SingleStreamProjection<,>) ||
                    definition == typeof(MultiStreamProjection<,>))
                {
                    var arguments = type.GetGenericArguments();
                    aggregateType = arguments[0];
                    identityType = arguments[1];
                    scope = definition == typeof(SingleStreamProjection<,>)
                        ? AggregationScope.SingleStream
                        : AggregationScope.MultiStream;
                    return true;
                }
            }

            type = type.BaseType;
        }

        aggregateType = null!;
        identityType = null!;
        scope = default;
        return false;
    }

    Type IAggregateProjection.IdentityType => _identityType ?? typeof(void);
    Type IAggregateProjection.AggregateType => _aggregateType ?? typeof(void);
    AggregationScope IAggregateProjection.Scope => _scope;
    Type[] IAggregateProjection.AllEventTypes =>
        _aggregateType == null ? [] : Source.As<IAggregateProjection>().AllEventTypes;
    NaturalKeyDefinition? IAggregateProjection.NaturalKeyDefinition =>
        _aggregateType == null ? null : Source.As<IAggregateProjection>().NaturalKeyDefinition;
    NaturalKeyDefinition[] IAggregateProjection.MappedNaturalKeyDefinitions =>
        _aggregateType == null ? [] : Source.As<IAggregateProjection>().MappedNaturalKeyDefinitions;

    void IMartenAggregateProjection.ConfigureAggregateMapping(DocumentMapping mapping, StoreOptions storeOptions)
    {
        if (_services != null)
        {
            using var scope = _services.CreateScope();
            var projection = scope.ServiceProvider.GetService<TProjection>() ??
                             ActivatorUtilities.CreateInstance<TProjection>(scope.ServiceProvider);

            if (projection is IMartenAggregateProjection martenAggregateProjection)
            {
                martenAggregateProjection.ConfigureAggregateMapping(mapping, storeOptions);
                return;
            }
        }

        if (_scope == AggregationScope.SingleStream)
        {
            mapping.UseVersionFromMatchingStream = true;
        }
    }

    public IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> Shards() => Source.Shards();

    public bool TryBuildReplayExecutor(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database,
        [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        return Source.TryBuildReplayExecutor(store, database, out executor);
    }

    public IInlineProjection<IDocumentOperations> BuildForInline()
    {
        throw new NotSupportedException("Composite projections do not support inline execution");
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName)
    {
        return Source.As<ISubscriptionFactory<IDocumentOperations, IQuerySession>>()
            .BuildExecution(store, database, loggerFactory, shardName);
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILogger logger, ShardName shardName)
    {
        return Source.As<ISubscriptionFactory<IDocumentOperations, IQuerySession>>()
            .BuildExecution(store, database, logger, shardName);
    }
}

internal class CompositeScopedIProjectionSource<TProjection> :
    ProjectionBase,
    IProjectionSource<IDocumentOperations, IQuerySession>,
    ISubscriptionFactory<IDocumentOperations, IQuerySession> where TProjection : class, IProjection
{
    private readonly IServiceProvider _services;

    public CompositeScopedIProjectionSource(IServiceProvider services)
    {
        _services = services;
        Lifecycle = ProjectionLifecycle.Async;
        Name = typeof(TProjection).Name;
        Version = 1;
        if (typeof(TProjection).TryGetAttribute<ProjectionVersionAttribute>(out var att))
        {
            Version = att.Version;
        }
    }

    public SubscriptionType Type => SubscriptionType.EventProjection;
    public ShardName[] ShardNames() => [new ShardName(Name, ShardName.All, Version)];
    public Type ImplementationType => typeof(TProjection);
    public SubscriptionDescriptor Describe(IEventStore store) => new(this, store);

    public IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> Shards()
    {
        return
        [
            new AsyncShard<IDocumentOperations, IQuerySession>(Options, ShardRole.Projection,
                new ShardName(Name, "All", Version), this, this)
        ];
    }

    public bool TryBuildReplayExecutor(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database,
        [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public IInlineProjection<IDocumentOperations> BuildForInline()
    {
        throw new NotSupportedException("CompositeScopedIProjectionSource does not support inline execution");
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName)
    {
        return new CompositeScopedIProjectionExecution<TProjection>(_services, shardName);
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILogger logger, ShardName shardName)
    {
        return new CompositeScopedIProjectionExecution<TProjection>(_services, shardName);
    }
}

[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "Class-level: generic type argument doesn't carry the DAM annotation of its target. The argument types flow in from StoreOptions / projection-registration on the caller side and are preserved by the trimmer at that boundary.")]
internal class CompositeScopedIProjectionExecution<TProjection> : ISubscriptionExecution where TProjection : class, IProjection
{
    private readonly IServiceProvider _services;

    public CompositeScopedIProjectionExecution(IServiceProvider services, ShardName shardName)
    {
        _services = services;
        ShardName = shardName;
    }

    public ShardName ShardName { get; }
    public ShardExecutionMode Mode { get; set; }

    public async Task ProcessRangeAsync(EventRange range)
    {
        var batch = range.ActiveBatch as IProjectionBatch<IDocumentOperations, IQuerySession>;
        if (batch == null) return;

        var groups = range.Events.GroupBy(x => x.TenantId).ToArray();
        foreach (var group in groups)
        {
            using var scope = _services.CreateScope();
            var projection = ActivatorUtilities.GetServiceOrCreateInstance<TProjection>(scope.ServiceProvider);

            await using var session = batch.SessionForTenant(group.Key);
            await projection.ApplyAsync(session, group.ToList(), CancellationToken.None).ConfigureAwait(false);
        }
    }

    public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent) => new();
    public Task StopAndDrainAsync(CancellationToken token) => Task.CompletedTask;
    public Task HardStopAsync() => Task.CompletedTask;

    public bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage events,
        CancellationToken cancellation) => Task.CompletedTask;

    public bool TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
    {
        caching = null;
        return false;
    }

    public ValueTask DisposeAsync() => new();
}

[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "Class-level: parameter receives a DAM-annotated Type from a reflective lookup whose source type is preserved at the StoreOptions / projection-registration boundary.")]
internal class ProjectionActivatingServiceProvider<TProjection> : IServiceProvider, IServiceScopeFactory
    where TProjection : class
{
    private readonly IServiceProvider _inner;

    public ProjectionActivatingServiceProvider(IServiceProvider inner)
    {
        _inner = inner;
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IServiceScopeFactory))
        {
            return this;
        }

        if (serviceType == typeof(TProjection))
        {
            return _inner.GetService(serviceType) ?? ActivatorUtilities.CreateInstance(_inner, serviceType);
        }

        return _inner.GetService(serviceType);
    }

    public IServiceScope CreateScope()
    {
        return new ProjectionActivatingServiceScope<TProjection>(_inner.CreateScope());
    }
}

internal class ProjectionActivatingServiceScope<TProjection> : IServiceScope where TProjection : class
{
    private readonly IServiceScope _inner;

    public ProjectionActivatingServiceScope(IServiceScope inner)
    {
        _inner = inner;
        ServiceProvider = new ProjectionActivatingServiceProvider<TProjection>(inner.ServiceProvider);
    }

    public IServiceProvider ServiceProvider { get; }

    public void Dispose()
    {
        _inner.Dispose();
    }
}

/// <summary>
/// Wraps an IProjection for use inside a CompositeProjection, providing composite-safe
/// batch lifecycle management. Unlike ProjectionWrapper which uses ProjectionExecution
/// (and unconditionally disposes shared batches), this wrapper only disposes batches it owns.
/// </summary>
internal class CompositeIProjectionSource :
    ProjectionBase,
    IProjectionSource<IDocumentOperations, IQuerySession>,
    ISubscriptionFactory<IDocumentOperations, IQuerySession>
{
    private readonly IProjection _projection;

    public CompositeIProjectionSource(IProjection projection)
    {
        _projection = projection;
        Lifecycle = ProjectionLifecycle.Async;
        Name = projection.GetType().Name;
        Version = 1;
        if (_projection.GetType().TryGetAttribute<ProjectionVersionAttribute>(out var att))
        {
            Version = att.Version;
        }

        // #5175: if the wrapped projection carries its own options, adopt them the way
        // ProjectionWrapper does -- otherwise this wrapper's empty AsyncOptions is what the composite's
        // rebuild teardown consults, and the member's documents survive the rebuild. Name and Version
        // are deliberately NOT adopted: they compose this member's ShardName.Identity, and changing
        // them would orphan every existing progression row.
        //
        // A raw IProjection that is not a ProjectionBase declares nothing about what it writes, so
        // there is nothing to tear down for it and the composite cannot invent one. Register such a
        // projection through Add(IProjectionSource) if its documents must be wiped on rebuild.
        if (projection is ProjectionBase source)
        {
            replaceOptions(source.Options);

            foreach (var publishedType in source.PublishedTypes())
            {
                RegisterPublishedType(publishedType);
            }
        }
    }

    public SubscriptionType Type => SubscriptionType.EventProjection;
    public ShardName[] ShardNames() => [new ShardName(Name, ShardName.All, Version)];
    public Type ImplementationType => _projection.GetType();
    public SubscriptionDescriptor Describe(IEventStore store) => new(this, store);

    public IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> Shards()
    {
        return
        [
            new AsyncShard<IDocumentOperations, IQuerySession>(Options, ShardRole.Projection,
                new ShardName(Name, "All", Version), this, this)
        ];
    }

    public bool TryBuildReplayExecutor(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database,
        [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public IInlineProjection<IDocumentOperations> BuildForInline()
    {
        throw new NotSupportedException("CompositeIProjectionSource does not support inline execution");
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName)
    {
        return new CompositeIProjectionExecution(_projection, shardName);
    }

    public ISubscriptionExecution BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store,
        IEventDatabase database, ILogger logger, ShardName shardName)
    {
        return new CompositeIProjectionExecution(_projection, shardName);
    }
}

/// <summary>
/// A lightweight ISubscriptionExecution for IProjection instances running inside a composite.
/// Does NOT dispose the shared batch — the composite manages batch lifecycle.
/// </summary>
internal class CompositeIProjectionExecution : ISubscriptionExecution
{
    private readonly IProjection _projection;

    public CompositeIProjectionExecution(IProjection projection, ShardName shardName)
    {
        _projection = projection;
        ShardName = shardName;
    }

    public ShardName ShardName { get; }
    public ShardExecutionMode Mode { get; set; }

    public async Task ProcessRangeAsync(EventRange range)
    {
        var batch = range.ActiveBatch as IProjectionBatch<IDocumentOperations, IQuerySession>;
        if (batch == null) return;

        var groups = range.Events.GroupBy(x => x.TenantId).ToArray();
        foreach (var group in groups)
        {
            await using var session = batch.SessionForTenant(group.Key);
            await _projection.ApplyAsync(session, group.ToList(), CancellationToken.None).ConfigureAwait(false);
        }
    }

    public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent) => new();
    public Task StopAndDrainAsync(CancellationToken token) => Task.CompletedTask;
    public Task HardStopAsync() => Task.CompletedTask;

    public bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage events,
        CancellationToken cancellation) => Task.CompletedTask;

    public bool TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
    {
        caching = null;
        return false;
    }

    public ValueTask DisposeAsync() => new();
}
