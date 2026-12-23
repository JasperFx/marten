#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Linq;
using JasperFx.Events.Projections;

namespace Marten.Services;

/// <summary>
///     marten#6420: runs before the application accepts traffic, so that a release that does not fit the version of a
///     projection that is served here does not start. See <see cref="Events.Projections.ProjectionVersionSets.StartAsync" />.
/// </summary>
internal class ProjectionVersionStartup<T>: IHostedService where T : IDocumentStore
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ProjectionVersionStartup<T>> _logger;

    public ProjectionVersionStartup(IServiceProvider services, ILogger<ProjectionVersionStartup<T>> logger)
    {
        _services = services;
        _logger = logger;
    }

    protected virtual bool HasVersionedAggregates() => true;

    protected IServiceProvider Services => _services;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        DocumentStore? store = null;
        try
        {
            if (!HasVersionedAggregates()) return;

            store = _services.GetRequiredService<T>().As<DocumentStore>();
            await store.ProjectionVersions.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (store == null || (e is not (ProjectionVersionNotServedException
                                      or InvalidProjectionException or OperationCanceledException)
                                  && !store.Options.Projections.KeptProjections().Any()))
        {
            // With two versions of a projection it has to be known which one to serve, and a guess could be wrong for as
            // long as the process lives.
            // Not a reason to keep an application from starting that did not need the store or its database for it before
            _logger.LogWarning(e,
                "Could not compare the registered projection versions with the ones in the database");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
///     For the store of AddMarten(), which not every application builds when it starts
/// </summary>
internal sealed class ProjectionVersionStartup: ProjectionVersionStartup<IDocumentStore>
{
    public ProjectionVersionStartup(IServiceProvider services, ILogger<ProjectionVersionStartup> logger): base(services,
        logger)
    {
    }

    protected override bool HasVersionedAggregates()
    {
        return Services.GetRequiredService<StoreOptions>().Projections.All
            .Any(Events.Projections.ProjectionVersionSets.IsVersioned);
    }
}
