using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.TestSupport;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

public class DefTripSummary
{
    public Guid Id { get; set; }
    public int Moves { get; set; }
}

public class DefTripSummaryProjection: SingleStreamProjection<DefTripSummary, Guid>
{
    public void Apply(DefTripMoved e, DefTripSummary summary) => summary.Moves++;
}

/// <summary>
/// jasperfx#1575 / marten#6006: the check that runs in CI. <c>projections definitions --write</c> and
/// <c>--check</c>, and <c>AssertProjectionDefinitionsMatch</c>, ask a Marten store for its projection definitions
/// and nothing else, so they work where no database can be reached.
/// </summary>
public class projection_definitions_without_a_database: IDisposable
{
    private readonly string theLockFile =
        Path.Combine(AppContext.BaseDirectory, $"projections-{Guid.NewGuid():N}.lock.json");

    private readonly List<IHost> _hosts = new();

    public void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
        if (File.Exists(theLockFile)) File.Delete(theLockFile);
    }

    // The harness's own connection settings, pointed at a port nothing listens on
    private static string anUnreachableDatabase()
        => new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            Host = "127.0.0.1", Port = 1, Timeout = 1
        }.ConnectionString;

    // Built, never started: what the command line does for the definitions action
    private IHost aHost<TInline>() where TInline : SingleStreamProjection<DefTrip, Guid>, new()
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddMarten(opts =>
                {
                    opts.Connection(anUnreachableDatabase());
                    opts.Projections.Add(new TInline(), ProjectionLifecycle.Inline);
                    opts.Projections.Add(new DefTripSummaryProjection(), ProjectionLifecycle.Async);
                    opts.Projections.TrackDefinitions(ProjectionDefinitionTracking.Throw);
                });
            })
            .Build();

        _hosts.Add(host);
        return host;
    }

    private static (bool Passed, RecordingView View) theDefinitionsAction(IHost host, Action<ProjectionInput> configure)
    {
        var input = new ProjectionInput { Action = ProjectionAction.definitions };
        configure(input);

        var view = new RecordingView();
        var stores = host.Services.GetServices<IEventStore>().ToArray();
        return (new ProjectionFingerprintController(stores, view).Execute(input), view);
    }

    [Fact]
    public void the_store_lists_its_inline_projections_as_well_as_its_async_ones()
    {
        var store = (IEventStore)aHost<DefTripProjectionA>().Services.GetRequiredService<IDocumentStore>();

        var definitions = store.ProjectionDefinitions();

        definitions.Select(x => x.Name).ShouldBe([DefinitionTestContext.Projection, nameof(DefTripSummary)],
            ignoreOrder: true);

        definitions.Single(x => x.Name == DefinitionTestContext.Projection)
            .Components[DefinitionKeys.Lifecycle].ShouldBe(nameof(ProjectionLifecycle.Inline));
    }

    [Fact]
    public void write_then_check_the_lock_file_with_no_database()
    {
        var host = aHost<DefTripProjectionA>();

        var written = theDefinitionsAction(host, x => x.WriteFlag = theLockFile);
        written.Passed.ShouldBeTrue(string.Join("\n", written.View.Errors));

        ProjectionDefinitionLock.ReadFrom(theLockFile).Entries.Select(x => x.Definition.Name)
            .ShouldBe([DefinitionTestContext.Projection, nameof(DefTripSummary)], ignoreOrder: true);

        var check = theDefinitionsAction(host, x => x.CheckFlag = theLockFile);
        check.Passed.ShouldBeTrue(string.Join("\n", check.View.Errors));
        check.View.Checks.Single().HasDifferences.ShouldBeFalse();

        // The same check from a test
        host.Services.AssertProjectionDefinitionsMatch(theLockFile).HasDifferences.ShouldBeFalse();
    }

    [Fact]
    public void a_changed_projection_fails_the_check_with_no_database()
    {
        theDefinitionsAction(aHost<DefTripProjectionA>(), x => x.WriteFlag = theLockFile).Passed.ShouldBeTrue();

        // Another build of the application: the inline projection handles one more event type
        var changed = aHost<DefTripProjectionB>();

        var check = theDefinitionsAction(changed, x => x.CheckFlag = theLockFile);
        check.Passed.ShouldBeFalse();

        var difference = check.View.Checks.Single().Differences.Single().Comparison;
        difference.Name.ShouldBe(DefinitionTestContext.Projection);
        difference.AddedEventTypes.ShouldContain(DefinitionTypeNames.For(typeof(DefTripEnded)));

        // No database to ask whether events of the added type exist, so the answer stays open
        difference.DependsOnStoredEvents.ShouldBeTrue();

        Should.Throw<ProjectionDefinitionMismatchException>(() =>
            changed.Services.AssertProjectionDefinitionsMatch(theLockFile));
    }

    private sealed class RecordingView: IProjectionFingerprintView
    {
        public List<ProjectionDefinitionCheck> Checks { get; } = new();
        public List<string> Errors { get; } = new();

        public void WriteDefinitions(ProjectionDefinitionLock definitions)
        {
        }

        public void WriteCheck(ProjectionDefinitionCheck check, bool failed) => Checks.Add(check);

        public void WriteMessage(string message)
        {
        }

        public void WriteError(string message) => Errors.Add(message);

        public bool Confirm(string question) => false;
    }
}
