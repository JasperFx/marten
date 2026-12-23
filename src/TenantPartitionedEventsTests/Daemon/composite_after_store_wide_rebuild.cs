#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace TenantPartitionedEventsTests.Daemon;

/// <summary>
/// Under UseTenantPartitionedEvents every tenant numbers its events from 1. A store-wide rebuild of a composite recorded
/// the highest seq_id of all tenants as the progress of each of them, so the next events of a tenant with fewer events
/// were never applied, without an error.
/// </summary>
public partial class composite_after_store_wide_rebuild
{
    public class AfterTrip { public Guid Id { get; set; } public int Legs { get; set; } }
    public class AfterCount { public Guid Id { get; set; } public int Legs { get; set; } }
    public record AfterLeg;

    public partial class AfterTripProjection: SingleStreamProjection<AfterTrip, Guid>
    {
        public void Apply(AfterTrip a, AfterLeg _) => a.Legs++;
    }

    public partial class AfterCountProjection: SingleStreamProjection<AfterCount, Guid>
    {
        public void Apply(AfterCount a, AfterLeg _) => a.Legs++;
    }

    [Fact]
    public async Task a_tenant_with_fewer_events_than_another_misses_nothing()
    {
        var token = TestContext.Current.CancellationToken;
        const string composite = "after-composite";

        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = $"after_composite_p{Environment.ProcessId}";
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseTenantPartitionedEvents = true;
            opts.Policies.AllDocumentsAreMultiTenanted();
            opts.Projections.CompositeProjectionFor(composite, c =>
            {
                c.Add<AfterTripProjection>(stageNumber: 1);
                c.Add<AfterCountProjection>(stageNumber: 2);
            });
        });

        await store.Advanced.Clean.CompletelyRemoveAllAsync(token);
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), token);
        await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "after_large", "after_small");

        async Task append(string tenant, int streams)
        {
            await using var session = store.LightweightSession(tenant);
            for (var i = 0; i < streams; i++) session.Events.StartStream(Guid.NewGuid(), new AfterLeg());
            await session.SaveChangesAsync(token);
        }

        await append("after_large", 50);
        await append("after_small", 5);

        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(composite, 60.Seconds(), token);
        }

        // jasperfx#1506: each tenant's composite progress is its own highest seq_id, not the largest tenant's
        (await compositeProgressAsync(store, composite, "after_small", token)).ShouldBe(5);
        (await compositeProgressAsync(store, composite, "after_large", token)).ShouldBe(50);

        // seq_id 6 to 15 of this tenant
        await append("after_small", 10);
        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            await daemon.CatchUpAsync(token);
        }

        await using var query = store.QuerySession("after_small");
        (await query.Query<AfterTrip>().CountAsync(token)).ShouldBe(15);
        (await query.Query<AfterCount>().CountAsync(token)).ShouldBe(15);
    }

    // The composite's own per-tenant progression row, {Name}:All:{tenantId}
    private static async Task<long?> compositeProgressAsync(IDocumentStore store, string composite, string tenant,
        CancellationToken token)
    {
        await using var conn = new Npgsql.NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select last_seq_id from {store.Options.DatabaseSchemaName}.mt_event_progression where name = @name";
        cmd.Parameters.AddWithValue("name", $"{composite}:All:{tenant}");
        return await cmd.ExecuteScalarAsync(token) as long?;
    }
}
