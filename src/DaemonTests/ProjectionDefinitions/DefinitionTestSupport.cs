using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace DaemonTests.ProjectionDefinitions;

public record DefTripStarted(string Name);

public record DefTripMoved(int Miles);

public record DefTripEnded;

public class DefTrip
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Miles { get; set; }
    public bool Ended { get; set; }
}

/// <summary>
/// The projection as an earlier build had it: it does not handle <see cref="DefTripEnded" />.
/// </summary>
public class DefTripProjectionA: SingleStreamProjection<DefTrip, Guid>
{
    public DefTripProjectionA()
    {
        Name = DefinitionTestContext.Projection;
    }

    public DefTrip Create(DefTripStarted e) => new() { Name = e.Name };

    public void Apply(DefTripMoved e, DefTrip trip) => trip.Miles += e.Miles;
}

/// <summary>
/// The same projection name and version in a later build: it now handles <see cref="DefTripEnded" /> too.
/// </summary>
public class DefTripProjectionB: SingleStreamProjection<DefTrip, Guid>
{
    public DefTripProjectionB()
    {
        Name = DefinitionTestContext.Projection;
    }

    public DefTrip Create(DefTripStarted e) => new() { Name = e.Name };

    public void Apply(DefTripMoved e, DefTrip trip) => trip.Miles += e.Miles;

    public void Apply(DefTripEnded e, DefTrip trip) => trip.Ended = true;
}

/// <summary>
/// What the projection definition tests share: two builds of one projection, nodes over one schema, and a way to
/// store the definition an earlier build would have left behind.
/// </summary>
public abstract class DefinitionTestContext: OneOffConfigurationsContext
{
    public const string Projection = "DefTrip";

    protected static CancellationToken Token => Xunit.TestContext.Current.CancellationToken;

    /// <summary>
    /// The configuration of one node. Every node of a test is over the same schema.
    /// </summary>
    public static Action<StoreOptions> Node<TProjection>(ProjectionDefinitionTracking? tracking,
        RecordingLogger logger, ProjectionLifecycle lifecycle = ProjectionLifecycle.Async)
        where TProjection : SingleStreamProjection<DefTrip, Guid>, new()
    {
        return opts =>
        {
            opts.DotNetLogger = logger;
            opts.Events.AddEventType<DefTripStarted>();
            opts.Events.AddEventType<DefTripMoved>();
            opts.Events.AddEventType<DefTripEnded>();
            opts.Projections.Add(new TProjection(), lifecycle);

            if (tracking.HasValue) opts.Projections.TrackDefinitions(tracking.Value);
        };
    }

    protected static async Task<Guid> AppendTripAsync(IDocumentStore store, params object[] events)
    {
        var id = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream<DefTrip>(id, events);
        await session.SaveChangesAsync(Token);
        return id;
    }

    /// <summary>
    /// Start every shard of a node, wait until it has caught up, then stop it, as a node that ran and went away.
    /// </summary>
    protected static async Task RunNodeAsync(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        // With no events there is nothing to catch up to, and the wait would time out
        var statistics = await store.Advanced.FetchEventStoreStatistics(token: Token);
        if (statistics.EventCount > 0) await daemon.WaitForNonStaleData(30.Seconds());

        await daemon.StopAllAsync();
    }

    protected static async Task<ProjectionDefinitionState?> StateAsync(DocumentStore store)
    {
        var states = await store.Advanced.FetchProjectionDefinitionsAsync(Token);
        return states.SingleOrDefault(x => x.Name == Projection);
    }

    protected static ProjectionDefinition RunningDefinition(DocumentStore store)
        => ((IEventStore)store).ProjectionDefinitions().Single(x => x.Name == Projection);

    /// <summary>
    /// Store, as clean and current, the definition an earlier build would have had: the running definition with
    /// some of its components changed.
    /// </summary>
    protected static async Task SeedEarlierDefinitionAsync(DocumentStore store,
        Action<Dictionary<string, string>> earlier, bool withoutCode = false)
    {
        var running = RunningDefinition(store);
        var components = running.Components.ToDictionary(x => x.Key, x => x.Value);
        earlier(components);

        if (withoutCode)
        {
            foreach (var key in components.Keys.Where(DefinitionKeys.IsCode).ToArray()) components.Remove(key);
        }

        var definition = withoutCode
            ? new ProjectionDefinition(running.Name, running.Version, 0, ProjectionCodeVisibility.NotVisible,
                ["built without the source generator"], components, running.Members)
            : new ProjectionDefinition(running.Name, running.Version, running.Scheme, running.Code,
                running.CodeNotes, components, running.Members);

        var database = (MartenDatabase)store.Tenancy.Default.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent), Token);

        (await database.TryInsertProjectionDefinitionAsync(new StoredProjectionDefinition(definition, definition),
            "an earlier build", Token)).ShouldBeTrue();
    }

    protected static string EventKey<T>() => DefinitionKeys.Event + DefinitionTypeNames.For(typeof(T));

    protected static IReadOnlyList<RecordingLogger.Entry> DefinitionEntries(RecordingLogger logger,
        LogLevel? level = null)
    {
        // Every line this feature writes names the projection the same way
        return logger.Entries
            .Where(x => x.Message.Contains("definition", StringComparison.OrdinalIgnoreCase) &&
                        x.Message.Contains($"projection {Projection} (version", StringComparison.OrdinalIgnoreCase))
            .Where(x => level == null || x.Level == level)
            .ToList();
    }
}

/// <summary>For a store from AddMarten(), which takes its logger from the application.</summary>
public class RecordingLoggerProvider(RecordingLogger logger): ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => logger;

    public void Dispose()
    {
    }
}
