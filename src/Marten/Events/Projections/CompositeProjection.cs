using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.ContainerScoped;
using JasperFx.Events.Projections.Definitions;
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

    /// <summary>
    ///     marten#6519: does a replay leave members alone whose version didn't change? <c>KeepUnchangedMembers</c> has no
    ///     effect in a composite with more than one stage.
    /// </summary>
    internal bool LeavesUnchangedMembersAlone => KeepUnchangedMembers && Stages.Count(x => x.Projections.Count > 0) <= 1;

    internal void AttachServiceProvider(IServiceProvider services)
    {
        _services = services;

        foreach (var source in AllProjections().OfType<ICompositeProjectionServiceSource>())
        {
            source.AttachServiceProvider(services);
        }
    }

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

        var identityType = new DocumentMapping(typeof(T), _options).IdType;

        // jasperfx#1420: an [AggregateByTag] document is a single-tag projection over its identity member
        var source = AggregateByTagProjections.FindAttribute(typeof(T)) is { } byTag
            ? AggregateByTagProjections.Build(typeof(T), byTag.TagType, identityType)
            : typeof(SingleStreamProjection<,>).CloseAndBuildAs<ProjectionBase>(typeof(T), identityType);
        source.Lifecycle = ProjectionLifecycle.Async;

        source.AssembleAndAssertValidity();

        StageFor(stageNumber).Add((IProjectionSource<IDocumentOperations, IQuerySession>)source);

        return expression;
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
        var wrapper = new CompositeProjectionSource<IDocumentOperations, IQuerySession>(projection);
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
    /// custom projection that writes documents and does not implement <see cref="IPublishesTypes"/>.
    /// </remarks>
    /// <param name="projection">The custom IProjection implementation</param>
    /// <param name="configure">Configure the member's async options, principally its teardown rules</param>
    /// <param name="stageNumber">Optionally move the execution to a later stage. The default is 1</param>
    public void Add(IProjection projection, Action<AsyncOptions> configure, int stageNumber = 1)
    {
        var wrapper = new CompositeProjectionSource<IDocumentOperations, IQuerySession>(projection);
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
        Add(new T(), stageNumber);
    }

    /// <summary>
    /// Add a projection to be executed within this composite, and set its async options where it is registered. An option
    /// that is set here leaves the code of the projection class as it is, which matters to a store that tracks projection
    /// definitions.
    /// </summary>
    /// <param name="configure">Configure the member's async options, for example
    /// <c>o => o.ReadsDocumentsOf&lt;Customer&gt;()</c>. Settings of the shard, such as the batch size, belong on the
    /// composite's own options</param>
    /// <param name="stageNumber">Optionally move the execution of this projection to a later stage. The default is 1</param>
    /// <typeparam name="T">The projection type to add</typeparam>
    public void Add<T>(Action<AsyncOptions> configure, int stageNumber = 1)
        where T : IProjectionSource<IDocumentOperations, IQuerySession>, new()
    {
        ArgumentNullException.ThrowIfNull(configure);

        var projection = new T();
        configure(projection.Options);
        Add(projection, stageNumber);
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
        // marten#6532: an aggregation has identities, and says how it finds their events. Nothing else does
        var source = CompositeProjectionWithServicesSource<TProjection>.IsAggregation
            ? new CompositeAggregationWithServicesSource<TProjection>(lifetime, configure)
            : new CompositeProjectionWithServicesSource<TProjection>(lifetime, configure);

        if (_services != null)
        {
            source.AttachServiceProvider(_services);
        }

        StageFor(stageNumber).Add(source);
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
    IProjectionDefinitionSource,
    ICompositeProjectionServiceSource where TProjection : class, IMartenRegistrable
{
    internal static readonly bool IsAggregation = tryFindAggregateTypes(typeof(TProjection), out _, out _, out _);

    private readonly Type? _aggregateType;
    private readonly Action<ProjectionBase>? _configure;
    private readonly Type? _identityType;
    private readonly ServiceLifetime _lifetime;
    private readonly AggregationScope _scope;
    private IProjectionSource<IDocumentOperations, IQuerySession>? _inner;
    private object? _innerLock;
    private IServiceProvider? _services;

    public CompositeProjectionWithServicesSource(ServiceLifetime lifetime, Action<ProjectionBase>? configure)
    {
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

    public SubscriptionType Type => Source.Type;
    public ShardName[] ShardNames() => Source.ShardNames();
    public Type ImplementationType => Source.ImplementationType;
    public SubscriptionDescriptor Describe(IEventStore store) => Source.Describe(store);

    /// <summary>
    /// marten#6532: this is what was registered, but the projection from the container is what knows the document, the
    /// handlers and the identity rules. The name, version and lifecycle of the definition are the ones registered here.
    /// </summary>
    void IProjectionDefinitionSource.DescribeDefinition(ProjectionDefinitionBuilder builder)
    {
        if (Source is EventFilterable filterable)
        {
            if (filterable.StreamType != null)
            {
                builder.Set(DefinitionKeys.StreamTypeFilter, DefinitionTypeNames.For(filterable.StreamType));
            }

            if (filterable.IncludeArchivedEvents) builder.Set(DefinitionKeys.IncludeArchived, "true");
        }

        if (Source is IProjectionDefinitionSource described)
        {
            described.DescribeDefinition(builder);
            return;
        }

        // A bare IProjection
        foreach (var eventType in IncludedEventTypes.Distinct()) builder.Handler(eventType, "handled");

        builder.CodeNotVisible(
            $"{DefinitionTypeNames.For(Source.ImplementationType)} is not an aggregation or event projection the source generator hashes");
    }

    protected IProjectionSource<IDocumentOperations, IQuerySession> Source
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

    // Attached, or Source has thrown already
    protected IServiceProvider Services => _services!;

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
            source = buildSingletonSource(services);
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

            // marten#6533: the event types too. They are how an event is found whose class was moved, and
            // nobody sees the built projection. Nothing is registered here, because that would settle the alias of an
            // event before the application is done configuring
            // An aggregation that is a singleton isn't validated, and has the list only after that. It knows its types before
            IncludedEventTypes.Fill(projection is IAggregateProjection aggregation
                ? aggregation.AllEventTypes
                : projection.IncludedEventTypes);

            foreach (var publishedType in projection.PublishedTypes())
            {
                RegisterPublishedType(publishedType);
            }
        }

        return source;
    }

    private static IProjectionSource<IDocumentOperations, IQuerySession> buildSingletonSource(IServiceProvider services)
    {
        var projection = services.GetService<TProjection>() ??
                         ActivatorUtilities.CreateInstance<TProjection>(services);

        if (projection is IProjection martenProjection &&
            projection is not IProjectionSource<IDocumentOperations, IQuerySession>)
        {
            return new CompositeProjectionSource<IDocumentOperations, IQuerySession>(martenProjection);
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

/// <summary>
/// marten#6532: an aggregation from the container. It says how the events of one identity are found, as it does without
/// services.
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "The projection type flows in from AddProjectionWithServices<TProjection>() and is preserved at registration, as for CompositeProjectionWithServicesSource.")]
internal class CompositeAggregationWithServicesSource<TProjection> :
    CompositeProjectionWithServicesSource<TProjection>,
    IHasIdentityAccess where TProjection : class, IMartenRegistrable
{
    private readonly Lazy<IdentityAccess> _identityAccess;

    public CompositeAggregationWithServicesSource(ServiceLifetime lifetime, Action<ProjectionBase>? configure) : base(
        lifetime, configure)
    {
        _identityAccess = new Lazy<IdentityAccess>(findIdentityAccess);
    }

    public IdentityAccess IdentityAccess => _identityAccess.Value;

    private IdentityAccess findIdentityAccess()
    {
        // A singleton is the projection itself
        if (Source is IHasIdentityAccess direct) return direct.IdentityAccess;

        using var scope = Services.CreateScope();
        var projection = ActivatorUtilities.GetServiceOrCreateInstance<TProjection>(scope.ServiceProvider);
        if (projection is ProjectionBase source) source.AssembleAndAssertValidity();

        return projection is IHasIdentityAccess identified
            ? identified.IdentityAccess
            : IdentityAccess.NotSupported("The projection doesn't say how the events of one identity are found.");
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

        adoptDeclaredStorage();
    }

    // #6471: what the projection says it writes has to reach this wrapper's own options, which are what the composite's
    // rebuild teardown reads. The shared source already knows how to read all of it from an instance. An instance is only
    // built here for a projection that declares something: this runs while the store is being built, and a projection that
    // takes IDocumentStore in its constructor cannot be resolved yet.
    [UnconditionalSuppressMessage("Trimming", "IL2091",
        Justification = "The projection type flows in from AddProjectionWithServices<TProjection>() and is preserved at registration, as for CompositeScopedIProjectionExecution.")]
    private void adoptDeclaredStorage()
    {
        var type = typeof(TProjection);
        if (!type.CanBeCastTo<ProjectionBase>() && !type.CanBeCastTo<IPublishesTypes>() &&
            !type.CanBeCastTo<IPublishesTables>())
        {
            return;
        }

        using var scope = _services.CreateScope();
        var projection = ActivatorUtilities.GetServiceOrCreateInstance<TProjection>(scope.ServiceProvider);
        var declared = new CompositeProjectionSource<IDocumentOperations, IQuerySession>(projection);

        replaceOptions(declared.Options);
        foreach (var publishedType in declared.PublishedTypes())
        {
            RegisterPublishedType(publishedType);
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
