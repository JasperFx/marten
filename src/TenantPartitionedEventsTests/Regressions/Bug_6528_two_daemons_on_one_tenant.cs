#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Daemon.HighWater;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.Regressions;

/// <summary>
/// #6528 end to end: a blue/green rollout, where two daemons with different projections poll the same tenant. The one
/// with the short threshold moves the mark past a dead gap while the other one is still waiting for that gap. The
/// other one then finds an append still open right above the new mark, and must not count the time it already waited.
/// </summary>
public partial class Bug_6528_two_daemons_on_one_tenant
{
    private const string Tenant = "t6528_solo";
    private static readonly string Schema = $"bug6528_p{Environment.ProcessId}";

    public class BlueTrip
    {
        public Guid Id { get; set; }
        public int Legs { get; set; }
    }

    public class GreenTrip
    {
        public Guid Id { get; set; }
        public int Legs { get; set; }
    }

    public partial class BlueTripProjection: SingleStreamProjection<BlueTrip, Guid>
    {
        public BlueTripProjection() => Name = "Bug6528Blue";
        public static BlueTrip Create(TripStarted started) => new() { Id = started.Id };
        public void Apply(BlueTrip trip, TripLeg leg) => trip.Legs++;
    }

    public partial class GreenTripProjection: SingleStreamProjection<GreenTrip, Guid>
    {
        public GreenTripProjection() => Name = "Bug6528Green";
        public static GreenTrip Create(TripStarted started) => new() { Id = started.Id };
        public void Apply(GreenTrip trip, TripLeg leg) => trip.Legs++;
    }

    [Fact]
    public async Task neither_daemon_misses_an_append_that_was_open_when_the_other_moved_the_mark()
    {
        // Green polls less often, so it does not see the tenant caught up in the moment between blue's skip and the
        // next append. That poll would end its wait for the dead gap, and the test would pass without the fix.
        using var blue = buildStore(2.Seconds(), 100.Milliseconds(),
            o => o.Projections.Add<BlueTripProjection>(ProjectionLifecycle.Async));
        using var green = buildStore(4.Seconds(), 1.Seconds(),
            o => o.Projections.Add<GreenTripProjection>(ProjectionLifecycle.Async));

        await blue.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);
        await blue.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), TestContext.Current.CancellationToken);
        await blue.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, Tenant);

        using var blueDaemon = await blue.BuildProjectionDaemonAsync();
        using var greenDaemon = await green.BuildProjectionDaemonAsync();

        await appendAsync(blue, 5); // 1 to 5

        await blueDaemon.StartAllAsync();
        await greenDaemon.StartAllAsync();
        await waitForAsync("the first mark", async () => await persistedMarkAsync() == 5);

        // A dead gap at 6. Both daemons start their clocks for it, and blue passes it first
        await using (await OpenAppend.StartAsync(blue, Tenant, 1))
        {
            await appendAsync(blue, 1); // 7
        }

        await waitForAsync("blue to skip the dead gap", async () => await persistedMarkAsync() == 7);

        await using var open = await OpenAppend.StartAsync(blue, Tenant, 2); // 8 and 9
        var last = await appendAsync(blue, 2); // 10 and 11

        // Past the end of green's threshold, counted from the gap at 6
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < 6.Seconds())
        {
            (await persistedMarkAsync()).ShouldBe(7, "an append that is still open can fill the gap above 7");
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        await open.CommitAsync();

        await waitForAsync("both projections to see the last append", async () =>
            await blueLegsAsync(blue, last) == 1 && await greenLegsAsync(green, last) == 1);

        (await blueLegsAsync(blue, open.StreamId)).ShouldBe(1);
        (await greenLegsAsync(green, open.StreamId)).ShouldBe(1);

        await blueDaemon.StopAllAsync();
        await greenDaemon.StopAllAsync();
    }

    private static DocumentStore buildStore(TimeSpan threshold, TimeSpan polling, Action<StoreOptions> configure)
        => DocumentStore.For(o =>
        {
            o.Connection(ConnectionSource.ConnectionString);
            o.DatabaseSchemaName = Schema;
            o.Events.TenancyStyle = TenancyStyle.Conjoined;
            o.Events.UseTenantPartitionedEvents = true;
            o.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            o.Policies.AllDocumentsAreMultiTenanted();

            o.Schema.For<BlueTrip>().DocumentAlias("b6528_blue");
            o.Schema.For<GreenTrip>().DocumentAlias("b6528_green");

            o.Projections.StaleSequenceThreshold = threshold;
            o.Projections.SlowPollingTime = polling;
            o.Projections.FastPollingTime = polling;

            configure(o);
        });

    private static async Task<Guid> appendAsync(IDocumentStore store, int count)
    {
        var streamId = Guid.NewGuid();
        await using var session = store.LightweightSession(Tenant);
        session.Events.StartStream(streamId, new TripStarted(streamId));
        for (var i = 1; i < count; i++)
        {
            session.Events.Append(streamId, new TripLeg(1.0));
        }

        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return streamId;
    }

    private static async Task<int?> blueLegsAsync(IDocumentStore store, Guid id)
    {
        await using var session = store.QuerySession(Tenant);
        return (await session.LoadAsync<BlueTrip>(id))?.Legs;
    }

    private static async Task<int?> greenLegsAsync(IDocumentStore store, Guid id)
    {
        await using var session = store.QuerySession(Tenant);
        return (await session.LoadAsync<GreenTrip>(id))?.Legs;
    }

    private static async Task<long?> persistedMarkAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return (long?)await conn.CreateCommand($"select last_seq_id from {Schema}.mt_event_progression where name = :name")
            .With("name", HighWaterShardIdentity.PerTenant(Tenant))
            .ExecuteScalarAsync();
    }

    private static async Task waitForAsync(string what, Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!await condition())
        {
            stopwatch.Elapsed.ShouldBeLessThan(30.Seconds(), $"Timed out waiting for {what}");
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }
}
