using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Projections;

/// <summary>
/// An async projection's side effects under <c>UseTenantPartitionedEvents</c>. The shared
/// <c>ConjoinedEventTenancyCompliance.projection_side_effect_messages_carry_the_event_tenant</c> fact covers the
/// published messages; this pins where an appended event lands, which that fact can't see.
/// </summary>
/// <remarks>
/// marten#6395: a side effect that appends to the stream its slice started went through the per-event insert, which
/// draws its seq_id from the store-global <c>mt_events_sequence</c> rather than the tenant's own sequence. Depending on
/// where the global sequence stood, the event either collided with a seq_id the tenant had already used, so the
/// daemon's batch failed and the event never arrived, or landed outside the tenant's sequence. The global sequence is
/// moved far ahead here, so the old behaviour shows up as a wrong seq_id every time rather than only on a collision.
/// </remarks>
public class projection_side_effects_per_tenant: PartitionedStoreContext
{
    protected override string SchemaPrefix => "tp_sidefx";

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Events.AddEventType<BeaconLit>();
        opts.Events.AddEventType<BeaconLogged>();
        opts.Projections.Add<BeaconProjection>(ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task an_event_appended_to_the_started_stream_draws_from_the_tenants_own_sequence()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = new NpgsqlCommand($"select setval('{Schema}.mt_events_sequence', 100000)", conn);
            await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        }

        var streamId = Guid.NewGuid();
        await using (var session = Store.LightweightSession(tenant))
        {
            session.Events.StartStream<Beacon>(streamId, new BeaconLit("Amon Din"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await waitForStreamVersionAsync(tenant, streamId, 2);

        await using var query = Store.QuerySession(tenant);
        var events = await query.Events.FetchStreamAsync(streamId, token: TestContext.Current.CancellationToken);

        events.Select(x => x.Data.GetType()).ShouldBe([typeof(BeaconLit), typeof(BeaconLogged)]);
        events.Select(x => x.Version).ShouldBe([1L, 2L]);
        events.Select(x => x.Sequence).ShouldBe([1L, 2L],
            "the side effect's event must take the tenant's next seq_id, not one from the store-global sequence");
        events[1].TenantId.ShouldBe(tenant);

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = new NpgsqlCommand($"select last_value from {Schema}.mt_events_sequence_{tenant}", conn);
            ((long)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).ShouldBe(2,
                "both events drew from the tenant's own sequence");
        }
    }

    private async Task waitForStreamVersionAsync(string tenant, Guid streamId, long version)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        long actual = 0;

        while (DateTimeOffset.UtcNow < deadline)
        {
            await using (var query = Store.QuerySession(tenant))
            {
                var state = await query.Events.FetchStreamStateAsync(streamId, TestContext.Current.CancellationToken);
                actual = state?.Version ?? 0;
            }

            if (actual >= version) return;

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"Stream {streamId} in tenant '{tenant}' stayed at version {actual}, short of {version}.");
    }

    public record BeaconLit(string Name);

    public record BeaconLogged(string Name);

    public class Beacon
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public bool Logged { get; set; }
    }

    public class BeaconProjection: SingleStreamProjection<Beacon, Guid>
    {
        public static Beacon Create(BeaconLit e) => new() { Name = e.Name };

        public void Apply(BeaconLogged e, Beacon beacon) => beacon.Logged = true;

        public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Beacon> slice)
        {
            if (slice.Snapshot != null && !slice.Events().Any(x => x.Data is BeaconLogged))
            {
                slice.AppendEvent(new BeaconLogged(slice.Snapshot.Name));
            }

            return new ValueTask();
        }
    }
}
