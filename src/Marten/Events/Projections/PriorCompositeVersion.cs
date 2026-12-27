#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Marten.Schema;
using Microsoft.Extensions.DependencyInjection;

namespace Marten.Events.Projections;

/// <summary>
///     marten#6420: how the members of the prior version of a composite projection differ from the members it has now.
///     See <see cref="CompositeProjection.KeepPriorVersion" />. A member that is not mentioned here runs the same code in
///     both versions.
/// </summary>
public class PriorCompositeVersion: PriorCompositeVersion<IDocumentOperations, IQuerySession>
{
    private readonly StoreOptions _options;
    private readonly Func<IServiceProvider?> _services;

    internal PriorCompositeVersion(StoreOptions options, Func<IServiceProvider?> services)
    {
        _options = options;
        _services = services;
    }

    /// <summary>
    ///     The prior version has a snapshot of <typeparamref name="T" />, and the new version does not
    /// </summary>
    /// <param name="stageNumber">The stage it ran in</param>
    public void Snapshot<T>(int stageNumber = 1)
    {
        _options.Schema.For<T>();
        Add(CompositeProjection.SnapshotOf<T>(new DocumentMapping(typeof(T), _options).IdType), stageNumber);
    }

    /// <summary>
    ///     The prior version has a custom projection that the new version does not have
    /// </summary>
    /// <param name="projection">The projection as it was in the prior version</param>
    /// <param name="stageNumber">The stage it ran in</param>
    public void Add(IProjection projection, int stageNumber = 1) =>
        Add(new CompositeProjectionSource<IDocumentOperations, IQuerySession>(projection), stageNumber);

    /// <summary>
    ///     The prior version runs the custom projection <paramref name="prior" /> where the new version runs
    ///     <typeparamref name="TNew" />
    /// </summary>
    public void Replace<TNew>(IProjection prior) => Replace<TNew>(new CompositeProjectionSource<IDocumentOperations, IQuerySession>(prior));

    /// <summary>
    ///     The prior version has a projection from the application's IoC container that the new version does not have
    /// </summary>
    /// <param name="lifetime"></param>
    /// <param name="stageNumber">The stage it ran in</param>
    /// <param name="configure"></param>
    public void AddProjectionWithServices<TProjection>(ServiceLifetime lifetime = ServiceLifetime.Scoped,
        int stageNumber = 1, Action<ProjectionBase>? configure = null) where TProjection : class, IMartenRegistrable =>
        Add(fromContainer<TProjection>(lifetime, configure), stageNumber);

    /// <summary>
    ///     The prior version runs <typeparamref name="TOld" /> from the application's IoC container where the new version
    ///     runs <typeparamref name="TNew" />
    /// </summary>
    public void ReplaceWithServices<TNew, TOld>(ServiceLifetime lifetime = ServiceLifetime.Scoped,
        Action<ProjectionBase>? configure = null) where TOld : class, IMartenRegistrable =>
        Replace<TNew>(fromContainer<TOld>(lifetime, configure));

    [UnconditionalSuppressMessage("Trimming", "IL2091",
        Justification = "As CompositeProjection.AddProjectionWithServices: preserved at the projection registration boundary.")]
    private CompositeProjectionWithServicesSource<TProjection> fromContainer<TProjection>(ServiceLifetime lifetime,
        Action<ProjectionBase>? configure) where TProjection : class, IMartenRegistrable
    {
        var source = new CompositeProjectionWithServicesSource<TProjection>(lifetime, configure);
        if (_services() is { } services) source.AttachServiceProvider(services);
        return source;
    }
}
