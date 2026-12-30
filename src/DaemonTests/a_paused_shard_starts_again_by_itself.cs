using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests;

// jasperfx#1579: the hosted daemon starts a shard again that paused on a failure that stayed for too long. It waits for
// Projections.HealthCheckPollingTime (5 seconds) and looks every AgentPauseTime (1 second). A daemon that the
// application runs by itself has nobody who does that.
public class a_paused_shard_starts_again_by_itself: DaemonContext
{
    private readonly CommittedMessages theMessages = new();
    private readonly Guid[] theStreams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

    public a_paused_shard_starts_again_by_itself(ITestOutputHelper output): base(output)
    {
    }

    private void configure(StoreOptions opts, bool composite, bool defaultWait)
    {
        opts.Events.MessageOutbox = theMessages;
        if (!defaultWait)
        {
            opts.Projections.HealthCheckPollingTime = 200.Milliseconds();
            opts.Projections.AgentPauseTime = 50.Milliseconds();
        }

        // With a cache, what a failed attempt left behind would show
        var projection = new FlakyTallyProjection();
        projection.Options.CacheLimitPerTenant = 1000;

        if (composite)
        {
            opts.Projections.CompositeProjectionFor("FlakyTallies", x => x.Add(projection));
        }
        else
        {
            opts.Projections.Add(projection, ProjectionLifecycle.Async);
        }
    }

    private async Task appendAsync(IDocumentStore store)
    {
        await using var session = store.LightweightSession();
        foreach (var stream in theStreams) session.Events.Append(stream, new SkipTicked());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private void twoDocumentsFail()
    {
        foreach (var stream in theStreams.Take(2)) FlakyTallyProjection.Fail(stream, int.MaxValue, false);
    }

    private void nothingFails()
    {
        foreach (var stream in theStreams) FlakyTallyProjection.Fail(stream, 0, false);
    }

    private static Task<ShardState> pauseOf(IProjectionDaemon daemon)
        => daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Paused, "paused", 30.Seconds());

    private async Task countsShouldBeAsync(IDocumentStore store, int expected)
    {
        await using var query = store.QuerySession();
        var ticks = new List<int>();
        var raised = new List<int>();
        foreach (var stream in theStreams)
        {
            ticks.Add((await query.LoadAsync<FlakyTally>(stream, TestContext.Current.CancellationToken))!.Ticks);
            raised.Add((await query.Events.FetchStreamAsync(stream, token: TestContext.Current.CancellationToken))
                .Count(x => x.Data is SkipNoted));
        }

        var published = theMessages.All().OfType<SkipTallied>().ToArray();
        var sent = theStreams.Select(stream => published.Count(x => x.Id == stream)).ToArray();

        int[] all = [expected, expected, expected];
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"ticks {string.Join(",", ticks)}; raised {string.Join(",", raised)}; sent {string.Join(",", sent)}");
        ticks.ShouldBe(all);
        raised.ShouldBe(all);
        sent.ShouldBe(all);
    }

    // The page with the raised events comes after the one that raised them
    private static async Task positionsShouldBeAtTheEndAsync(IDocumentStore store)
    {
        var last = (await store.Advanced.FetchEventStoreStatistics()).EventSequenceNumber;
        var positions = await store.Advanced.AllProjectionProgress();
        for (var i = 0; i < 100 && positions.Any(x => x.Sequence != last); i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            positions = await store.Advanced.AllProjectionProgress();
        }

        positions.Count.ShouldBeGreaterThan(1);
        positions.ShouldAllBe(x => x.Sequence == last,
            string.Join(", ", positions.Select(x => $"{x.ShardName}: {x.Sequence}")) + $", last event {last}");
    }

    [Theory]
    [InlineData(DaemonMode.Solo, false, false, false)]
    [InlineData(DaemonMode.Solo, true, false, false)]
    [InlineData(DaemonMode.HotCold, false, false, false)]
    [InlineData(DaemonMode.HotCold, true, false, false)]
    // The failure hits the very first page. Not in a composite: one that starts at position 0 beside existing events goes
    // through them in a replay, which raises and sends nothing
    [InlineData(DaemonMode.Solo, false, true, false)]
    // Without changing how long the daemon waits
    [InlineData(DaemonMode.Solo, false, false, true)]
    public async Task under_the_hosted_daemon(DaemonMode mode, bool composite, bool firstPage, bool defaultWait)
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync("paused_shard", TestContext.Current.CancellationToken);
        }

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = "paused_shard";
                configure(opts, composite, defaultWait);
            }).AddAsyncDaemon(mode)).StartAsync(TestContext.Current.CancellationToken);

        var store = host.Services.GetRequiredService<IDocumentStore>();
        var daemon = host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>().DaemonForMainDatabase();
        await daemon.Tracker.WaitForShardCondition(x => x.Action == ShardAction.Started, "started", 30.Seconds());

        var expected = 0;
        if (!firstPage)
        {
            await appendAsync(store);
            await store.WaitForNonStaleProjectionDataAsync(30.Seconds());
            expected++;
        }

        var paused = pauseOf(daemon);
        twoDocumentsFail();
        await appendAsync(store);

        (await paused).Failure!.IsTransient.ShouldBeTrue();
        FlakyTallyProjection.FailuresOf(theStreams[0]).ShouldBeGreaterThanOrEqualTo(6);
        await using (var query = store.QuerySession())
        {
            ((await query.LoadAsync<FlakyTally>(theStreams[2], TestContext.Current.CancellationToken))?.Ticks ?? 0)
                .ShouldBe(expected);
        }

        var clock = Stopwatch.StartNew();
        nothingFails();
        await store.WaitForNonStaleProjectionDataAsync(30.Seconds());
        TestContext.Current.TestOutputHelper!.WriteLine($"caught up after {clock.Elapsed}");
        expected++;

        await countsShouldBeAsync(store, expected);
        await positionsShouldBeAtTheEndAsync(store);

        // And it goes on
        await appendAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(30.Seconds());
        await countsShouldBeAsync(store, expected + 1);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_daemon_run_by_the_application_stays_paused_until_it_is_started()
    {
        StoreOptions(opts => configure(opts, false, false), true);
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await appendAsync(theStore);
        await daemon.WaitForNonStaleData(30.Seconds());

        var paused = pauseOf(daemon);
        twoDocumentsFail();
        await appendAsync(theStore);
        var shard = (await paused).ShardName;
        nothingFails();

        // Ten times what the hosted daemon would wait here
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        daemon.StatusFor(shard).ShouldBe(AgentStatus.Paused);

        await daemon.StartAgentAsync(shard, TestContext.Current.CancellationToken);
        await daemon.WaitForNonStaleData(30.Seconds());
        await countsShouldBeAsync(theStore, 2);
        await daemon.StopAllAsync();
    }
}
