#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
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
using IProjectionCoordinator = Marten.Events.Daemon.Coordination.IProjectionCoordinator;

namespace DaemonTests.ShardCounts;

/// <summary>
///     marten#6005: the shards of one projection on two nodes of a <c>HotCold</c> daemon.
/// </summary>
public class shards_on_several_nodes: ShardCountContext
{
    private const int LockId = 60050;

    public shards_on_several_nodes(): base("shard_count_nodes")
    {
    }

    private async Task<IHost> nodeAsync(int leadershipPollingTime)
        => await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMarten(opts =>
                {
                    Configure(opts, 4);
                    opts.Projections.LeadershipPollingTime = leadershipPollingTime;
                    opts.Projections.DaemonLockId = LockId;
                })
                .ApplyAllDatabaseChangesOnStartup()
                .AddAsyncDaemon(DaemonMode.HotCold))
            .StartAsync(Cancellation);

    private static string[] running(IHost node)
        => RunningShards(node.Services.GetRequiredService<IProjectionCoordinator>().DaemonForMainDatabase());

    [Fact]
    public async Task the_shards_run_on_two_nodes_and_move_when_one_stops()
    {
        var shards = ShardLayout.NamesFor("Parcels", 1, 4);

        // HotCold gives no node a share: whoever asks first gets every lock. So two of the four are taken while the
        // first node asks, and the first node doesn't ask again before the second did.
        await using var locks = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await locks.OpenAsync(Cancellation);
        foreach (var shard in shards.Skip(2))
        {
            await locks.CreateCommand(
                    $"select pg_advisory_lock({ProjectionLockIds.Compute(SchemaName, shard, LockId)})")
                .ExecuteNonQueryAsync(Cancellation);
        }

        using var first = await nodeAsync(60_000);
        await EventuallyAsync(() => Task.FromResult(running(first).Length == 2), "the first node runs two shards");

        // Not only closed: a pooled connection keeps its locks
        await locks.CreateCommand("select pg_advisory_unlock_all()").ExecuteNonQueryAsync(Cancellation);

        using var second = await nodeAsync(250);
        await EventuallyAsync(() => Task.FromResult(running(second).Length == 2), "the second node runs the others");

        running(first).ShouldBe(shards.Take(2).Select(x => x.Identity));
        running(second).ShouldBe(shards.Skip(2).Select(x => x.Identity));

        var store = second.Services.GetRequiredService<IDocumentStore>();
        var ids = await AppendAsync(store, 400);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        await EveryEventWasAppliedOnceAsync(store, 400);

        await first.StopAsync(Cancellation);
        await EventuallyAsync(() => Task.FromResult(running(second).Length == 4), "the second node runs all of them");
        await AppendToAsync(store, ids);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        await EveryEventWasAppliedOnceAsync(store, 400);

        await second.StopAsync(Cancellation);
    }
}
