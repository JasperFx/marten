using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Aggregation;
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

public class DefMileRate
{
    public int PerMile { get; set; } = 2;
}

public class DefTripCost
{
    public Guid Id { get; set; }
    public int Cost { get; set; }
}

public class DefTripCostProjection: SingleStreamProjection<DefTripCost, Guid>
{
    private readonly DefMileRate _rate;

    public DefTripCostProjection(DefMileRate rate)
    {
        _rate = rate;
        Name = "Cost";
        FilterIncomingEventsOnStreamType(typeof(DefTrip));
    }

    public void Apply(DefTripMoved e, DefTripCost cost) => cost.Cost += e.Miles * _rate.PerMile;
}

/// <summary>The same member in a later build, with another handler.</summary>
public class DefTripCostProjectionWithFee: SingleStreamProjection<DefTripCost, Guid>
{
    private readonly DefMileRate _rate;

    public DefTripCostProjectionWithFee(DefMileRate rate)
    {
        _rate = rate;
        Name = "Cost";
        FilterIncomingEventsOnStreamType(typeof(DefTrip));
    }

    public void Apply(DefTripMoved e, DefTripCost cost) => cost.Cost += 1 + e.Miles * _rate.PerMile;
    public void Apply(DefTripEnded e, DefTripCost cost) => cost.Cost += 10;
}

public class DefNameCount
{
    public string Id { get; set; } = string.Empty;
    public int Count { get; set; }
}

public class DefNameCountProjection: MultiStreamProjection<DefNameCount, string>
{
    public DefNameCountProjection(DefMileRate rate)
    {
        Name = "Names";
        Identity<DefTripStarted>(x => x.Name);
    }

    public void Apply(DefTripStarted e, DefNameCount count) => count.Count++;
}

public partial class DefTripEventProjection: EventProjection
{
    public DefTripEventProjection(DefMileRate rate)
    {
        Name = "Events";
    }

    public void Project(DefTripEnded e, IDocumentOperations operations)
    {
    }
}

public class DefBareProjection: IProjection
{
    public DefBareProjection(DefMileRate rate)
    {
    }

    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => Task.CompletedTask;
}

/// <summary>
/// marten#6532: a member of a composite that is registered with services has the definition of the projection itself,
/// so a change to it is found.
/// </summary>
public class Bug_6532_composite_members_with_services: IAsyncLifetime
{
    private const string Schema = "bug6532";
    private const string Composite = "Trips";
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

    private DocumentStore theNode(Action<CompositeProjection> configure, ProjectionDefinitionTracking? tracking = null,
        RecordingLogger? logger = null)
    {
        var host = Host.CreateDefaultBuilder().ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (logger != null) logging.AddProvider(new RecordingLoggerProvider(logger));
        }).ConfigureServices(services =>
        {
            services.AddSingleton(new DefMileRate());
            services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = Schema;
                if (tracking.HasValue) opts.Projections.TrackDefinitions(tracking.Value);
                opts.Projections.CompositeProjectionFor(Composite, configure);
            });
        }).Build();
        _hosts.Add(host);

        return host.Services.GetRequiredService<IDocumentStore>().As<DocumentStore>();
    }

    private static ProjectionDefinition theDefinition(DocumentStore store)
        => ((IEventStore)store).ProjectionDefinitions().Single();

    private static async Task runAsync(DocumentStore store)
    {
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<DefTrip>(Guid.NewGuid(), new DefTripStarted("One"), new DefTripMoved(5), new DefTripEnded());
            await session.SaveChangesAsync(token);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public void has_the_definition_it_has_without_services(ServiceLifetime lifetime)
    {
        var rate = new DefMileRate();

        var direct = theDefinition(theNode(composite =>
        {
            composite.Add(new DefTripCostProjection(rate));
            composite.Add(new DefNameCountProjection(rate));
            composite.Add(new DefTripEventProjection(rate));
            composite.Add(new DefBareProjection(rate));
        }));

        var withServices = theDefinition(theNode(composite =>
        {
            composite.AddProjectionWithServices<DefTripCostProjection>(lifetime, configure: x => x.Name = "Cost");
            composite.AddProjectionWithServices<DefNameCountProjection>(lifetime, configure: x => x.Name = "Names");
            composite.AddProjectionWithServices<DefTripEventProjection>(lifetime, configure: x => x.Name = "Events");
            composite.AddProjectionWithServices<DefBareProjection>(lifetime);
        }));

        foreach (var member in direct.Members)
        {
            withServices.Members.Single(x => x.Name == member.Name).ToJson().ShouldBe(member.ToJson());
        }

        withServices.Members.Count.ShouldBe(4);
        withServices.Members.Single(x => x.Name == "Cost").Code.ShouldBe(ProjectionCodeVisibility.Visible);
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public void says_how_the_events_of_an_identity_are_found(ServiceLifetime lifetime)
    {
        var store = theNode(composite =>
        {
            composite.AddProjectionWithServices<DefTripCostProjection>(lifetime);
            composite.AddProjectionWithServices<DefNameCountProjection>(lifetime);
            composite.AddProjectionWithServices<DefTripEventProjection>(lifetime);
        });

        var members = store.Options.Projections.All.OfType<CompositeProjection>().Single().AllProjections().ToArray();
        var rate = new DefMileRate();

        members[0].ShouldBeAssignableTo<IHasIdentityAccess>()!.IdentityAccess
            .ShouldBe(((IHasIdentityAccess)new DefTripCostProjection(rate)).IdentityAccess);
        members[1].ShouldBeAssignableTo<IHasIdentityAccess>()!.IdentityAccess.Class
            .ShouldBe(((IHasIdentityAccess)new DefNameCountProjection(rate)).IdentityAccess.Class);

        // No identities, as without services
        (members[2] is IHasIdentityAccess).ShouldBeFalse();
    }

    // marten#6533: an event whose class was moved is found through the event types of the member
    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public void knows_the_event_types_of_the_projection(ServiceLifetime lifetime)
    {
        var store = theNode(composite =>
        {
            composite.AddProjectionWithServices<DefTripCostProjection>(lifetime);
            composite.AddProjectionWithServices<DefNameCountProjection>(lifetime);
            composite.AddProjectionWithServices<DefTripEventProjection>(lifetime);
        });
        var rate = new DefMileRate();
        ProjectionBase[] direct = [new DefTripCostProjection(rate), new DefNameCountProjection(rate), new DefTripEventProjection(rate)];
        foreach (var projection in direct) projection.AssembleAndAssertValidity();

        var members = store.Options.Projections.All.OfType<CompositeProjection>().Single().AllProjections()
            .Cast<ProjectionBase>().ToArray();
        for (var i = 0; i < direct.Length; i++)
        {
            direct[i].IncludedEventTypes.ShouldNotBeEmpty();
            members[i].IncludedEventTypes.ShouldBe(direct[i].IncludedEventTypes, ignoreOrder: true);
        }
    }

    [Fact]
    public async Task a_change_is_reported_when_the_projection_starts()
    {
        await runAsync(theNode(x => x.AddProjectionWithServices<DefTripCostProjection>(configure: p => p.Name = "Cost"),
            ProjectionDefinitionTracking.Warn));

        var logger = new RecordingLogger();
        var next = theNode(x => x.AddProjectionWithServices<DefTripCostProjectionWithFee>(configure: p => p.Name = "Cost"),
            ProjectionDefinitionTracking.Warn, logger);
        await runAsync(next);

        logger.Entries.Single(x => x.Level == LogLevel.Warning && x.Message.Contains("changed without a version bump"))
            .Message.ShouldContain("DefTripEnded");
        (await next.Advanced.FetchProjectionDefinitionsAsync(token)).Single().IsMixed.ShouldBeTrue();
    }

    [Fact]
    public async Task a_change_is_refused_under_throw()
    {
        await runAsync(theNode(x => x.AddProjectionWithServices<DefTripCostProjection>(configure: p => p.Name = "Cost"),
            ProjectionDefinitionTracking.Throw));

        var next = theNode(x => x.AddProjectionWithServices<DefTripCostProjectionWithFee>(configure: p => p.Name = "Cost"),
            ProjectionDefinitionTracking.Throw);

        using var daemon = await next.BuildProjectionDaemonAsync();
        var refused = await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync($"{Composite}:All", token));
        refused.InnerException.ShouldBeOfType<ProjectionDefinitionChangedException>().Message.ShouldContain("DefTripEnded");
    }

    // What an earlier version recorded for such a member: its kind and its lifecycle. Nothing is known to have changed
    [Theory]
    [InlineData(ProjectionDefinitionTracking.Warn)]
    [InlineData(ProjectionDefinitionTracking.Throw)]
    public async Task a_stored_definition_that_holds_nothing_does_not_count_as_a_change(ProjectionDefinitionTracking tracking)
    {
        var logger = new RecordingLogger();
        var store = theNode(x => x.AddProjectionWithServices<DefTripCostProjection>(configure: p => p.Name = "Cost"),
            tracking, logger);
        var running = theDefinition(store);
        var empty = running.Members.Single();
        empty = new ProjectionDefinition(empty.Name, empty.Version, 0, ProjectionCodeVisibility.NotVisible,
            ["DefTripCostProjection is not an aggregation or event projection the source generator hashes"],
            empty.Components.Where(x => x.Key is DefinitionKeys.Kind or DefinitionKeys.Lifecycle));
        var recorded = new ProjectionDefinition(running.Name, running.Version, running.Scheme, running.Code,
            running.CodeNotes, running.Components, [empty]);

        var database = (MartenDatabase)store.Tenancy.Default.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent), token);
        (await database.TryInsertProjectionDefinitionAsync(new StoredProjectionDefinition(recorded, recorded),
            "an earlier build", token)).ShouldBeTrue();

        await runAsync(store);

        var state = (await store.Advanced.FetchProjectionDefinitionsAsync(token)).Single();
        state.IsMixed.ShouldBeFalse();
        state.Stored.Clean.ShouldBe(running);

        // Said once, and not as a change
        var said = logger.Entries.Single(x => x.Message.Contains("couldn't fully compare"));
        said.Message.ShouldNotContain("mix of two definitions");
        said.Message.ShouldNotContain("Re-fold");
        said.Message.ShouldNotContain("New version");
    }
}
