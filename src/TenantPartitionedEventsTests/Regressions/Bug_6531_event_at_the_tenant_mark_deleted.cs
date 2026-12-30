#nullable enable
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
/// #6531: the per-tenant gap walk compared the events it could see with each other, starting at the mark. With the
/// event at the mark deleted (stream compaction can do that), nothing stood below the gap right above the mark, so the
/// mark passed it as if it was not there. The store-wide detector had the same hole (#4964).
/// </summary>
[Collection("guid-partitioned")]
public class Bug_6531_event_at_the_tenant_mark_deleted
{
    private readonly GuidPartitionedFixture _fixture;

    public Bug_6531_event_at_the_tenant_mark_deleted(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task a_live_gap_above_the_mark_is_held()
    {
        var tenant = await tenantAtMarkFiveWithoutEventFiveAsync();
        var detector = newDetector();

        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 1); // 6
        await _fixture.AppendNEventsAsync(tenant, 1); // 7

        var held = await detectAsync(detector, tenant);
        held.HighestSequence.ShouldBe(7);
        held.CurrentMark.ShouldBe(5);

        await open.CommitAsync();

        var advanced = await detectAsync(detector, tenant);
        advanced.CurrentMark.ShouldBe(7);
        advanced.IncludesSkipping.ShouldBeFalse();
    }

    [Fact]
    public async Task a_dead_gap_above_the_mark_is_skipped_after_the_threshold()
    {
        var tenant = await tenantAtMarkFiveWithoutEventFiveAsync();
        var detector = newDetector();

        await using (await OpenAppend.StartAsync(_fixture.Store, tenant, 1)) // 6, rolled back
        {
            await _fixture.AppendNEventsAsync(tenant, 1); // 7
        }

        (await detectAsync(detector, tenant)).CurrentMark.ShouldBe(5);

        await Task.Delay(_fixture.Store.Options.Projections.StaleSequenceThreshold + 500.Milliseconds(),
            TestContext.Current.CancellationToken);

        var skipped = await detectAsync(detector, tenant);
        skipped.CurrentMark.ShouldBe(7);
        skipped.IncludesSkipping.ShouldBeTrue();
    }

    private async Task<string> tenantAtMarkFiveWithoutEventFiveAsync()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await _fixture.AppendNEventsAsync(tenant, 5);
        await newDetector().MarkHighWaterForTenantAsync(tenant, 5, CancellationToken.None);

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        (await conn.CreateCommand($"delete from {_fixture.SchemaName}.mt_events where tenant_id = :t and seq_id = 5")
            .With("t", tenant)
            .ExecuteNonQueryAsync()).ShouldBe(1);

        return tenant;
    }

    private HighWaterDetector newDetector() => new(
        (MartenDatabase)_fixture.Store.Storage.Database, _fixture.Store.Options.EventGraph, NullLogger.Instance);

    private static async Task<HighWaterStatistics> detectAsync(HighWaterDetector detector, string tenant)
    {
        var vector = await detector.DetectForTenantsAsync([tenant], CancellationToken.None);
        vector.TryGetStatistics(tenant, out var statistics).ShouldBeTrue();
        return statistics;
    }
}
