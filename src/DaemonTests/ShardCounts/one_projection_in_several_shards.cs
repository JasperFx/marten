#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Events.Daemon;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.ShardCounts;

/// <summary>
///     marten#6005: what the shared <c>ShardCountCompliance</c> suite can't see of Marten: many streams, the SQL of the
///     loader, and the progression table.
/// </summary>
public class one_projection_in_several_shards: ShardCountContext
{
    public one_projection_in_several_shards(): base("shard_counts")
    {
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task thousands_of_guid_streams(int shardCount)
    {
        var store = StoreWith(shardCount);

        // Half of the streams are there before the daemon, and half of them get more events while it runs
        var ids = await AppendAsync(store, 1500);
        var daemon = await DaemonAsync(store);
        await AppendAsync(store, 1500);
        await AppendToAsync(store, ids);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        RunningShards(daemon).ShouldBe(SliceRange.For(shardCount).Select(x => $"Parcels:{x.ShardKey}"));
        await EveryEventWasAppliedOnceAsync(store, 3000);

        // Every range is as far as the event store, and the row of the projection's one shard is only the fence
        var highest = (await store.Advanced.FetchEventStoreStatistics(token: Cancellation)).EventSequenceNumber;
        var stored = await StoredProgressAsync();
        stored.Count.ShouldBe(shardCount + 1);
        stored["Parcels:All"].ShouldBe(ShardLayout.Fence);
        stored.Where(x => x.Key != "Parcels:All").ShouldAllBe(x => x.Value >= highest);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task thousands_of_string_streams(int shardCount)
    {
        var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName;
            opts.DisableNpgsqlLogging = true;
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            opts.Projections.Add(new ParcelRouteProjection(), ProjectionLifecycle.Async,
                asyncConfiguration: o => o.ShardCount = shardCount);
        });
        await using var _ = store;

        var keys = Enumerable.Range(0, 3000).Select(i => $"route/{i}/\u00f8\\{i % 7}").ToArray();
        foreach (var chunk in keys.Chunk(500))
        {
            await using var session = store.LightweightSession();
            foreach (var key in chunk) session.Events.StartStream(key, new ParcelScanned(1), new ParcelScanned(2));
            await session.SaveChangesAsync(Cancellation);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        await daemon.StopAllAsync();

        await using var query = store.QuerySession();
        var expected = (await query.Events.QueryAllRawEvents().OrderBy(x => x.Sequence).ToListAsync(Cancellation))
            .GroupBy(x => x.StreamKey!).ToDictionary(x => x.Key, x => x.Select(e => e.Sequence).ToArray());
        var routes = await query.Query<ParcelRoute>().ToListAsync(Cancellation);
        routes.Count.ShouldBe(3000);
        routes.Where(x => !x.Sequences.SequenceEqual(expected[x.Id])).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_registration_with_a_shard_count()
    {
        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName;
            opts.DisableNpgsqlLogging = true;

            #region sample_projection_shard_count

            // Four shards, each with a quarter of the streams
            opts.Projections.Add(new ParcelProjection(), ProjectionLifecycle.Async,
                asyncConfiguration: options => options.ShardCount = 4);

            // The same for a snapshot
            opts.Projections.Snapshot<ParcelTotal>(SnapshotLifecycle.Async, options => options.ShardCount = 4);

            #endregion
        });

        var ids = await AppendAsync(store, 60);
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        RunningShards(daemon).Length.ShouldBe(8);
        await daemon.StopAllAsync();

        await using var query = store.QuerySession();
        var totals = await query.Query<ParcelTotal>().ToListAsync(Cancellation);
        totals.Select(x => x.Id).OrderBy(x => x).ShouldBe(ids.OrderBy(x => x));
        totals.ShouldAllBe(x => x.Total == 3);
    }

    [Fact]
    public async Task one_stream_id_in_several_tenants_is_one_shards()
    {
        var store = StoreWith(4, configure: opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
        });

        var ids = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var tenant in new[] { "blue", "green" })
        {
            await using var session = store.LightweightSession(tenant);
            foreach (var id in ids) session.Events.StartStream<Parcel>(id, new ParcelScanned(1), new ParcelScanned(2));
            await session.SaveChangesAsync(Cancellation);
        }

        await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        foreach (var tenant in new[] { "blue", "green" })
        {
            await using var query = store.QuerySession(tenant);
            var parcels = await query.Query<Parcel>().ToListAsync(Cancellation);
            parcels.Select(x => x.Id).OrderBy(x => x).ShouldBe(ids.OrderBy(x => x));
            parcels.ShouldAllBe(x => x.Sequences.Count == 2);
        }
    }

    [Fact]
    public async Task the_fallbacks_of_the_loader_keep_to_the_range()
    {
        var store = StoreWith(4);
        await AppendAsync(store, 400);
        var highest = (await store.Advanced.FetchEventStoreStatistics(token: Cancellation)).EventSequenceNumber;

        var shard = store.Options.Projections.AllShards()[1];
        SliceRange.TryParse(shard.Name.ShardKey, out var range).ShouldBeTrue();

        var filters = store.buildEventLoaderFilters([typeof(ParcelScanned)], null, false, [])
            .Append(new Marten.Events.Daemon.Internals.SliceRangeFilter(StreamIdentity.AsGuid, range)).ToArray();
        var loader = new Marten.Events.Daemon.Internals.EventLoader(store,
            (MartenDatabase)store.Tenancy.Default.Database, shard.Options, filters, shard.Name);

        var request = new EventRequest
        {
            Floor = 0,
            HighWater = highest,
            BatchSize = 500,
            Name = shard.Name,
            ErrorOptions = new ErrorHandlingOptions(),
            Runtime = new NulloDaemonRuntime()
        };

        await using var query = store.QuerySession();
        var expected = (await query.Events.QueryAllRawEvents().ToListAsync(Cancellation))
            .Where(x => range.Contains(StreamSlices.For(x.StreamId)))
            .Select(x => x.Sequence).OrderBy(x => x).ToArray();
        expected.Length.ShouldBeInRange(1, 500);

        foreach (var page in new[]
                 {
                     await loader.LoadAsync(request, Cancellation),
                     await loader.LoadWithSkipAheadAsync(request, Cancellation),
                     await loader.LoadWithWindowStepAsync(request, Cancellation)
                 })
        {
            page.Select(x => x.Sequence).ShouldBe(expected);

            // A page that isn't full has seen everything, whoever the last events belong to
            page.Ceiling.ShouldBe(highest);
        }
    }

    [Fact]
    public async Task reading_the_progress_of_the_projection()
    {
        var store = StoreWith(4);
        await AppendAsync(store, 50);
        await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        var database = (MartenDatabase)store.Tenancy.Default.Database;

        // The fence isn't reported as progress
        (await store.Advanced.AllProjectionProgress(token: Cancellation)).Select(x => x.ShardName)
            .Where(x => x.StartsWith("Parcels")).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(["Parcels:0000-0255", "Parcels:0256-0511", "Parcels:0512-0767", "Parcels:0768-1023"]);
        (await store.Advanced.ProjectionProgressFor(new ShardName("Parcels"), token: Cancellation)).ShouldBe(0);

        // The projection is as far as its last shard
        await ExecuteAsync($"update {ProgressionTable} set last_seq_id = 7 where name = 'Parcels:0512-0767'");
        (await database.ReadProjectionProgressAsync("Parcels", null, Cancellation))!.Sequence.ShouldBe(7);
        (await database.ReadProjectionProgressAsync(
            new ShardName("Parcels", "0512-0767", 1), Cancellation))!.Sequence.ShouldBe(7);
    }

    [Fact]
    public async Task correcting_positions_above_the_last_event_leaves_the_fence()
    {
        var store = StoreWith(2);
        await AppendAsync(store, 20);
        var daemon = await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);
        await daemon.StopAllAsync();

        // As after a restore of the events without the progression
        await ExecuteAsync($"update {ProgressionTable} set last_seq_id = 5000 where last_seq_id < 5000");
        await store.Advanced.TryCorrectProgressInDatabaseAsync(Cancellation);

        var stored = await StoredProgressAsync();
        stored["Parcels:All"].ShouldBe(ShardLayout.Fence);
        stored["Parcels:0000-0511"].ShouldBe(40);
        stored["Parcels:0512-1023"].ShouldBe(40);
    }

    [Fact]
    public void not_with_events_partitioned_by_tenant()
    {
        Should.Throw<InvalidProjectionException>(() => StoreWith(4, configure: opts =>
            {
                opts.Events.TenancyStyle = TenancyStyle.Conjoined;
                opts.Events.AppendMode = EventAppendMode.Quick;
                opts.Events.UseTenantPartitionedEvents = true;
                opts.Policies.AllDocumentsAreMultiTenanted();
                opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
            }))
            .Message.ShouldContain(
                "Projection 'Parcels' can't have ShardCount = 4: the store has per-tenant partitioned events (Events.UseTenantPartitionedEvents)");
    }

    [Fact]
    public void one_shard_builds_the_same_query_as_ever()
    {
        var store = StoreWith(1);
        var shard = store.Options.Projections.AllShards().Single();
        shard.Name.Identity.ShouldBe("Parcels:All");

        var filters = store.buildEventLoaderFilters([typeof(ParcelScanned)], null, false, []).ToArray();
        new Marten.Events.Daemon.Internals.EventLoader(store, (MartenDatabase)store.Tenancy.Default.Database,
            shard.Options, filters, shard.Name).CommandText.ShouldNotContain("sha256");
    }

    [Fact]
    public async Task a_single_stream_is_rebuilt_in_the_shard_that_has_it()
    {
        var store = StoreWith(4);
        var ids = await AppendAsync(store, 12);
        await DaemonAsync(store);
        await store.WaitForNonStaleProjectionDataAsync(Timeout);

        foreach (var id in ids)
        {
            await using var session = store.LightweightSession();
            session.Store(new Parcel { Id = id, Sequences = [-1] });
            await session.SaveChangesAsync(Cancellation);
            await store.Advanced.RebuildSingleStreamAsync<Parcel>(id, Cancellation);
        }

        await EveryEventWasAppliedOnceAsync(store, 12);
    }
}
