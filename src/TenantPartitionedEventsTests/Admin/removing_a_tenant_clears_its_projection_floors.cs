using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.Admin;

/// <summary>
/// #5740 / jasperfx#809: under per-tenant partitioning a projection's start floor is stored per tenant, and a
/// re-added tenant restarts its sequence at 1. A floor its previous incarnation pinned would make the new one's
/// projections skip every event below it, so removing a tenant has to take its floors along. Other tenants'
/// floors and the store-global one stay.
/// </summary>
public class removing_a_tenant_clears_its_projection_floors: SharedPartitionedContext
{
    public removing_a_tenant_clears_its_projection_floors(SharedPartitionedFixture fixture): base(fixture)
    {
    }

    private readonly string _floorDel = NewTenant("fl_del");
    private readonly string _floorDelKept = NewTenant("fl_delk");
    private readonly string _floorRem = NewTenant("fl_rem");
    private readonly string _floorRemKept = NewTenant("fl_remk");
    private readonly string _skipRem = NewTenant("sk_rem");
    private readonly string _skipRemKept = NewTenant("sk_remk");
    private readonly string _markRem = NewTenant("mk_rem");
    private readonly string _markRemKept = NewTenant("mk_remk");
    private readonly string _silentDel = NewTenant("sr_del");
    private readonly string _silentDelKept = NewTenant("sr_delk");
    private readonly string _planDel = NewTenant("pl_del");
    private readonly string _planDelKept = NewTenant("pl_delk");

    private const string Projection = "DelCountProjection";

    private IEventDatabase Database => (IEventDatabase)Store.Storage.Database;

    private async Task SeedFloorsAsync(string doomed, string kept)
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, doomed, kept);
        await SetFloorsAsync(doomed, kept);
    }

    private async Task SetFloorsAsync(string doomed, string kept)
    {
        await Database.SetProjectionFloorAsync(Projection, doomed, 100);
        await Database.SetProjectionFloorAsync(Projection, kept, 200);
        await Database.SetProjectionFloorAsync(Projection, null, 300);
    }

    private async Task ShouldHaveOnlyTheSurvivorsAsync(string doomed, string kept)
    {
        (await Database.FetchProjectionFloorAsync(Projection, doomed)).ShouldBeNull();
        (await Database.FetchProjectionFloorAsync(Projection, kept)).ShouldBe(200);
        (await Database.FetchProjectionFloorAsync(Projection, null)).ShouldBe(300);
    }

    [Fact]
    public async Task DeleteAllTenantDataAsync_removes_the_tenants_floors()
    {
        await SeedFloorsAsync(_floorDel, _floorDelKept);

        await Store.Advanced.DeleteAllTenantDataAsync(_floorDel, CancellationToken.None);

        await ShouldHaveOnlyTheSurvivorsAsync(_floorDel, _floorDelKept);
    }

    [Fact]
    public async Task RemoveMartenManagedTenantsAsync_removes_the_tenants_floors()
    {
        await SeedFloorsAsync(_floorRem, _floorRemKept);

        await Store.Advanced.RemoveMartenManagedTenantsAsync([_floorRem], CancellationToken.None);

        await ShouldHaveOnlyTheSurvivorsAsync(_floorRem, _floorRemKept);
    }

    [Fact]
    public async Task a_guid_tenant_named_by_its_partition_suffix_loses_its_floors()
    {
        // Floors are keyed by the canonical tenant id, while RemoveMartenManagedTenantsAsync is handed the
        // hyphen-free partition suffix
        var doomed = Guid.NewGuid();
        var kept = Guid.NewGuid();
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, doomed, kept);
        await SetFloorsAsync(doomed.ToString(), kept.ToString());

        await Store.Advanced.RemoveMartenManagedTenantsAsync([doomed.ToString("N")], CancellationToken.None);

        await ShouldHaveOnlyTheSurvivorsAsync(doomed.ToString(), kept.ToString());
    }

    // #6007: a re-added tenant restarts its sequence at 1, so its recorded high water skips and late events have
    // to go with it too, or its new events would be read as filling the old skipped ranges
    [Fact]
    public async Task RemoveMartenManagedTenantsAsync_removes_the_tenants_high_water_skips_and_late_events()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, _skipRem, _skipRemKept);

        var schema = Store.Options.Events.DatabaseSchemaName;
        await using (var conn = new Npgsql.NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($@"
insert into {schema}.mt_high_water_skips (ending_sequence, tenant_id, starting_sequence, gaps) values
  (10, '{_skipRem}', 5, '{{6,6}}'), (10, '{_skipRemKept}', 5, '{{6,6}}');
insert into {schema}.mt_high_water_late_events (seq_id, tenant_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence) values
  (6, '{_skipRem}', 'a', 'x', 5, 10), (6, '{_skipRemKept}', 'b', 'x', 5, 10);").ExecuteNonQueryAsync();
        }

        await Store.Advanced.RemoveMartenManagedTenantsAsync([_skipRem], CancellationToken.None);

        await using (var conn = new Npgsql.NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            (await conn.CreateCommand(
                    $"select string_agg(tenant_id, ',') from {schema}.mt_high_water_skips").ExecuteScalarAsync())
                .ShouldBe(_skipRemKept);
            (await conn.CreateCommand(
                    $"select string_agg(tenant_id, ',') from {schema}.mt_high_water_late_events").ExecuteScalarAsync())
                .ShouldBe(_skipRemKept);
        }
    }

    // marten#6561: a rebuild by identity planned for the tenant would resume, after the tenant is added again, over
    // a restarted sequence whose events are not the ones it was planned for
    [Fact]
    public async Task DeleteAllTenantDataAsync_removes_the_tenants_rebuild_plans()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, _planDel, _planDelKept);

        var schema = Store.Options.Events.DatabaseSchemaName;
        await using (var conn = new Npgsql.NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            foreach (var tenant in new[] { _planDel, _planDelKept })
            {
                await conn.CreateCommand($@"
insert into {schema}.mt_rebuild_plan (shard_name, tenant_id, ceiling, status) values ('{Projection}:All', '{tenant}', 10, 'running');
insert into {schema}.mt_rebuild_queue (shard_name, tenant_id, ordinal, stream_id) values ('{Projection}:All', '{tenant}', 1, 'one');").ExecuteNonQueryAsync();
            }
        }

        await Store.Advanced.DeleteAllTenantDataAsync(_planDel, CancellationToken.None);

        await using (var conn = new Npgsql.NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            foreach (var table in new[] { "mt_rebuild_plan", "mt_rebuild_queue" })
            {
                (await conn.CreateCommand(
                        $"select string_agg(tenant_id, ',') from {schema}.{table} where tenant_id in ('{_planDel}', '{_planDelKept}')")
                    .ExecuteScalarAsync()).ShouldBe(_planDelKept);
            }
        }
    }

    // jasperfx#1215 / #1222: a cursor left behind by the tenant's previous incarnation would make a new rewrite of it
    // start after events that were never rewritten
    [Fact]
    public async Task RemoveMartenManagedTenantsAsync_removes_the_tenants_event_range_marks()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, _markRem, _markRemKept);
        const string key = "rewrite:tenant-removal:cursor";
        await Database.SetEventRangeMarkAsync(key, _markRem, 100);
        await Database.SetEventRangeMarkAsync(key, _markRemKept, 200);
        await Database.SetEventRangeMarkAsync(key, null, 300);

        await Store.Advanced.RemoveMartenManagedTenantsAsync([_markRem], CancellationToken.None);

        (await Database.FetchEventRangeMarkAsync(key, _markRem)).ShouldBeNull();
        (await Database.FetchEventRangeMarkAsync(key, _markRemKept)).ShouldBe(200);
        (await Database.FetchEventRangeMarkAsync(key, null)).ShouldBe(300);
    }

    // marten#6551: the mark up to which a tenant's projection start is silent names events of the tenant's sequence,
    // which restarts when the tenant is added again
    [Fact]
    public async Task DeleteAllTenantDataAsync_removes_the_tenants_silent_replay_marks()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, _silentDel, _silentDelKept);

        // EventRangeMarks.SilentReplayKey of a tenant's shard
        string keyOf(string tenant) => $"silent-replay:{Projection}:All:{tenant}";
        await Database.SetEventRangeMarkAsync(keyOf(_silentDel), _silentDel, 6);
        await Database.SetEventRangeMarkAsync(keyOf(_silentDelKept), _silentDelKept, 0);

        await Store.Advanced.DeleteAllTenantDataAsync(_silentDel, CancellationToken.None);

        (await Database.FetchEventRangeMarkAsync(keyOf(_silentDel), _silentDel)).ShouldBeNull();
        (await Database.FetchEventRangeMarkAsync(keyOf(_silentDelKept), _silentDelKept)).ShouldBe(0);
    }
}
