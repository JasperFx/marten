#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Shouldly;
using Xunit;

namespace DaemonTests.Switchover;

/// <summary>
///     marten#6519: a projection is switched to its new tables and back while events are appended and documents are read,
///     and afterwards every document is compared with the events. The nodes that die are processes of their own.
/// </summary>
/// <remarks>MARTEN_SWITCHOVER_SECONDS makes it longer, to run it by hand.</remarks>
public class switching_over_under_load
{
    private const string NodeVariable = "MARTEN_SWITCHOVER_NODE";
    private static readonly TimeSpan _timeout = 90.Seconds();
    private static readonly int _seconds = int.TryParse(Environment.GetEnvironmentVariable("MARTEN_SWITCHOVER_SECONDS"), out var seconds) ? seconds : 6;
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly ITestOutputHelper _output;

    public switching_over_under_load(ITestOutputHelper output)
    {
        _output = output;
        HaulProjection.Code = "old";
    }

    private static void shouldHaveSucceeded(System.Collections.Generic.IReadOnlyList<ProjectionSwitchoverResult> results)
        => results.Single().Succeeded.ShouldBeTrue(results.Single().Problems.Select(x => x.ToString()).Join("; "));

    private static Task untilAsync(Func<ProjectionSwitchoverStatus?, bool> condition, SwitchoverNode node, IEventStore store)
        => node.UntilAsync(store, condition, _timeout, Cancellation);

    [Theory]
    [InlineData(false, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.PartitionedDocuments)]
    [InlineData(true, LoadTenancy.PartitionedEvents)]
    public async Task forward_and_back(bool composite, LoadTenancy tenancy)
    {
        var node = new SwitchoverNode("switchover_load", composite, tenancy);
        using var store = await node.CreateDatabaseAsync();
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        var traffic = new SwitchoverTraffic(node, store);
        var pause = (_seconds * 1000 / 3).Milliseconds();
        await Task.Delay(pause, Cancellation);
        await node.HasDocumentsOfEveryTenantAsync("old", _timeout);

        HaulProjection.Code = "new";
        shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
        await untilAsync(x => x is { Ready: true, LastComparison: not null }, node, store);

        await timedAsync("Switch", async () => shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation)));
        await Task.Delay(pause, Cancellation);
        (await node.CodesAsync()).ShouldBe(["new"]);

        await timedAsync("Back", async () => shouldHaveSucceeded(await switchovers.SwitchBackAsync(node.Projection, token: Cancellation)));
        await Task.Delay(pause, Cancellation);
        (await node.CodesAsync()).ShouldContain("old");
        await traffic.StopAsync();
        await node.EveryEventCountsOnceAsync(_timeout);

        // And the same from the first event on
        shouldHaveSucceeded(await switchovers.DropRetiredAsync(node.Projection, token: Cancellation));
        await daemon.RebuildProjectionAsync(node.Projection, Cancellation);
        await node.EveryEventCountsOnceAsync(_timeout);
        (await node.CodesAsync()).ShouldBe(["new"]);
        await daemon.StopAllAsync();

        async Task timedAsync(string what, Func<Task> action)
        {
            traffic.ForgetLongest();
            var clock = Stopwatch.StartNew();
            await action();
            _output.WriteLine($"{what}, composite {composite}, {tenancy}: {clock.ElapsedMilliseconds:N0} ms until the answer. {traffic.Describe()}");
        }
    }

    public enum Dies
    {
        WhileItIsBuilt,
        BeforeTheCommit,
        AfterTheCommit
    }

    [Theory]
    [InlineData(Dies.WhileItIsBuilt, LoadTenancy.PartitionedDocuments)]
    [InlineData(Dies.BeforeTheCommit, LoadTenancy.PartitionedDocuments)]
    [InlineData(Dies.AfterTheCommit, LoadTenancy.PartitionedDocuments)]
    [InlineData(Dies.AfterTheCommit, LoadTenancy.PartitionedEvents)]
    public async Task a_process_that_is_killed(Dies when, LoadTenancy tenancy)
    {
        var node = new SwitchoverNode("switchover_killed", true, tenancy);
        using var store = await node.CreateDatabaseAsync();
        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        var traffic = new SwitchoverTraffic(node, store);
        using var first = startNode(node, when);
        try
        {
            await Task.Delay(3.Seconds(), Cancellation);
            shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, new SwitchoverOptions { CatchUpTimeout = 5.Seconds(), SwitchTimeout = 5.Seconds() }, token: Cancellation));

            Task<IReadOnlyList<ProjectionSwitchoverResult>>? asked = null;
            if (when == Dies.WhileItIsBuilt)
            {
                await untilAsync(x => x!.Shards.Any(s => s.CopyPosition > 0), node, store);
                first.Kill();
            }
            else
            {
                await untilAsync(x => x is { Ready: true, LastComparison: not null }, node, store);
                asked = switchovers.SwitchAsync(node.Projection, token: Cancellation);
            }

            await first.WaitForExitAsync(new CancellationTokenSource(_timeout).Token);
            var state = (await switchovers.ReadStatusAsync(node.Projection, token: Cancellation)).Single().State;
            state.ShouldBe(when switch
            {
                Dies.WhileItIsBuilt => ProjectionCopyState.Building,
                Dies.BeforeTheCommit => ProjectionCopyState.Switching,
                _ => ProjectionCopyState.Switched
            });

            // Nobody runs the projection for a while, and the application goes on
            await Task.Delay(500, Cancellation);
            using var second = await store.BuildProjectionDaemonAsync();
            await second.StartAllAsync();
            var answer = asked == null ? null : (await asked).Single();

            // The second node either finishes the switch that was asked for, or it is given up and asked for again
            if (when != Dies.AfterTheCommit && answer?.Succeeded != true)
            {
                await untilAsync(x => x is { State: ProjectionCopyState.Building, Ready: true, LastComparison: not null }, node, store);
                shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
            }

            await Task.Delay(1.Seconds(), Cancellation);
            await traffic.StopAsync();
            await node.EveryEventCountsOnceAsync(_timeout);

            shouldHaveSucceeded(await switchovers.SwitchBackAsync(node.Projection, token: Cancellation));
            await node.EveryEventCountsOnceAsync(_timeout);
            await second.StopAllAsync();
        }
        finally
        {
            if (!first.HasExited) first.Kill();
        }
    }

    private static Process startNode(SwitchoverNode node, Dies when)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            // Nobody reads it, and a pipe that is full would stop the process
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        foreach (var argument in new[] { "--filter-method", $"*{nameof(switching_over_under_load)}.{nameof(the_other_process)}", "--no-progress", "--results-directory", System.IO.Path.GetTempPath() })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment[NodeVariable] = $"{node.Schema}|{node.Composite}|{node.Tenancy}|{when}";
        return Process.Start(start)!;
    }

    // Not a test. It is what startNode() runs in a process of its own, until that is killed
    [Fact]
    public async Task the_other_process()
    {
        var variable = Environment.GetEnvironmentVariable(NodeVariable);
        Assert.SkipWhen(variable == null, "Started by a_process_that_is_killed");

        var parts = variable!.Split('|');
        var node = new SwitchoverNode(parts[0], bool.Parse(parts[1]), Enum.Parse<LoadTenancy>(parts[2]));
        var when = Enum.Parse<Dies>(parts[3]);
        using var store = node.BuildStore();
        store.CopyStorageFor((IEventDatabase)store.Storage.Database).BeforeCommit = async (_, transaction) =>
        {
            if (when == Dies.AfterTheCommit) await transaction.CommitAsync(Cancellation);
            Process.GetCurrentProcess().Kill();
        };

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Task.Delay(3.Minutes(), Cancellation);
    }
}
