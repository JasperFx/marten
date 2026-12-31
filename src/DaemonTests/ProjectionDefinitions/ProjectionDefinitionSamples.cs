using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.TestSupport;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// The code samples of docs/events/projections/definitions.md. Compiled, not run.
/// </summary>
public static class ProjectionDefinitionSamples
{
    public static void TrackDefinitions(IServiceCollection services, string connectionString)
    {
        #region sample_track_projection_definitions

        services.AddMarten(opts =>
        {
            opts.Connection(connectionString);

            opts.Projections.Add(new DefTripProjectionA(), ProjectionLifecycle.Async);

            // Record each projection's definition in mt_projection_definitions, and
            // log a warning when one changes without a version bump.
            // Record logs the change at information level instead, and
            // Throw refuses to run the projection until the change is cleared
            opts.Projections.TrackDefinitions(ProjectionDefinitionTracking.Warn);
        });

        #endregion
    }

    #region sample_projection_definitions_lock_file_test

    // In a test project of the application. The lock file sits beside this test
    // and is checked in. Run the test once with the environment variable
    // JASPERFX_UPDATE_PROJECTION_LOCK=true to write it
    public static void projections_match_the_lock_file(IHost host)
    {
        // The host is built and never started, so no database is needed
        host.Services.AssertProjectionDefinitionsMatch("projections.lock.json");
    }

    #endregion

    public static async Task AcceptADefinition(IDocumentStore store, CancellationToken token)
    {
        #region sample_accept_projection_definition

        // In every database of the store
        await store.Advanced.AcceptProjectionDefinitionAsync("DefTrip", token);

        // Or in the database of one tenant
        await store.Advanced.AcceptProjectionDefinitionAsync("DefTrip", "tenant3", token);

        #endregion
    }

    public static async Task ReadTheStoredDefinitions(IDocumentStore store, CancellationToken token)
    {
        #region sample_fetch_projection_definitions

        var definitions = await store.Advanced.FetchProjectionDefinitionsAsync(token);

        foreach (var definition in definitions.Where(x => x.IsMixed))
        {
            // The current definition compared with the one the documents were last built under
            var change = definition.Change!;

            Console.WriteLine(
                $"{definition.Name} v{definition.Version} in {definition.DatabaseIdentifier}: mixed since {definition.ChangedAt:u}");
            Console.WriteLine(change.Describe());
        }

        #endregion
    }

    public static async Task composite_keep_reports(IDocumentStore store, CancellationToken token)
    {
        #region sample_composite_keep_reports

        // Compared with a lock file. No database is opened
        var recorded = ProjectionDefinitionLock.ReadFrom("projections.lock.json");
        var reports = store.Advanced.CompositeKeepReports(recorded.Entries.Select(x => x.Definition));

        // Or with what every database has recorded, for a store that tracks definitions
        reports = await store.Advanced.FetchCompositeKeepReportsAsync(token);

        foreach (var report in reports)
        {
            Console.WriteLine($"{report.Name}: {report.CouldKeep} of {report.Members.Count} could keep their documents");

            foreach (var member in report.Members.Where(x => !x.CouldKeep))
            {
                Console.WriteLine($"{member.Name}: {string.Join("; ", member.Reasons.Select(x => x.Text))}");
            }
        }

        #endregion
    }
}
