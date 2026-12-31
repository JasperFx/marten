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
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Storage;
using Shouldly;
using Xunit;

namespace DaemonTests.Switchover;

/// <summary>
///     marten#6519: a projection is switched to its new tables and back while events are appended and documents are read,
///     and afterwards every document is compared with the events. The nodes that die are processes of their own.
/// </summary>
/// <remarks>
///     To run it by hand, MARTEN_SWITCHOVER_SECONDS makes it longer. MARTEN_SWITCHOVER_MEMBERS (up to 22),
///     MARTEN_SWITCHOVER_STAGES, MARTEN_SWITCHOVER_TENANTS and MARTEN_SWITCHOVER_STREAMS are the size of the larger composite, and
///     MARTEN_SWITCHOVER_EVENTS_PER_SECOND is its traffic. A copy only gets ready while the live shards have time to spare.
/// </remarks>
public class switching_over_under_load
{
    private const string NodeVariable = "MARTEN_SWITCHOVER_NODE";
    private static readonly TimeSpan _timeout = 90.Seconds();
    private static readonly int _seconds = from("MARTEN_SWITCHOVER_SECONDS", 6);
    private static readonly int _members = from("MARTEN_SWITCHOVER_MEMBERS", 7);
    private static readonly int _stages = from("MARTEN_SWITCHOVER_STAGES", 2);
    private static readonly int _tenants = from("MARTEN_SWITCHOVER_TENANTS", 3);
    private static readonly int _streams = from("MARTEN_SWITCHOVER_STREAMS", 200);
    private static readonly int _eventsPerSecond = from("MARTEN_SWITCHOVER_EVENTS_PER_SECOND", 500);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly ITestOutputHelper _output;

    public switching_over_under_load(ITestOutputHelper output)
    {
        _output = output;
        HaulProjection.Code = "old";
    }

    private static int from(string variable, int otherwise) => int.TryParse(Environment.GetEnvironmentVariable(variable), out var number) ? number : otherwise;

    private static void shouldHaveSucceeded(System.Collections.Generic.IReadOnlyList<ProjectionSwitchoverResult> results)
        => results.Single().Succeeded.ShouldBeTrue(results.Single().Problems.Select(x => x.ToString()).Join("; "));

    private static Task untilAsync(Func<ProjectionSwitchoverStatus?, bool> condition, SwitchoverNode node, IEventStore store)
        => node.UntilAsync(store, condition, _timeout, Cancellation);

    [Theory]
    [InlineData(false, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.PartitionedDocuments)]
    [InlineData(true, LoadTenancy.PartitionedEvents)]
    public Task forward_and_back(bool composite, LoadTenancy tenancy)
        => goThereAndBackAsync(new SwitchoverNode("switchover_load", composite, tenancy), 0, _timeout);

    [Theory]
    [InlineData(LoadTenancy.PartitionedDocuments)]
    [InlineData(LoadTenancy.PartitionedEvents)]
    public Task forward_and_back_with_more_members(LoadTenancy tenancy)
        => goThereAndBackAsync(new SwitchoverNode("switchover_size", true, tenancy) { Parts = _members - 2, Stages = _stages, TenantCount = _tenants },
            _streams, _timeout + (_streams / 200).Seconds(), _eventsPerSecond);

    [Theory]
    [InlineData(LoadTenancy.Single)]
    [InlineData(LoadTenancy.PartitionedDocuments)]
    [InlineData(LoadTenancy.PartitionedEvents)]
    public Task forward_and_back_by_identity(LoadTenancy tenancy)
        => goThereAndBackAsync(byIdentity(tenancy), 500, _timeout);

    private static SwitchoverNode byIdentity(LoadTenancy tenancy) => new("switchover_identity", false, tenancy) { Shards = 1, ByIdentity = true };

    // Of the copy, one for each tenant that has events of its own
    private static async Task<IReadOnlyList<RebuildByIdentityStatus>> plansAsync(SwitchoverNode node, DocumentStore store)
    {
        var database = (MartenDatabase)store.Storage.Database;
        var name = new ShardName(node.Projection).ForCopy();
        var names = node.Tenancy == LoadTenancy.PartitionedEvents ? node.Tenants.Select(x => name.ForTenant(x)) : [name];
        var plans = new List<RebuildByIdentityStatus>();
        foreach (var each in names) plans.Add((await database.ReadRebuildByIdentityStatusAsync(each, Cancellation)).ShouldNotBeNull());
        return plans;
    }

    [Theory]
    [InlineData(LoadTenancy.PartitionedDocuments)]
    [InlineData(LoadTenancy.PartitionedEvents)]
    public async Task a_process_that_is_killed_while_it_builds_by_identity(LoadTenancy tenancy)
    {
        var node = byIdentity(tenancy);
        using var store = await node.CreateDatabaseAsync();
        await node.AddStreamsAsync(store, 5000, Cancellation);
        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        using var first = startNode(node, Dies.WhileItIsBuilt);
        try
        {
            await node.EveryEventCountsOnceAsync(_timeout);
            var traffic = new SwitchoverTraffic(node, store, 500);
            shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
            await untilAsync(x => x!.Shards.All(s => s.IdentitiesDone > 0 || s.CopyPosition > 0), node, store);
            first.Kill();
            await first.WaitForExitAsync(new CancellationTokenSource(_timeout).Token);

            var before = await plansAsync(node, store);
            before.ShouldContain(x => x.State == RebuildByIdentityState.Rebuilding && x.Completed > 0 && x.Completed < x.Total);

            using var second = await store.BuildProjectionDaemonAsync();
            await second.StartAllAsync();
            await untilAsync(x => x is { Ready: true, LastComparison: not null }, node, store);

            // It went on where the first one stopped, and didn't begin again
            var after = await plansAsync(node, store);
            after.ShouldAllBe(x => x.State == RebuildByIdentityState.Completed && x.Failed == 0);
            after.Select(x => (x.StartedAt, x.Ceiling, x.Total)).ShouldBe(before.Select(x => (x.StartedAt, x.Ceiling, x.Total)));

            shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
            await Task.Delay(1.Seconds(), Cancellation);
            await traffic.StopAsync();
            await node.EveryEventCountsOnceAsync(_timeout);
            await second.StopAllAsync();
        }
        finally
        {
            if (!first.HasExited) first.Kill();
        }
    }

    private async Task goThereAndBackAsync(SwitchoverNode node, int streams, TimeSpan timeout, int eventsPerSecond = 0)
    {
        using var store = await node.CreateDatabaseAsync();
        await node.AddStreamsAsync(store, streams, Cancellation);
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        if (streams > 0) await node.EveryEventCountsOnceAsync(timeout);
        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        var traffic = new SwitchoverTraffic(node, store, eventsPerSecond);
        var pause = (_seconds * 1000 / 3).Milliseconds();
        await Task.Delay(pause, Cancellation);
        await node.HasDocumentsOfEveryTenantAsync("old", timeout);

        HaulProjection.Code = "new";
        shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
        var building = Stopwatch.StartNew();
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var watching = watchAsync(ready.Token);
        try
        {
            await node.UntilAsync(store, x => x is { Ready: true, LastComparison: not null }, timeout, Cancellation);
        }
        finally
        {
            await ready.CancelAsync();
            await watching;
        }

        _output.WriteLine($"The copy was ready after {building.Elapsed.TotalSeconds:N0} s, {node.Tenants.Length} tenants, {node.Parts} more members, {streams} streams before it");
        if (node.ByIdentity) (await plansAsync(node, store)).ShouldAllBe(x => x.State == RebuildByIdentityState.Completed && x.Total > 0 && x.Failed == 0);

        await timedAsync("Switch", async () => shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation)));
        await Task.Delay(pause, Cancellation);
        (await node.CodesAsync()).ShouldBe(["new"]);

        await timedAsync("Back", async () => shouldHaveSucceeded(await switchovers.SwitchBackAsync(node.Projection, token: Cancellation)));
        await Task.Delay(pause, Cancellation);
        (await node.CodesAsync()).ShouldContain("old");
        await traffic.StopAsync();
        await node.EveryEventCountsOnceAsync(timeout);

        // And the same from the first event on
        shouldHaveSucceeded(await switchovers.DropRetiredAsync(node.Projection, token: Cancellation));
        await daemon.RebuildProjectionAsync(node.Projection, Cancellation);
        await node.EveryEventCountsOnceAsync(timeout);
        (await node.CodesAsync()).ShouldBe(["new"]);
        await daemon.StopAllAsync();

        // Whether the live shards and the copy keep up with what is appended
        async Task watchAsync(CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            while (!token.IsCancellationRequested)
            {
                var status = (await switchovers.ReadStatusAsync(node.Projection, token: Cancellation)).SingleOrDefault();
                _output.WriteLine($"{clock.Elapsed.TotalSeconds:N0} s: {traffic.Events} events since the start, the last event is {await node.LastEventAsync()}, live at {status?.Shards.Sum(x => x.LivePosition)}, copy at {status?.Shards.Sum(x => x.CopyPosition)}");
                try { await Task.Delay(3.Seconds(), token); }
                catch (OperationCanceledException) { }
            }
        }

        async Task timedAsync(string what, Func<Task> action)
        {
            traffic.ForgetLongest();
            var clock = Stopwatch.StartNew();
            await action();
            _output.WriteLine($"{what}, composite {node.Composite}, {node.Tenancy}: {clock.ElapsedMilliseconds:N0} ms until the answer. {traffic.Describe()}");
        }
    }

    public enum Dies
    {
        WhileItIsBuilt,
        BeforeTheCommit,
        AfterTheCommit,
        GoingBackBeforeTheCommit,
        GoingBackAfterTheCommit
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

    [Theory]
    [InlineData(Dies.GoingBackBeforeTheCommit, LoadTenancy.PartitionedDocuments)]
    [InlineData(Dies.GoingBackAfterTheCommit, LoadTenancy.PartitionedDocuments)]
    [InlineData(Dies.GoingBackBeforeTheCommit, LoadTenancy.PartitionedEvents)]
    public async Task a_process_that_is_killed_while_it_goes_back(Dies when, LoadTenancy tenancy)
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
            await untilAsync(x => x is { Ready: true, LastComparison: not null }, node, store);
            shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
            await Task.Delay(1.Seconds(), Cancellation);

            var asked = switchovers.SwitchBackAsync(node.Projection, token: Cancellation);
            await first.WaitForExitAsync(new CancellationTokenSource(_timeout).Token);
            var status = (await switchovers.ReadStatusAsync(node.Projection, token: Cancellation)).Single();
            status.Direction.ShouldBe(ProjectionCopyDirection.Back);

            // All of it or nothing: the record, the generation and the place of the tables
            var isBack = when == Dies.GoingBackAfterTheCommit;
            status.State.ShouldBe(isBack ? ProjectionCopyState.Switched : ProjectionCopyState.Switching);
            (await node.PlaceAsync()).ShouldBe(isBack ? "generation 2, in shadow t, in retired f" : "generation 1, in shadow f, in retired t");

            await Task.Delay(500, Cancellation);
            using var second = await store.BuildProjectionDaemonAsync();
            await second.StartAllAsync();

            // Nobody has to ask again. The next node goes on with it, if need be after another attempt
            await untilAsync(x => x is { State: ProjectionCopyState.Switched, Direction: ProjectionCopyDirection.Back }, node, store);
            await asked;
            await Task.Delay(1.Seconds(), Cancellation);
            await traffic.StopAsync();
            await node.EveryEventCountsOnceAsync(_timeout);

            shouldHaveSucceeded(await switchovers.DropRetiredAsync(node.Projection, token: Cancellation));
            await untilAsync(x => x == null, node, store);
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

        start.Environment[NodeVariable] = $"{node.Schema}|{node.Composite}|{node.Tenancy}|{when}|{node.ByIdentity}";
        return Process.Start(start)!;
    }

    // Not a test. It is what startNode() runs in a process of its own, until that is killed
    [Fact]
    public async Task the_other_process()
    {
        var variable = Environment.GetEnvironmentVariable(NodeVariable);
        Assert.SkipWhen(variable == null, "Started by a_process_that_is_killed");

        var parts = variable!.Split('|');
        var node = bool.Parse(parts[4]) ? byIdentity(Enum.Parse<LoadTenancy>(parts[2])) : new SwitchoverNode(parts[0], bool.Parse(parts[1]), Enum.Parse<LoadTenancy>(parts[2]));
        var when = Enum.Parse<Dies>(parts[3]);
        using var store = node.BuildStore();
        var switches = 0;
        store.CopyStorageFor((IEventDatabase)store.Storage.Database).BeforeCommit = async (_, transaction) =>
        {
            var goesBack = when is Dies.GoingBackBeforeTheCommit or Dies.GoingBackAfterTheCommit;
            if (goesBack && Interlocked.Increment(ref switches) == 1) return;
            if (when is Dies.AfterTheCommit or Dies.GoingBackAfterTheCommit) await transaction.CommitAsync(Cancellation);
            Process.GetCurrentProcess().Kill();

            // Kill() can return before the process is gone, and then the commit would still be sent
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        };

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Task.Delay(3.Minutes(), Cancellation);
    }
}
