#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Shouldly;
using Xunit;

namespace DaemonTests.ShardCounts;

/// <summary>
///     marten#6005: a projection with data keeps its number of shards until it is rebuilt or gets a new version. Two
///     layouts own the same streams, so they never run beside each other, also while a deployment rolls over the nodes.
/// </summary>
public class changing_a_shard_count: ShardCountContext
{
    public changing_a_shard_count(): base("shard_count_changes")
    {
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(4, 1)]
    [InlineData(2, 4)]
    [InlineData(4, 2)]
    public async Task a_changed_count_does_not_start_until_a_rebuild(int before, int after)
    {
        var old = StoreWith(before);
        var ids = await AppendAsync(old, 100);
        var oldDaemon = await DaemonAsync(old);
        await old.WaitForNonStaleProjectionDataAsync(Timeout);
        await oldDaemon.StopAllAsync();
        var stored = await StoredProgressAsync();

        // The next deployment
        var store = StoreWith(after);
        await AppendToAsync(store, ids);
        var daemon = await DaemonAsync(store);
        RunningShards(daemon).ShouldBeEmpty();

        foreach (var shard in store.Options.Projections.AllShards().Select(x => x.Name))
        {
            var failure =
                await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shard, Cancellation));
            failure.Reason.ShouldBe(ShardStartFailureReason.ShardCountChanged);
            failure.Message.ShouldContain($"is registered with ShardCount = {after}");
            failure.Message.ShouldContain($"built with ShardCount = {before}");
        }

        // Nothing was touched
        (await StoredProgressAsync()).ShouldBe(stored, ignoreOrder: true);

        await daemon.RebuildProjectionAsync("Parcels", Cancellation);
        await EveryEventWasAppliedOnceAsync(store, 100);

        // Only the new layout is left, and a node that still has the old one is refused now
        var names = (await StoredProgressAsync()).Where(x => x.Value != ShardLayout.Fence).Select(x => x.Key).ToArray();
        names.OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(store.Options.Projections.AllShards().Select(x => x.Name.Identity));
        (await StoredProgressAsync()).ContainsKey("Parcels:All").ShouldBeTrue();
        await oldDaemon.StartAllAsync();
        RunningShards(oldDaemon).ShouldBeEmpty();

        await daemon.StartAllAsync();
        await AppendToAsync(store, ids);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        await EveryEventWasAppliedOnceAsync(store, 100);
    }

    [Fact]
    public async Task a_new_version_runs_beside_the_old_one()
    {
        var old = StoreWith(1);
        var ids = await AppendAsync(old, 100);
        var oldDaemon = await DaemonAsync(old);
        await old.WaitForNonStaleProjectionDataAsync(Timeout);

        var store = StoreWith(4, version: 2);
        var daemon = await DaemonAsync(store);
        await AppendToAsync(store, ids);
        await old.WaitForNonStaleProjectionDataAsync(Timeout);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        RunningShards(oldDaemon).ShouldBe(["Parcels:All"]);
        RunningShards(daemon).Length.ShouldBe(4);
        await EveryEventWasAppliedOnceAsync(old, 100);
        await EveryEventWasAppliedOnceAsync(store, 100);

        // Version 1 isn't fenced off, version 2 is
        var stored = await StoredProgressAsync();
        stored["Parcels:All"].ShouldBeLessThan(ShardLayout.Fence);
        stored["Parcels:V2:All"].ShouldBe(ShardLayout.Fence);
    }

    /// <summary>
    ///     The daemon's check before a start can't see a layout that has no progress yet. The first commits decide then,
    ///     and only one of the two layouts gets one.
    /// </summary>
    [Fact]
    public async Task two_layouts_that_both_start_without_progress()
    {
        var old = StoreWith(1);
        var store = StoreWith(4);
        await old.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var oldDaemon = await DaemonAsync(old);
        var daemon = await DaemonAsync(store);
        RunningShards(oldDaemon).Length.ShouldBe(1);
        RunningShards(daemon).Length.ShouldBe(4);

        var ids = await AppendAsync(store, 200);
        await EventuallyAsync(async () => RunningShards(oldDaemon).Length == 0 || RunningShards(daemon).Length == 0,
            "one layout stops");

        // Whoever it was goes on alone
        var winner = RunningShards(oldDaemon).Length > 0 ? old : store;
        await AppendToAsync(store, ids);
        await winner.WaitForNonStaleProjectionDataAsync(Timeout);
        await EveryEventWasAppliedOnceAsync(winner, 200);

        // And the other one is refused for good
        var loser = ReferenceEquals(winner, old) ? daemon : oldDaemon;
        await loser.StartAllAsync();
        RunningShards(loser).ShouldBeEmpty();
        await EveryEventWasAppliedOnceAsync(winner, 200);
    }

    /// <summary>
    ///     What a node on a Marten without shard counts does: nothing asks it before its shard starts. It has only the
    ///     progression table to go by.
    /// </summary>
    [Fact]
    public async Task the_fence_holds_a_node_that_knows_nothing_about_ranges()
    {
        var store = StoreWith(4);
        await AppendAsync(store, 50);
        var daemon = await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        // Its shard was running without progress: the first position can't be inserted, and the batch rolls back
        var failure = await Should.ThrowAsync<Npgsql.PostgresException>(() => ExecuteAsync(
            $"delete from {ProgressionTable} where name = 'Parcels:All' and last_seq_id = 0; insert into {ProgressionTable} (name, last_seq_id) values ('Parcels:All', 12)"));
        failure.SqlState.ShouldBe("23505");
        DocumentStore.IsProgressionFirstInsertConflict(failure).ShouldBe(true);

        // Its shard starts: it reads a position past every event there will be
        (await StoredProgressAsync())["Parcels:All"].ShouldBe(long.MaxValue);
        RunningShards(daemon).Length.ShouldBe(4);
    }

    [Fact]
    public async Task a_rebuild_puts_the_fence_up_before_it_replays()
    {
        var old = StoreWith(1);
        await AppendAsync(old, 20);
        var oldDaemon = await DaemonAsync(old);
        await old.WaitForNonStaleProjectionDataAsync(Timeout);
        await oldDaemon.StopAllAsync();

        var store = StoreWith(4);
        await ((JasperFx.Events.IEventStore<IDocumentOperations, IQuerySession>)store)
            .TeardownExistingProjectionStateAsync((IEventDatabase)store.Tenancy.Default.Database, "Parcels", Cancellation);

        (await StoredProgressAsync()).ShouldBe(new Dictionary<string, long> { ["Parcels:All"] = ShardLayout.RebuildFence });

        // Neither a node with the old number starts a shard now, nor another one with the new number, which would replay
        // the events beside the rebuild and with side effects
        await oldDaemon.StartAllAsync();
        RunningShards(oldDaemon).ShouldBeEmpty();
        var another = await DaemonAsync(StoreWith(4));
        RunningShards(another).ShouldBeEmpty();
        (await Should.ThrowAsync<ShardStartException>(() =>
                another.StartAgentAsync(new ShardName("Parcels", "0000-0255", 1), Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
    }

    /// <summary>The other nodes ask for their shards all the time while one of them rebuilds the projection.</summary>
    [Theory]
    [InlineData(1, 4)]
    [InlineData(4, 1)]
    [InlineData(4, 4)]
    public async Task other_nodes_wait_for_the_end_of_a_rebuild(int before, int after)
    {
        var old = StoreWith(before);
        await AppendAsync(old, 500);
        var oldDaemon = await DaemonAsync(old);
        await old.WaitForNonStaleProjectionDataAsync(Timeout);
        await oldDaemon.StopAllAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = StoreWith(after, gate: gate.Task);
        var daemon = await DaemonAsync(store, start: false);
        var others = new[] { await DaemonAsync(StoreWith(after), start: false), oldDaemon };

        var rebuild = daemon.RebuildProjectionAsync("Parcels", Cancellation);
        await EventuallyAsync(async () => (await StoredProgressAsync()).ContainsValue(ShardLayout.RebuildFence),
            "the rebuild has begun");

        for (var i = 0; i < 5; i++)
        {
            foreach (var other in others)
            {
                await other.StartAllAsync();
                RunningShards(other).ShouldBeEmpty();
            }
        }

        rebuild.IsCompleted.ShouldBeFalse();
        gate.SetResult();
        await rebuild;
        await EveryEventWasAppliedOnceAsync(store, 500);

        await others[0].StartAllAsync();
        RunningShards(others[0]).Length.ShouldBe(after);
    }

    [Fact]
    public async Task ranges_that_start_from_the_present_are_fenced_too()
    {
        var store = StoreWith(2, configure: opts =>
            opts.Projections.All.Single().Options.SubscribeFromPresent());
        await AppendAsync(store, 10);
        await DaemonAsync(store);

        // Their first position is written before a batch
        await EventuallyAsync(async () => (await StoredProgressAsync()).Count == 3, "every shard has a position");
        (await StoredProgressAsync())["Parcels:All"].ShouldBe(ShardLayout.Fence);
    }

    [Fact]
    public async Task a_rebuild_of_ranges_that_start_at_a_later_sequence()
    {
        var store = StoreWith(2, configure: opts =>
            opts.Projections.All.Single().Options.SubscribeFromSequence(10));
        await AppendAsync(store, 20);
        var daemon = await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        await daemon.RebuildProjectionAsync("Parcels", Cancellation);

        await using var query = store.QuerySession();
        (await query.Query<Parcel>().ToListAsync(Cancellation)).SelectMany(x => x.Sequences).OrderBy(x => x)
            .ShouldBe(Enumerable.Range(11, 30).Select(x => (long)x));
        (await StoredProgressAsync())["Parcels:All"].ShouldBe(ShardLayout.Fence);
        await daemon.StartAllAsync();
        RunningShards(daemon).Length.ShouldBe(2);
    }

    [Fact]
    public async Task an_unfinished_rebuild_by_identity_of_the_one_shard_holds_the_ranges_back()
    {
        var old = StoreWith(1);
        await AppendAsync(old, 5);
        await old.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await ExecuteAsync(
            $"insert into {SchemaName}.mt_rebuild_plan (shard_name, tenant_id, ceiling, total, completed, failed, status, started_at) values ('Parcels:All', '*DEFAULT*', 10, 5, 2, 0, 'rebuilding', now())");

        var store = StoreWith(4);
        var daemon = await DaemonAsync(store);
        (await Should.ThrowAsync<ShardStartException>(() =>
                daemon.StartAgentAsync(new ShardName("Parcels", "0000-0255", 1), Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        // A rebuild drops it
        await daemon.RebuildProjectionAsync("Parcels", Cancellation);
        await daemon.StartAllAsync();
        RunningShards(daemon).Length.ShouldBe(4);
        await EveryEventWasAppliedOnceAsync(store, 5);
    }
}
