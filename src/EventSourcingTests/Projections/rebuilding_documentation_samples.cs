using System;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Examples;
using JasperFx.Events.Daemon;
using Marten;
using Marten.Events.Aggregation;
using Microsoft.Extensions.Hosting;

namespace EventSourcingTests.Projections.RebuildingSamples;

#region sample_rebuilding_gate_side_effects_behind_prior_version

public class TripProjection : SingleStreamProjection<Trip, Guid>
{
    public TripProjection()
    {
        Version = 3;

        // On by default: side effects only fire for events the prior version (V2) never processed.
        // Set to false to opt out and let the new version re-emit them all
        GateSideEffectsBehindPriorVersion = false;
    }

    // Apply(...) methods and RaiseSideEffects(...) as usual
}

#endregion

#region sample_projection_that_starts_when_released

public class RouteProjection: SingleStreamProjection<Trip, Guid>
{
    public RouteProjection()
    {
        Name = "Route";
        Version = 2;

        // Deploy version 2, but don't build it until somebody releases it
        Options.StartWhenReleased();
    }

    // Apply(...) methods as usual
}

#endregion

/// <summary>
///     The code samples in docs/events/projections/rebuilding.md that no other test shows. Compiled only, never run.
/// </summary>
public static class rebuilding_documentation_samples
{
    public static void rebuild_with_bulk_copy()
    {
        var builder = Host.CreateApplicationBuilder();

        #region sample_rebuilding_with_bulk_copy

        builder.Services.AddMarten(opts =>
        {
            opts.Connection("some connection string");

            // When a rebuild batch's document writes are pure inserts, flush them
            // through PostgreSQL binary COPY instead of the per-row INSERT path.
            opts.Projections.RebuildWithBulkCopy = true;
        });

        #endregion
    }

    public static async Task release_a_projection_version(IDocumentStore store, CancellationToken token)
    {
        #region sample_release_a_projection_version

        // True if this call released it, false if it wasn't held
        var released = await store.Advanced.ProjectionRollouts.ReleaseAsync("Route", 2, token);

        // Every version that waits, or waited, for a release: Held or Building
        foreach (var rollout in await store.Advanced.ProjectionRollouts.AllAsync(token))
        {
            Console.WriteLine($"{rollout.ProjectionName} version {rollout.Version}: {rollout.State}");
        }

        #endregion
    }

    public static async Task rebuild_one_identity(IProjectionDaemon daemon, Guid tripId, CancellationToken token)
    {
        #region sample_rebuilding_one_identity_through_the_daemon

        var result = await daemon.RebuildIdentityAsync("Trip", tenantId: null, identity: tripId, token);

        // The document is now consistent with every event of its stream up to result.BoundCeiling

        #endregion
    }
}
