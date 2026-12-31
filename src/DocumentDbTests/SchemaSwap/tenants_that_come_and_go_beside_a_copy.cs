using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Events.Daemon.Switchover;
using Marten.Storage;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>
///     marten#6519: Marten finds the partition of a tenant by the name of its table. Between a switch and the moment when the
///     partitions have followed, that name belongs to a partition of the table that went out, so removing a tenant then would
///     take the wrong one.
/// </summary>
public class tenants_that_come_and_go_beside_a_copy: SchemaSwapContext
{
    private const string Trips = "mt_doc_swaptrip";
    private readonly Guid _id = Guid.NewGuid();
    private DocumentStore _store;
    private ProjectionCopyStorage _storage;

    private async Task buildAsync(bool partitioned = true)
    {
        _store = SeparateStore(opts =>
        {
            opts.Projections.EnableSwitchover = true;
            opts.Projections.Switchover.LockTimeout = 100.Milliseconds();
            opts.Projections.Switchover.LockAttempts = 3;
            opts.Projections.Switchover.LockRetryDelay = 50.Milliseconds();
            opts.Policies.AllDocumentsAreMultiTenanted();
            if (partitioned) opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement(Live);
            opts.Projections.CompositeProjectionFor("SwapTrips", x =>
            {
                x.Add<SwapTripProjection>();
                x.Add<SwapDriverProjection>(2);
            });
        });
        await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        if (partitioned) await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "red", "blue");
        _storage = _store.CopyStorageFor((IEventDatabase)_store.Storage.Database);
        await storeAsync(_store, 1);
        (await _storage.CreateAsync(new ProjectionCopyRecord
        {
            ProjectionName = "SwapTrips", Version = 0, CopyId = Guid.NewGuid(), Members = [new("SwapTrip", 1), new("SwapDriver", 1)]
        }, default)).Problems.ShouldBeEmpty();
        await storeAsync(_storage.StoreFor(await recordAsync()), 2);
        foreach (var name in new[] { "SwapTrips", "SwapTrip", "SwapDriver" })
        {
            await ExecuteAsync($"insert into {Live}.mt_event_progression (name, last_seq_id) values ('{name}:All', 10), ('{name}~copy:All', 10)");
        }
    }

    private async Task storeAsync(DocumentStore store, int miles, params string[] tenants)
    {
        foreach (var tenant in tenants.Length == 0 ? ["red", "blue"] : tenants)
        {
            await using var session = store.LightweightSession(tenant);
            session.Store(new SwapTrip { Id = _id, Miles = miles });
            session.Store(new SwapDriver { Id = "Ann", Trips = miles });
            await session.SaveChangesAsync();
        }
    }

    private async Task<ProjectionCopyRecord> recordAsync() => (await _storage.FetchAsync(default)).Records.Single();

    private async Task<ProjectionSwitchResult> switchAsync(bool dies = false)
    {
        var record = (await recordAsync()) with { State = ProjectionCopyState.Switching };
        (await _storage.TryUpdateAsync(record, default)).ShouldBeTrue();
        record = await recordAsync();
        if (dies)
        {
            _storage.BeforeCommit = async (conn, tx) =>
            {
                await tx.CommitAsync();
                await conn.CloseAsync();
            };
        }

        return await _storage.SwitchAsync(new ProjectionSwitchRequest(record, record with { State = ProjectionCopyState.Switched },
            [new ProjectionPosition(ShardName.Compose("SwapTrips", version: 0), 10)], 10.Seconds()), default);
    }

    // Schema and tenant of each partition of the table in a schema, wherever the partition is
    private Task<List<string>> partitionsAsync(string schema) => ListAsync(
        $"""
         select n.nspname || '.' || replace(c.relname, '{Trips}_', '') from pg_inherits i join pg_class c on c.oid = i.inhrelid join pg_namespace n on n.oid = c.relnamespace
         where i.inhparent = to_regclass('{schema}.{Trips}') and c.relname not like '%_default' order by 1
         """);

    private Task<List<string>> tenantsAsync(string schema) => ListAsync($"select tenant_id || ' ' || (data ->> 'Miles') from {schema}.{Trips} order by 1");

    [Fact]
    public async Task a_copy_gets_and_loses_the_partitions_that_the_live_table_does()
    {
        await buildAsync();
        await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "green");
        (await partitionsAsync(Shadow)).ShouldBe([$"{Shadow}.blue", $"{Shadow}.green", $"{Shadow}.red"]);
        await storeAsync(_storage.StoreFor(await recordAsync()), 2, "green");

        await _store.Advanced.RemoveMartenManagedTenantsAsync(["red"], CancellationToken.None);
        (await partitionsAsync(Live)).ShouldBe([$"{Live}.blue", $"{Live}.green"]);
        (await partitionsAsync(Shadow)).ShouldBe([$"{Shadow}.blue", $"{Shadow}.green"]);
        (await switchAsync()).Problems.ShouldBeEmpty();

        // And the table that went out as well, so that going back is possible
        await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "yellow");
        await _store.Advanced.RemoveMartenManagedTenantsAsync(["blue"], CancellationToken.None);
        (await partitionsAsync(Live)).ShouldBe([$"{Live}.green", $"{Live}.yellow"]);
        (await partitionsAsync(Retired)).ShouldBe([$"{Retired}.green", $"{Retired}.yellow"]);
        (await _storage.CheckAsync("SwapTrips", 0, default)).Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task removing_a_tenant_before_the_partitions_have_followed_takes_the_right_one()
    {
        await buildAsync();
        await Should.ThrowAsync<Exception>(() => switchAsync(dies: true));
        (await partitionsAsync(Live)).ShouldBe([$"{Shadow}.blue", $"{Shadow}.red"]);

        await _store.Advanced.RemoveMartenManagedTenantsAsync(["red"], CancellationToken.None);
        (await partitionsAsync(Live)).ShouldBe([$"{Live}.blue"]);
        (await partitionsAsync(Retired)).ShouldBe([$"{Retired}.blue"]);
        (await tenantsAsync(Live)).ShouldBe(["blue 2"]);
        (await tenantsAsync(Retired)).ShouldBe(["blue 1"]);
    }

    [Fact]
    public async Task adding_a_tenant_before_the_partitions_have_followed()
    {
        await buildAsync();
        await Should.ThrowAsync<Exception>(() => switchAsync(dies: true));
        await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "green");
        (await partitionsAsync(Live)).ShouldBe([$"{Live}.blue", $"{Live}.green", $"{Live}.red"]);
        (await partitionsAsync(Retired)).ShouldBe([$"{Retired}.blue", $"{Retired}.green", $"{Retired}.red"]);
        await storeAsync(_store, 3, "green");
        (await tenantsAsync(Live)).ShouldBe(["blue 2", "green 3", "red 2"]);
    }

    [Fact]
    public async Task a_partition_that_can_not_follow_is_a_reason_not_to_change_the_tenants()
    {
        await buildAsync();
        await Should.ThrowAsync<Exception>(() => switchAsync(dies: true));
        await using (var conn = await OpenAsync())
        {
            await using var reading = await conn.BeginTransactionAsync();
            await ScalarAsync<long>(conn, $"select count(*) from {Live}.{Trips} where tenant_id = 'red'", reading);
            (await Should.ThrowAsync<InvalidOperationException>(() => _store.Advanced.RemoveMartenManagedTenantsAsync(["red"], CancellationToken.None)))
                .Message.ShouldContain("Try to change the tenants again");
        }

        (await tenantsAsync(Live)).ShouldBe(["blue 2", "red 2"]);
        await _store.Advanced.RemoveMartenManagedTenantsAsync(["red"], CancellationToken.None);
        (await tenantsAsync(Live)).ShouldBe(["blue 2"]);
    }

    [Fact]
    public async Task no_switch_while_tenants_are_changed()
    {
        await buildAsync();
        await using (await TenantChange.BeginAsync((PostgresqlDatabase)_store.Storage.Database, default))
        {
            var refused = await switchAsync();
            refused.Outcome.ShouldBe(ProjectionSwitchOutcome.Refused);
            refused.Problems.Single().Code.ShouldBe("lock-timeout");
            (await tenantsAsync(Live)).ShouldBe(["blue 1", "red 1"]);
        }

        (await switchAsync()).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
    }

    [Fact]
    public async Task tenants_that_share_a_partition()
    {
        await buildAsync();
        await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, new Dictionary<string, string> { ["small1"] = "small", ["small2"] = "small" });
        await _store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, new Dictionary<string, string> { ["small3"] = "small" });
        var copy = _storage.StoreFor(await recordAsync());
        await storeAsync(copy, 2, "small1", "small2", "small3");
        await storeAsync(_store, 1, "small1", "small2", "small3");

        await _store.Advanced.DeleteAllTenantDataAsync("small2", CancellationToken.None);
        (await tenantsAsync(Live)).ShouldBe(["blue 1", "red 1", "small1 1", "small3 1"]);
        (await tenantsAsync(Shadow)).ShouldBe(["blue 2", "red 2", "small1 2", "small3 2"]);
        (await _storage.CheckAsync("SwapTrips", 0, default)).Problems.ShouldBeEmpty();
    }

    public enum When { WhileItIsBuilt, WhileItWaits, AfterTheSwitch, AfterGoingBack }

    // Often somebody has to be able to say that a tenant's data is gone. A copy, and the tables that a switch took out, have it too
    [Theory]
    [InlineData(When.WhileItIsBuilt, true)]
    [InlineData(When.WhileItIsBuilt, false)]
    [InlineData(When.WhileItWaits, true)]
    [InlineData(When.WhileItWaits, false)]
    [InlineData(When.AfterTheSwitch, true)]
    [InlineData(When.AfterTheSwitch, false)]
    [InlineData(When.AfterGoingBack, true)]
    [InlineData(When.AfterGoingBack, false)]
    public async Task a_removed_tenant_is_gone_from_every_table(When when, bool partitioned)
    {
        await buildAsync(partitioned);
        if (when == When.WhileItIsBuilt)
        {
            // So far it has read a part of the events of one tenant and nothing of the other
            await ExecuteAsync($"update {Live}.mt_event_progression set last_seq_id = 3 where name = 'SwapTrips~copy:All'; delete from {Shadow}.{Trips} where tenant_id = 'blue'");
        }

        if (when is When.AfterTheSwitch or When.AfterGoingBack) (await switchAsync()).Problems.ShouldBeEmpty();
        if (when == When.AfterGoingBack)
        {
            (await _storage.TryUpdateAsync((await recordAsync()) with { State = ProjectionCopyState.Building, Direction = ProjectionCopyDirection.Back }, default)).ShouldBeTrue();
            (await switchAsync()).Problems.ShouldBeEmpty();
        }

        (await tablesWithAsync("red")).ShouldNotBeEmpty();
        var others = await tablesWithAsync("blue");
        await _store.Advanced.DeleteAllTenantDataAsync("red", CancellationToken.None);

        (await tablesWithAsync("red")).ShouldBeEmpty();
        (await tablesWithAsync("blue")).ShouldBe(others);
        (await ListAsync($"select n.nspname || '.' || c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname like '{Live}%' and c.relname like '%_red'")).ShouldBeEmpty();
        (await _storage.CheckAsync("SwapTrips", 0, default)).Problems.ShouldBeEmpty();
    }

    // Every document table in the three schemas, whether Marten still knows it or not, that has a document of the tenant
    private async Task<List<string>> tablesWithAsync(string tenant)
    {
        var tables = await ListAsync($"select n.nspname || '.' || c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname like '{Live}%' and c.relname like 'mt_doc_swap%' and c.relkind in ('r', 'p') order by 1");
        var found = new List<string>();
        foreach (var table in tables)
        {
            if (await ScalarAsync<bool>($"select exists (select 1 from {table} where tenant_id = '{tenant}')")) found.Add(table);
        }

        return found;
    }
}
