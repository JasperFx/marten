#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.Switchover;
using Marten.Services;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.Switchover;

/// <summary>marten#6519: who else notices a switchover, and a node that knows nothing of it.</summary>
public class around_a_switchover
{
    private static readonly TimeSpan _timeout = 60.Seconds();
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static void shouldHaveSucceeded(IReadOnlyList<ProjectionSwitchoverResult> results)
        => results.Single().Succeeded.ShouldBeTrue(results.Single().Problems.Select(x => x.ToString()).Join("; "));

    private static Task readyAsync(SwitchoverNode node, IEventStore store) => node.UntilAsync(store,
        x => x is { Ready: true, LastComparison: not null } && x.Shards.All(s => s.Gap == 0), _timeout, Cancellation);

    /// <summary>Writes down how many events the document had in every batch that it is called for.</summary>
    private sealed class Listener: IChangeListener
    {
        public List<long> Before { get; } = [];
        public List<long> After { get; } = [];

        /// <summary>What the session of the batch reads at that moment, after the commit.</summary>
        public List<long> Read { get; } = [];

        private static IEnumerable<Haul> haulsOf(IChangeSet commit) => commit.Inserted.Concat(commit.Updated).OfType<Haul>().Distinct();

        public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            lock (Before) Before.AddRange(haulsOf(commit).Select(x => x.Count));
            return Task.CompletedTask;
        }

        public async Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            foreach (var haul in haulsOf(commit))
            {
                await using var query = session.DocumentStore.QuerySession();
                var stored = await query.LoadAsync<Haul>(haul.Id, token);
                lock (Before)
                {
                    After.Add(haul.Count);
                    Read.Add(stored!.Count);
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_async_listener_is_called_once_for_every_batch_and_never_for_the_copy(bool composite)
    {
        var listener = new Listener();
        var node = new SwitchoverNode("switchover_listener", composite, LoadTenancy.Single) { Configure = opts => opts.Projections.AsyncListeners.Add(listener) };
        using var store = await node.CreateDatabaseAsync();
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        var id = Guid.NewGuid();

        // A batch of its own for every event
        var appended = 0;
        async Task appendAsync()
        {
            await using var session = store.LightweightSession();
            if (appended == 0) session.Events.StartStream(id, new HaulStarted("a"), new HaulMoved("a", 1));
            else session.Events.Append(id, new HaulMoved("a", 1));
            await session.SaveChangesAsync(Cancellation);
            appended++;
            await store.WaitForNonStaleProjectionDataAsync(_timeout);
        }

        await appendAsync();
        await appendAsync();

        // While it is built, and while it follows
        shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
        await readyAsync(node, store);
        await appendAsync();
        await appendAsync();
        await readyAsync(node, store);

        shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
        await appendAsync();
        await appendAsync();

        // The old tables catch up with two events that the listener knows already
        shouldHaveSucceeded(await switchovers.SwitchBackAsync(node.Projection, token: Cancellation));
        await appendAsync();
        await appendAsync();
        await daemon.StopAllAsync();

        long[] once = [1, 2, 3, 4, 5, 6, 7, 8];
        listener.Before.ShouldBe(once);
        listener.After.ShouldBe(once);
        listener.Read.ShouldBe(once);
    }

    [Theory]
    [InlineData(false, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.PartitionedEvents)]
    public async Task a_node_that_knows_nothing_of_a_switch_changes_nothing(bool composite, LoadTenancy tenancy)
    {
        var node = new SwitchoverNode("switchover_older_node", composite, tenancy);
        using (var store = await node.CreateDatabaseAsync())
        {
            using var daemon = await store.BuildProjectionDaemonAsync();
            await daemon.StartAllAsync();
            foreach (var tenant in node.Tenants)
            {
                await using var session = store.LightweightSession(tenant);
                for (var i = 0; i < 10; i++) session.Events.StartStream(Guid.NewGuid(), new HaulStarted("a"), new HaulMoved("a", 1));
                await session.SaveChangesAsync(Cancellation);
            }

            // At position 0 there would be no row that somebody could move
            await node.EveryEventCountsOnceAsync(_timeout);
            var switchovers = ((IEventStore)store).ProjectionSwitchovers();
            shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
            await readyAsync(node, store);
            shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
            await daemon.StopAllAsync();
        }

        // The teardown of a rebuild deletes the documents and the progress in one transaction, in 10.7 as well. With
        // positions for each tenant it goes tenant by tenant
        using var older = (node with { Enabled = false }).BuildStore();
        var events = (IEventStore<IDocumentOperations, IQuerySession>)older;
        var database = (IEventDatabase)older.Storage.Database;
        await shouldBeRefusedAsync(() => tenancy == LoadTenancy.PartitionedEvents
            ? events.DeleteProjectionProgressAsync(database, node.Projection, "red", Cancellation)
            : events.TeardownExistingProjectionStateAsync(database, node.Projection, Cancellation));
        await node.EveryEventCountsOnceAsync(TimeSpan.Zero);

        var shard = tenancy == LoadTenancy.PartitionedEvents ? node.Projection + ":All:red" : node.Projection;
        await shouldBeRefusedAsync(() => events.RewindSubscriptionProgressAsync(database, shard, Cancellation, 0));
        await shouldBeRefusedAsync(() => events.RewindSubscriptionProgressAsync(database, shard, Cancellation, 3));

        // And as somebody would do it
        using (var daemon = await older.BuildProjectionDaemonAsync())
        {
            await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(node.Projection, Cancellation));
            await daemon.StopAllAsync();
        }

        await node.EveryEventCountsOnceAsync(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.Single)]
    [InlineData(true, LoadTenancy.PartitionedEvents)]
    public async Task the_copy_starts_at_the_event_that_its_projection_starts_at(bool composite, LoadTenancy tenancy)
    {
        // In every tenant when each has a sequence of its own
        var node = new SwitchoverNode("switchover_floor", composite, tenancy)
        {
            Configure = opts => opts.Projections.All.Single(x => x.Name == (composite ? "HaulComposite" : "Hauls")).Options.SubscribeFromSequence(2)
        };
        using var store = await node.CreateDatabaseAsync();
        Guid[] before = [.. node.Tenants.Select(_ => Guid.NewGuid())], after = [.. node.Tenants.Select(_ => Guid.NewGuid())];

        async Task appendAsync(string tenant, Guid stream, params object[] events)
        {
            await using var session = store.LightweightSession(tenant);
            if (events[0] is HaulStarted) session.Events.StartStream(stream, events);
            else session.Events.Append(stream, events);
            await session.SaveChangesAsync(Cancellation);
        }

        async Task shouldCountAsync(long count)
        {
            for (var i = 0; i < node.Tenants.Length; i++)
            {
                await using var session = store.QuerySession(node.Tenants[i]);
                (await session.LoadAsync<Haul>(before[i], Cancellation)).ShouldBeNull();
                (await session.LoadAsync<Haul>(after[i], Cancellation))!.Count.ShouldBe(count);
            }
        }

        for (var i = 0; i < node.Tenants.Length; i++)
        {
            await appendAsync(node.Tenants[i], before[i], new HaulStarted("a"), new HaulMoved("a", 1));
            await appendAsync(node.Tenants[i], after[i], new HaulStarted("a"), new HaulMoved("a", 1), new HaulMoved("a", 1));
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.WaitForNonStaleProjectionDataAsync(_timeout);
        await shouldCountAsync(2);

        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
        await readyAsync(node, store);
        shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
        await shouldCountAsync(2);

        for (var i = 0; i < node.Tenants.Length; i++) await appendAsync(node.Tenants[i], after[i], new HaulMoved("a", 1));
        await store.WaitForNonStaleProjectionDataAsync(_timeout);
        await shouldCountAsync(3);
        await daemon.StopAllAsync();
        if (!composite) return;

        // The live members had no rows before the switch. Now they have, and those move with the composite's
        var progress = await store.Advanced.AllProjectionProgress(token: Cancellation);
        foreach (var tenant in tenancy == LoadTenancy.PartitionedEvents ? node.Tenants.Select(x => ":" + x) : [""])
        {
            var position = progress.Single(x => x.ShardName == $"HaulComposite:All{tenant}").Sequence;
            progress.Single(x => x.ShardName == $"Hauls:All{tenant}").Sequence.ShouldBe(position);
            progress.Single(x => x.ShardName == $"HaulDrivers:All{tenant}").Sequence.ShouldBe(position);
        }
    }

    [Fact]
    public async Task a_composite_that_never_had_positions_for_its_members()
    {
        // As Marten leaves them when a composite starts at a later event
        var node = new SwitchoverNode("switchover_no_members", true, LoadTenancy.Single);
        using var store = await node.CreateDatabaseAsync();
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        async Task appendAsync()
        {
            await using var session = store.LightweightSession();
            for (var i = 0; i < 10; i++) session.Events.StartStream(Guid.NewGuid(), new HaulStarted("a"), new HaulMoved("a", 1));
            await session.SaveChangesAsync(Cancellation);
        }

        await appendAsync();
        await node.EveryEventCountsOnceAsync(_timeout);
        await SwitchoverNode.ExecuteAsync($"delete from {node.Schema}.mt_event_progression where name in ('Hauls:All', 'HaulDrivers:All')");

        var switchovers = ((IEventStore)store).ProjectionSwitchovers();
        shouldHaveSucceeded(await switchovers.StartAsync(node.Projection, token: Cancellation));
        await readyAsync(node, store);
        shouldHaveSucceeded(await switchovers.SwitchAsync(node.Projection, token: Cancellation));
        await appendAsync();
        await node.EveryEventCountsOnceAsync(_timeout);
        await daemon.StopAllAsync();
    }

    private static async Task shouldBeRefusedAsync(Func<Task> action)
    {
        var refused = await Should.ThrowAsync<Exception>(action);
        for (var e = refused; e != null; e = e.InnerException!)
        {
            if (e is PostgresException { SqlState: ProgressionGuard.SqlState }) return;
        }

        throw new Exception("It failed for another reason", refused);
    }
}
