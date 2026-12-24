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

    // The releases in the order they are deployed. Each one runs next to the one before it, and sometimes that one comes
    // back
    private (uint Version, uint? Prior)[] releases = [(1, null), (2, 1), (2, null), (3, 2), (3, null)];

    // The same line of code in every release
    private static readonly (uint Version, uint? Prior)[] withoutNumbers =
    [
        (1, LedgerProjection.WhicheverIsServed), (2, LedgerProjection.WhicheverIsServed),
        (2, LedgerProjection.WhicheverIsServed), (3, LedgerProjection.WhicheverIsServed),
        (3, LedgerProjection.WhicheverIsServed)
    ];

    // Releases that the next one doesn't wait for
    private int[] _hurried = [];

    private readonly List<(int Release, DocumentStore Node, IProjectionDaemon Daemon)> _running = new();

    private async Task start(int release)
    {
        var node = Node(releases[release].Version, releases[release].Prior, asNode(release));
        try
        {
            _running.Add((release, node, await Run(node)));
        }
        catch (Exception)
        {
            await node.DisposeAsync();
            throw;
        }
    }

    // The whole process goes. A daemon that stops in a process that goes on would still say that it is there
    private async Task stop((int Release, DocumentStore Node, IProjectionDaemon Daemon) node)
    {
        _running.Remove(node);
        await node.Daemon.StopAllAsync();
        node.Daemon.Dispose();
        await node.Node.DisposeAsync();
    }

    // Refused, or left waiting, as long as the version it replaces isn't there everywhere, which the last thing that
    // happened may have undone. A deployment waits for that, while the release before it goes on. If nothing of that one
    // is left, somebody has to put it back
    private async Task deploy(int release, List<string> log)
    {
        for (var i = 0;; i++)
        {
            try
            {
                await start(release);
                if (_hurried.Contains(release) || !await waits(_running[^1].Node, releases[release].Version) || i == 100)
                {
                    log.Add($"deployed {releases[release]}");
                    return;
                }

                // What 'projections rollouts --assert-not-waiting' is for: without the release before this one, nobody
                // would complete that version
                await stop(_running[^1]);
                await putBack(release, log);
                await Task.Delay(200);
            }
            catch (ProjectionVersionNotServedException) when (i < 100)
            {
                await putBack(release, log);
                await Task.Delay(200);
            }
        }
    }

    private static async Task<bool> waits(DocumentStore node, uint version)
        => (await node.Advanced.ProjectionRollouts.AllAsync()).Any(x => x.Version == version && x.WaitsForVersion != null);

    private async Task putBack(int release, List<string> log)
    {
        for (var before = release - 1; before >= 0 && _running.All(x => x.Release < before || x.Release >= release); before--)
        {
            try
            {
                await start(before);
                log.Add($"put back {releases[before]}");
            }
            catch (ProjectionVersionNotServedException)
            {
                // The one before that then
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task every_event_gets_its_side_effects_exactly_once(int seed) => runAsync(seed);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task also_without_a_number(int seed)
    {
        releases = withoutNumbers;
        return runAsync(seed);
    }

    // Version 3 goes out while version 2 is being built, and then version 2 comes back
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task also_when_the_next_version_does_not_wait(int seed)
    {
        const uint served = LedgerProjection.WhicheverIsServed;
        releases = [(1, served), (2, served), (3, served), (2, served), (3, served), (3, served)];
        _hurried = [1, 2];
        return runAsync(seed);
    }

    private async Task runAsync(int seed)
    {
        var log = new List<string>();
        try
        {
            await trouble(seed, log);
        }
        finally
        {
            _output.WriteLine(string.Join("\n", log));
            foreach (var line in await Lines($"select name || ' ' || last_seq_id || ' epoch ' || coalesce(side_effect_epoch, 0) || ' after ' || coalesce(side_effects_after::text, '-') from {Schema}.mt_event_progression")) _output.WriteLine(line);
            foreach (var line in await Lines($"select concat_ws(' ', name, version, scope, state, detail, now() - last_updated) from {Schema}.mt_event_projection_rollouts order by version, scope")) _output.WriteLine(line);
        }
    }

    private async Task trouble(int seed, List<string> log)
    {
        var random = new Random(seed);
        await using (var first = Node(1))
        {
            await Append(first, 20);
            await CatchUp(first);
        }

        // Only appends, so nothing thinks that it runs version 1
        var writer = Node(1);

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
                            await start(which);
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
                    case 3 when _running.Count > 1:
                    {
                        var gone = _running[random.Next(_running.Count)];
                        await stop(gone);
                        log.Add($"stop {releases[gone.Release]}");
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
            await deploy(release, log);
            foreach (var old in _running.Where(x => x.Release < release).ToArray()) await stop(old);

            // The next one follows when the pipeline sees that the version is there
            var (version, prior) = releases[release];
            if (prior.HasValue && !_hurried.Contains(release))
            {
                await Until(_running[^1].Node, "Ledger", version, ProjectionRolloutState.Promoted, ProjectionRolloutState.Retired);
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
            foreach (var node in _running) node.Daemon.Dispose();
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
