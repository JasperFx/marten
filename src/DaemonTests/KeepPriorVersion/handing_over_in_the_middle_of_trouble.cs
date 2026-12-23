using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: nodes of different releases that start, stop and lose their connections at any moment
/// </summary>
public class handing_over_in_the_middle_of_trouble: HandoverContext
{
    private readonly ITestOutputHelper _output;

    public handing_over_in_the_middle_of_trouble(ITestOutputHelper output)
    {
        _output = output;
    }

    private const string ApplicationName = "marten-handover-node";

    private static Action<StoreOptions> asNode(int release) => opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString + $";Application Name={ApplicationName}");
        opts.Projections.ReleaseName = $"release {release}";
    };

    // So that there is nearly always a page on its way when something happens
    protected override TimeSpan PageTakes => 30.Milliseconds();

    // What any node may do at any moment, whether that was a good idea or not
    private static async Task<string> move(DocumentStore node, Random random)
    {
        var database = (IEventDatabase)node.Storage.Database;
        var positions = await database.FetchProjectionPositionsAsync("Ledger");
        var from = positions.FirstOrDefault(x => x.SideEffects?.After != null) ??
                   positions.OrderBy(x => x.Name.Version).First();
        var others = positions.Where(x => x != from && x.Sequence <= from.Sequence).ToArray();
        if (others.Length == 0) return "nothing to move";

        var to = others[random.Next(others.Length)];
        var moved = await database.TryMoveSideEffectsAsync(new SideEffectMove(from.Name, to.Name,
            from.SideEffects?.Epoch, to.SideEffects?.Epoch) { OnlyWhenNotAhead = true });
        return $"move {from.Name.Version} to {to.Name.Version}: {moved}";
    }

    // Whatever a node was doing ends here, in the middle of a transaction if there is one
    private static Task loseConnections() => Sql(
        $"select pg_terminate_backend(pid) from pg_stat_activity where application_name = '{ApplicationName}' and datname = current_database()");

    // Refused as long as the version it replaces isn't there everywhere, which the last thing that happened may have
    // undone. A deployment waits for that.
    private async Task<(DocumentStore Node, IProjectionDaemon Daemon)> deploy(int release, uint version, uint? prior)
    {
        for (var i = 0;; i++)
        {
            var node = Node(version, prior, asNode(release));
            try
            {
                return (node, await Run(node));
            }
            catch (ProjectionVersionNotServedException) when (i < 100)
            {
                await Task.Delay(200);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task every_event_gets_its_side_effects_exactly_once(int seed) =>
        trouble(seed, [(1, null), (2, 1), (2, null), (3, 2), (3, null)]);

    // The same line of code in every release, and every node that starts finds out for itself
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task also_without_a_number(int seed) => trouble(seed,
    [
        (1, LedgerProjection.WhicheverIsServed), (2, LedgerProjection.WhicheverIsServed),
        (2, LedgerProjection.WhicheverIsServed), (3, LedgerProjection.WhicheverIsServed),
        (3, LedgerProjection.WhicheverIsServed)
    ]);

    private async Task trouble(int seed, (uint Version, uint? Prior)[] releases)
    {
        var log = new List<string>();
        try
        {
            await trouble(seed, releases, log);
        }
        finally
        {
            _output.WriteLine(string.Join("\n", log));
            foreach (var line in await Lines($"select name || ' ' || last_seq_id || ' epoch ' || coalesce(side_effect_epoch, 0) || ' after ' || coalesce(side_effects_after::text, '-') from {Schema}.mt_event_progression")) _output.WriteLine(line);
            foreach (var line in await Lines($"select concat_ws(' ', name, version, scope, state, detail, now() - last_updated) from {Schema}.mt_event_projection_rollouts order by version, scope")) _output.WriteLine(line);
        }
    }

    private async Task trouble(int seed, (uint Version, uint? Prior)[] releases, List<string> log)
    {
        var random = new Random(seed);
        var writer = Node(1);
        await Append(writer, 20);
        await CatchUp(writer);

        // The releases in the order they are deployed. Each one runs next to the one before it, and sometimes that one
        // comes back
        var running = new List<(int Release, IProjectionDaemon Daemon)>();
        var events = 20;

        using var enough = new CancellationTokenSource();
        var appending = Task.Run(async () =>
        {
            while (!enough.IsCancellationRequested)
            {
                await Append(writer, 1);
                Interlocked.Increment(ref events);
                await Task.Delay(5);
            }
        });

        for (var release = 0; release < releases.Length; release++)
        {
            for (var step = 0; step < 8; step++)
            {
                var what = random.Next(10);
                switch (what)
                {
                    case < 3:
                    {
                        var which = Math.Max(0, release - random.Next(2));
                        try
                        {
                            running.Add((which, await Run(Node(releases[which].Version, releases[which].Prior, asNode(which)))));
                            log.Add($"start {releases[which]}");
                        }
                        catch (ProjectionVersionNotServedException e)
                        {
                            // Too early, so this deployment has to wait
                            log.Add($"refused {releases[which]} ({e.ServedVersion} is served)");
                        }
                        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
                        {
                            log.Add($"failed {releases[which]}");
                        }

                        break;
                    }
                    case 3 when running.Count > 1:
                    {
                        var index = random.Next(running.Count);
                        var (gone, daemon) = running[index];
                        running.RemoveAt(index);
                        await daemon.StopAllAsync();
                        daemon.Dispose();
                        log.Add($"stop {releases[gone]}");
                        break;
                    }
                    case 4:
                        await loseConnections();
                        log.Add("lose connections");
                        break;
                    default:
                        log.Add(await move(writer, random));
                        break;
                }

                await Task.Delay(random.Next(0, 250));
            }

            // This deployment is complete, and the nodes of the ones before it go
            foreach (var old in running.Where(x => x.Release < release).ToArray())
            {
                running.Remove(old);
                await old.Daemon.StopAllAsync();
                old.Daemon.Dispose();
            }

            // The next one follows when the pipeline sees that the version is there
            var (version, prior) = releases[release];
            if (prior.HasValue)
            {
                var (node, daemon) = await deploy(release, version, prior);
                running.Add((release, daemon));
                await Until(node, "Ledger", version, ProjectionRolloutState.Promoted, ProjectionRolloutState.Retired);
                log.Add($"promoted {version}");
            }
        }

        await enough.CancelAsync();
        await appending;

        // A node that lost its connection too often gives up, and something starts it again
        using var last = await Run(Node(3));
        try
        {
            await EveryEventHadItsSideEffectsOnce(30.Seconds());
        }
        finally
        {
            foreach (var (_, daemon) in running) daemon.Dispose();
            foreach (var version in new uint[] { 1, 2, 3 })
            {
                log.Add($"version {version}: {(await PerformedBy(version)).Length} of {events}");
            }
        }

        // It was a test of handing over
        (await PerformedBy(2)).Length.ShouldBeGreaterThan(0);
        (await PerformedBy(3)).Length.ShouldBeGreaterThan(0);
    }
}
