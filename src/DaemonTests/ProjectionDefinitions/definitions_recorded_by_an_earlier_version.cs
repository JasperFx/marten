using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Internals;
using DaemonTests.ProjectionDefinitions.Recorded;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// jasperfx#1575: a definition is computed differently from one version of Marten to the next. That is no change to the
/// projection. The file was written by Marten 10.8.0-alpha.3, from the projections in RecordedProjections.cs.
/// </summary>
public class definitions_recorded_by_an_earlier_version: IAsyncLifetime
{
    private const string Schema = "definitions_earlier";
    private readonly List<IHost> _hosts = [];

    private static CancellationToken token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(token);
        await conn.DropSchemaAsync(Schema, token);
    }

    public ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        return default;
    }

    private DocumentStore theNode(ProjectionDefinitionTracking tracking, RecordingLogger logger)
    {
        var host = Host.CreateDefaultBuilder().ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddProvider(new RecordingLoggerProvider(logger));
        }).ConfigureServices(services =>
        {
            services.AddSingleton(new RecRate());
            services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = Schema;
                opts.Projections.TrackDefinitions(tracking);
                RecordedProjections.Register(opts);
            });
        }).Build();
        _hosts.Add(host);

        return host.Services.GetRequiredService<IDocumentStore>().As<DocumentStore>();
    }

    private static ProjectionDefinition[] recorded() => ProjectionDefinitionLock
        .ReadFrom(Path.Combine(AppContext.BaseDirectory, "ProjectionDefinitions", "marten-10.8.0-alpha.3.projections.lock.json"))
        .Entries.Select(x => x.Definition).ToArray();

    private static async Task storeAsync(DocumentStore store, IEnumerable<StoredProjectionDefinition> definitions)
    {
        var database = (MartenDatabase)store.Tenancy.Default.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent), token);
        foreach (var definition in definitions)
        {
            (await database.TryInsertProjectionDefinitionAsync(definition, "an earlier build", token)).ShouldBeTrue();
        }
    }

    private static async Task runAsync(DocumentStore store)
    {
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<RecTicket>(Guid.NewGuid(), new RecOpened("North"), new RecShipped(5));
            await session.SaveChangesAsync(token);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
    }

    // Only the way of hashing differs, or a part of the code couldn't be seen before
    private static bool saysItIsUnknown(string message)
        => message.Contains("which hashes code differently") || message.Contains("couldn't fully compare");

    [Theory]
    [InlineData(ProjectionDefinitionTracking.Record)]
    [InlineData(ProjectionDefinitionTracking.Warn)]
    [InlineData(ProjectionDefinitionTracking.Throw)]
    public async Task are_recorded_anew_and_stop_nothing(ProjectionDefinitionTracking tracking)
    {
        var logger = new RecordingLogger();
        var store = theNode(tracking, logger);
        await storeAsync(store, recorded().Select(x => new StoredProjectionDefinition(x, x)));

        await runAsync(store);

        var states = await store.Advanced.FetchProjectionDefinitionsAsync(token);
        states.Count.ShouldBe(2);
        foreach (var state in states)
        {
            state.IsMixed.ShouldBeFalse();
            state.Stored.Clean.ShouldBe(((IEventStore)store).ProjectionDefinitions().Single(x => x.Name == state.Name));
            state.Stored.History.Single().Name.ShouldBe(state.Name);
        }

        // Said once for each projection, whether or not a member could be seen before (marten#6532), and not as a warning
        logger.Entries.Where(x => saysItIsUnknown(x.Message)).Select(x => x.Level)
            .ShouldBe([LogLevel.Information, LogLevel.Information]);
        logger.Entries.ShouldNotContain(x => x.Message.Contains("changed without a version bump"));

        // And not again
        var next = new RecordingLogger();
        await runAsync(theNode(tracking, next));
        next.Entries.ShouldNotContain(x => saysItIsUnknown(x.Message));
    }

    [Fact]
    public async Task leave_a_mix_a_mix()
    {
        var old = recorded().Single(x => x.Members.Count == 0);
        var key = old.Components.Keys.First(x => DefinitionKeys.IsCode(x) && x.Contains(":Apply("));
        var clean = new ProjectionDefinition(old.Name, old.Version, old.Scheme, old.Code, old.CodeNotes,
            old.Components.Select(x => x.Key == key ? new KeyValuePair<string, string>(key, "1111111111111111") : x));

        var logger = new RecordingLogger();
        var store = theNode(ProjectionDefinitionTracking.Warn, logger);
        await storeAsync(store, [new StoredProjectionDefinition(clean, old)]);

        await runAsync(store);

        (await store.Advanced.FetchProjectionDefinitionsAsync(token)).Single(x => x.Name == old.Name).IsMixed.ShouldBeTrue();
        logger.Entries.Single(x => x.Level == LogLevel.Warning && x.Message.Contains("still a mix")).Message.ShouldContain(key);
    }
}
