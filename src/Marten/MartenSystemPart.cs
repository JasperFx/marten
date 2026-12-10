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
using Marten.Storage;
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
        // #6229: MultiTenantedWithSingleServer() creates its databases on discovery, and `resources check` and
        // `resources statistics` must not. Its databases are found without creating any; the setup paths create them
        // through MartenDatabaseCreation below.
        var databases = _store.Options.Tenancy is SingleServerMultiTenancy singleServer
            ? (await singleServer.BuildDatabasesWithoutCreatingAsync().ConfigureAwait(false)).Databases
            : await _store.Options.Tenancy.BuildDatabases().ConfigureAwait(false);

        var resources = databases.Select(x => (IStatefulResource)new DatabaseResource(x, SubjectUri)).ToList();

        // #6229: JasperFx runs every IResourceCreator's EnsureCreatedAsync() before any resource's Setup(), so the
        // databases CreateDatabasesForTenants() or MultiTenantedWithSingleServer() creates exist before Marten's (or
        // anyone else's, such as Wolverine's message storage) resources set them up, under AddResourceSetupOnStartup()
        // and `resources setup` alike
        if (_store is DocumentStore documentStore &&
            (documentStore.Options.CreateDatabases != null || documentStore.Options.Tenancy is SingleServerMultiTenancy))
        {
            resources.Insert(0, new MartenDatabaseCreation(documentStore, SubjectUri));
        }

        return resources;
    }
}

/// <summary>
///     #6229. The <see cref="StoreOptions.CreateDatabasesForTenants" /> rules, and the configured databases of
///     <c>MultiTenantedWithSingleServer()</c>, as a stateful resource, so that resource setup creates the databases
///     before it sets any of them up. <c>resources check</c> and <c>resources statistics</c> never create one.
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
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken)
    {
        await _store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: true, cancellationToken).ConfigureAwait(false);
        await _store.EnsureSingleServerDatabasesCreatedAsync().ConfigureAwait(false);
    }

    // `resources setup` calls Setup() and never EnsureCreatedAsync(): create what is missing, never drop
    public async Task Setup(CancellationToken token)
    {
        await _store.EnsureConfiguredDatabasesCreatedAsync(applyDropExisting: false, token).ConfigureAwait(false);
        await _store.EnsureSingleServerDatabasesCreatedAsync().ConfigureAwait(false);
    }

    public Task Check(CancellationToken token) => Task.CompletedTask;

    public Task ClearState(CancellationToken token) => Task.CompletedTask;

    // Never drops a database: tearing down the databases' contents is the database resources' business
    public Task Teardown(CancellationToken token) => Task.CompletedTask;

    public Task<IRenderable> DetermineStatus(CancellationToken token)
        => Task.FromResult<IRenderable>(new Markup("Creates the configured databases that are missing"));
}

internal class MartenSystemPart<T>: MartenSystemPart where T : IDocumentStore
{
    public MartenSystemPart(T store) : base(store, $"Marten {typeof(T).Name}", new Uri("marten://" + typeof(T).Name.ToLowerInvariant()))
    {
    }
}
