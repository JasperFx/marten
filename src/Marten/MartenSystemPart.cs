using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.CommandLine;
using JasperFx.CommandLine.Descriptions;
using JasperFx.Descriptors;
using JasperFx.Resources;
using Spectre.Console;
using Spectre.Console.Rendering;
using Weasel.Core.CommandLine;
using Weasel.Core.Migrations;
using System.Diagnostics.CodeAnalysis;

namespace Marten;

[UnconditionalSuppressMessage("Trimming", "IL2046",
    Justification = "Class-level: override RUC mismatch: base method does not yet carry RequiresUnreferencedCode. Suppressed locally; long-term fix is to annotate the base method.")]
internal class MartenSystemPart : SystemPartBase
{
    public static Uri MartenStoreUri { get; } = new Uri("marten://store");

    private readonly IDocumentStore _store;

    protected MartenSystemPart(IDocumentStore store, string title, Uri subjectUri) : base(title, subjectUri)
    {
        _store = store;
    }

    public MartenSystemPart(IDocumentStore store) : this(store, "Marten", MartenStoreUri)
    {

    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public override Task WriteToConsole()
    {
        var description = OptionsDescription.For(_store);
        OptionDescriptionWriter.Write(description);
        return Task.CompletedTask;
    }

    public override async ValueTask<IReadOnlyList<IStatefulResource>> FindResources()
    {
        var databases = await _store.Options.Tenancy.BuildDatabases().ConfigureAwait(false);
        var resources = databases.Select(x => (IStatefulResource)new MartenDatabaseResource(x, SubjectUri)).ToList();

        // #6229: JasperFx runs every IResourceCreator's EnsureCreatedAsync() before any resource's Setup(), so the
        // databases CreateDatabasesForTenants() creates exist before Marten's (or anyone else's, such as Wolverine's
        // message storage) resources set them up, under AddResourceSetupOnStartup() and `resources setup` alike
        if (_store is DocumentStore { Options.CreateDatabases: not null } documentStore)
        {
            resources.Insert(0, new MartenDatabaseCreation(documentStore, SubjectUri));
        }

        return resources;
    }
}

/// <summary>
///     #6229. The <see cref="StoreOptions.CreateDatabasesForTenants" /> rules as a stateful resource, so that resource
///     setup creates the databases before it sets any of them up.
/// </summary>
internal class MartenDatabaseCreation: IResourceCreator
{
    private readonly DocumentStore _store;

    public MartenDatabaseCreation(DocumentStore store, Uri subjectUri)
    {
        _store = store;
        SubjectUri = subjectUri;
        ResourceUri = new Uri(subjectUri.ToString().TrimEnd('/') + "/database-creation");
    }

    public string Type => "MartenDatabaseCreation";
    public string Name => "Database creation";
    public Uri SubjectUri { get; }
    public Uri ResourceUri { get; }

    // JasperFx calls EnsureCreatedAsync() only in process: ResourceSetupHostService under AddResourceSetupOnStartup(),
    // which starts ahead of MartenActivator and so must apply DropExisting() for it, and IHost.SetupResources() /
    // ResetResourceState(). Dropping there is what starting the host has always done.
    public Task EnsureCreatedAsync(CancellationToken cancellationToken)
        => _store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: true, cancellationToken);

    // `resources setup` calls Setup() and never EnsureCreatedAsync(): create what is missing, never drop
    public Task Setup(CancellationToken token)
        => _store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: false, token);

    public Task Check(CancellationToken token) => Task.CompletedTask;

    public Task ClearState(CancellationToken token) => Task.CompletedTask;

    // Never drops a database: tearing down the databases' contents is the database resources' business
    public Task Teardown(CancellationToken token) => Task.CompletedTask;

    public Task<IRenderable> DetermineStatus(CancellationToken token)
        => Task.FromResult<IRenderable>(new Markup("Creates the databases configured by CreateDatabasesForTenants()"));
}

/// <summary>
///     #6229. Weasel's database resource, except that <c>resources statistics</c> never creates a database configured by
///     <c>CreateDatabasesForTenants()</c>: its status comes from the database's <c>CreateMigrationAsync()</c>, which
///     creates a missing database for <c>db-patch</c>.
/// </summary>
internal class MartenDatabaseResource: DatabaseResource, IStatefulResource
{
    public MartenDatabaseResource(IDatabase database, Uri subjectUri): base(database, subjectUri)
    {
    }

    Task<IRenderable> IStatefulResource.DetermineStatus(CancellationToken token)
        => DocumentStore.WithoutDatabaseCreationAsync(() => DetermineStatus(token));
}

internal class MartenSystemPart<T>: MartenSystemPart where T : IDocumentStore
{
    public MartenSystemPart(T store) : base(store, $"Marten {typeof(T).Name}", new Uri("marten://" + typeof(T).Name.ToLowerInvariant()))
    {
    }
}
