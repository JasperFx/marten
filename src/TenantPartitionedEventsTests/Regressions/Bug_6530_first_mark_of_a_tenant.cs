#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Daemon.HighWater;
using Marten;
using Marten.Events.Daemon.HighWater;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.Regressions;

/// <summary>
/// #6530: the first mark of a tenant was its highest committed event, whatever was missing below it, so an append that
/// was still open was skipped without a trace. It now stops below a gap while a transaction that drew from the
/// tenant's own sequence is open. A gap nothing can fill any more holds nothing, however many there are.
/// </summary>
[Collection("guid-partitioned")]
public class Bug_6530_first_mark_of_a_tenant
{
    private readonly GuidPartitionedFixture _fixture;

    public Bug_6530_first_mark_of_a_tenant(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task waits_for_a_first_append_that_is_still_open()
    {
        var tenant = await newTenantAsync();
        var detector = newDetector();

        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 2); // 1 and 2
        await _fixture.AppendNEventsAsync(tenant, 1); // 3

        var held = await pollAsync(detector, tenant);
        held.HighestSequence.ShouldBe(3);
        held.CurrentMark.ShouldBe(0);

        await open.CommitAsync();

        var first = await pollAsync(detector, tenant);
        first.CurrentMark.ShouldBe(3);
        (await persistedMarkAsync(tenant)).ShouldBe(3);
        (await skipsAsync(tenant)).ShouldBeEmpty();
    }

    // The events below the gap are safe to project. The mark is not written yet, so another daemon, or this one after a
    // restart, also decides the first mark for itself instead of taking every old gap above it one threshold at a time.
    [Fact]
    public async Task reports_the_events_below_an_open_append_without_writing_the_mark()
    {
        var tenant = await newTenantAsync();
        var detector = newDetector();

        await _fixture.AppendNEventsAsync(tenant, 5); // 1 to 5
        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 2); // 6 and 7
        await _fixture.AppendNEventsAsync(tenant, 1); // 8

        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(5);
        (await pollAsync(newDetector(), tenant)).CurrentMark.ShouldBe(5);
        (await persistedMarkAsync(tenant)).ShouldBeNull();

        await open.CommitAsync();

        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(8);
        (await persistedMarkAsync(tenant)).ShouldBe(8);
    }

    [Fact]
    public async Task passes_dead_gaps_at_once_and_records_them()
    {
        var tenant = await newTenantAsync();

        for (var i = 0; i < 3; i++)
        {
            await rollBackAnAppendAsync(tenant, 1); // 1, 4 and 7
            await _fixture.AppendNEventsAsync(tenant, 2); // 2 and 3, 5 and 6, 8 and 9
        }

        var first = await pollAsync(newDetector(), tenant);
        first.CurrentMark.ShouldBe(9);
        (await persistedMarkAsync(tenant)).ShouldBe(9);
        (await skipsAsync(tenant)).ShouldBe(["0:9:Proven:1,1,4,4,7,7"]);
    }

    [Fact]
    public async Task is_not_held_by_an_open_append_of_another_tenant()
    {
        var tenant = await newTenantAsync();
        var other = await newTenantAsync();

        await rollBackAnAppendAsync(tenant, 1);
        await _fixture.AppendNEventsAsync(tenant, 1);
        await using var open = await OpenAppend.StartAsync(_fixture.Store, other, 1);

        (await pollAsync(newDetector(), tenant)).CurrentMark.ShouldBe(2);
    }

    // A tenant that always has some append open still gets its first mark: only the transactions that were open at the
    // first sight can hold numbers below what was committed then.
    [Fact]
    public async Task only_waits_for_the_appends_that_were_open_at_the_first_sight()
    {
        var tenant = await newTenantAsync();
        var detector = newDetector();

        await rollBackAnAppendAsync(tenant, 1); // 1
        await using var original = await OpenAppend.StartAsync(_fixture.Store, tenant, 2); // 2 and 3
        await _fixture.AppendNEventsAsync(tenant, 1); // 4
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);

        await using var newer = await OpenAppend.StartAsync(_fixture.Store, tenant, 1); // 5
        await _fixture.AppendNEventsAsync(tenant, 1); // 6
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);

        await original.CommitAsync();

        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(4);
        (await skipsAsync(tenant)).ShouldBe(["0:4:Proven:1,1"]);
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(4);

        await newer.CommitAsync();
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(6);
    }

    [Fact]
    public async Task the_cap_on_live_transactions_applies()
    {
        var tenant = await newTenantAsync();
        var detector = newDetector();

        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 1); // 1
        await _fixture.AppendNEventsAsync(tenant, 1); // 2

        var projections = _fixture.Store.Options.Projections;
        projections.SkipStaleGapsDespiteLiveTransactionsAfter = 1.Seconds();
        try
        {
            (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);
            await Task.Delay(1500.Milliseconds(), TestContext.Current.CancellationToken);
            (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(2);
            (await skipsAsync(tenant)).ShouldBe(["0:2:LiveTransaction:1,1"]);
        }
        finally
        {
            projections.SkipStaleGapsDespiteLiveTransactionsAfter = null;
        }
    }

    [Fact]
    public async Task a_re_added_tenant_does_not_inherit_what_its_removed_incarnation_waited_for()
    {
        var tenant = await newTenantAsync();
        var detector = newDetector();

        await using (await OpenAppend.StartAsync(_fixture.Store, tenant, 2)) // 1 and 2
        {
            await _fixture.AppendNEventsAsync(tenant, 1); // 3
            (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);
        }

        await _fixture.Store.Advanced.RemoveMartenManagedTenantsAsync([tenant], CancellationToken.None);
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 2); // 1 and 2
        await _fixture.AppendNEventsAsync(tenant, 1); // 3

        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(0);

        await open.CommitAsync();
        (await pollAsync(detector, tenant)).CurrentMark.ShouldBe(3);
    }

    private async Task<string> newTenantAsync()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);
        return tenant;
    }

    private HighWaterDetector newDetector() => new(
        (MartenDatabase)_fixture.Store.Storage.Database, _fixture.Store.Options.EventGraph, NullLogger.Instance);

    // One cycle of JasperFx's TenantedHighWaterCoordinator: poll, then persist a mark above zero
    private static async Task<HighWaterStatistics> pollAsync(HighWaterDetector detector, string tenant)
    {
        var vector = await detector.DetectForTenantsAsync([tenant], CancellationToken.None);
        vector.TryGetStatistics(tenant, out var statistics).ShouldBeTrue();
        if (statistics.CurrentMark > 0)
        {
            await detector.MarkHighWaterForTenantAsync(tenant, statistics.CurrentMark, CancellationToken.None);
        }

        return statistics;
    }

    private async Task rollBackAnAppendAsync(string tenant, int count)
    {
        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, count);
    }

    private async Task<long?> persistedMarkAsync(string tenant)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return (long?)await conn.CreateCommand(
                $"select last_seq_id from {_fixture.SchemaName}.mt_event_progression where name = :name")
            .With("name", HighWaterShardIdentity.PerTenant(tenant))
            .ExecuteScalarAsync();
    }

    private async Task<string[]> skipsAsync(string tenant)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var skips = await conn.CreateCommand(
                $"select starting_sequence || ':' || ending_sequence || ':' || reason || ':' || array_to_string(gaps, ',') from {_fixture.SchemaName}.mt_high_water_skips where tenant_id = :tenant order by ending_sequence")
            .With("tenant", tenant)
            .FetchListAsync<string>();
        return skips.ToArray();
    }
}
