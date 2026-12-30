#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Daemon.HighWater;
using Marten;
using Marten.Events.Daemon.HighWater;
using Marten.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Regressions;

/// <summary>
/// #6528: a detector's observation of a stuck tenant belongs to the gap it was made at. It was kept by tenant only,
/// so when something else moved the persisted <c>HighWaterMark:{tenant}</c> row (a second daemon on the same
/// database, as in a blue/green rollout), the next gap inherited the clock and the transaction fence of the one
/// before it. The detector then skipped it on first sight, as "Proven", while the append that was filling it was
/// still open, and every async projection of the tenant missed those events.
/// </summary>
[Collection("guid-partitioned")]
public class Bug_6528_live_tenant_gap_after_the_mark_moved
{
    private readonly GuidPartitionedFixture _fixture;

    public Bug_6528_live_tenant_gap_after_the_mark_moved(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task a_live_gap_is_held_after_another_daemon_skipped_the_gap_below_it()
    {
        var tenant = await tenantAtMarkFiveUnderADeadGapAsync();

        var first = newDetector();
        var second = newDetector();
        (await detectAsync(first, tenant)).CurrentMark.ShouldBe(5);
        (await detectAsync(second, tenant)).CurrentMark.ShouldBe(5);

        await waitOutTheThresholdAsync();

        // The first daemon skips the dead gap and persists the new mark
        var skipped = await detectAsync(first, tenant);
        skipped.CurrentMark.ShouldBe(7);
        skipped.IncludesSkipping.ShouldBeTrue();
        await first.MarkHighWaterForTenantAsync(tenant, 7, CancellationToken.None);

        await assertHoldsTheNextLiveGapAsync(second, tenant);
    }

    [Fact]
    public async Task a_live_gap_is_held_after_an_operator_advanced_the_mark_past_the_gap_below_it()
    {
        var tenant = await tenantAtMarkFiveUnderADeadGapAsync();

        var detector = newDetector();
        (await detectAsync(detector, tenant)).CurrentMark.ShouldBe(5);

        await waitOutTheThresholdAsync();

        var advanced = await newDetector().AdvanceToCommittedCeilingAsync(tenant, 5, CancellationToken.None);
        advanced.Outcome.ShouldBe(HighWaterAdvanceOutcome.Advanced);

        await assertHoldsTheNextLiveGapAsync(detector, tenant);
    }

    // The other half: starting a new clock for a new gap must not cost a dead gap more than the one threshold, however
    // often other daemons write the same mark again in the meantime
    [Fact]
    public async Task a_dead_gap_above_the_moved_mark_is_skipped_after_one_threshold()
    {
        var tenant = await tenantAtMarkFiveUnderADeadGapAsync();

        var first = newDetector();
        var second = newDetector();
        await detectAsync(first, tenant);
        await detectAsync(second, tenant);

        await waitOutTheThresholdAsync();

        (await detectAsync(first, tenant)).CurrentMark.ShouldBe(7);
        await first.MarkHighWaterForTenantAsync(tenant, 7, CancellationToken.None);

        await rollBackAnAppendAsync(tenant, 1); // 8
        await _fixture.AppendNEventsAsync(tenant, 1); // 9

        var observed = await detectAsync(second, tenant);
        observed.CurrentMark.ShouldBe(7, "the first sight of a gap never skips it");

        var threshold = _fixture.Store.Options.Projections.StaleSequenceThreshold;
        while (true)
        {
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
            await first.MarkHighWaterForTenantAsync(tenant, 7, CancellationToken.None);

            var statistics = await detectAsync(second, tenant);
            var age = statistics.Timestamp.Subtract(observed.Timestamp);

            if (age <= threshold)
            {
                statistics.CurrentMark.ShouldBe(7);
                continue;
            }

            // The first poll past the threshold
            statistics.CurrentMark.ShouldBe(9);
            statistics.IncludesSkipping.ShouldBeTrue();
            break;
        }
    }

    // A re-added tenant restarts its sequence at 1, so it can reach the very mark its removed incarnation was stuck
    // at. A daemon that did not poll the tenant in between still holds that observation.
    [Fact]
    public async Task a_live_gap_of_a_re_added_tenant_is_held_at_the_mark_its_removed_incarnation_was_stuck_at()
    {
        var tenant = await tenantAtMarkFiveUnderADeadGapAsync();

        var detector = newDetector();
        (await detectAsync(detector, tenant)).CurrentMark.ShouldBe(5);

        await waitOutTheThresholdAsync();

        await _fixture.Store.Advanced.RemoveMartenManagedTenantsAsync([tenant], CancellationToken.None);
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await _fixture.AppendNEventsAsync(tenant, 5);
        await newDetector().MarkHighWaterForTenantAsync(tenant, 5, CancellationToken.None);

        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 2); // 6 and 7
        await _fixture.AppendNEventsAsync(tenant, 1); // 8

        var held = await detectAsync(detector, tenant);
        held.LastMark.ShouldBe(5);
        held.HighestSequence.ShouldBe(8);
        held.CurrentMark.ShouldBe(5, "an append that is still open can fill the gap above 5");
    }

    // 5 is the persisted mark, 6 belongs to an append that rolled back, 7 is committed
    private async Task<string> tenantAtMarkFiveUnderADeadGapAsync()
    {
        var tenant = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, tenant);

        await _fixture.AppendNEventsAsync(tenant, 5);
        await newDetector().MarkHighWaterForTenantAsync(tenant, 5, CancellationToken.None);
        await rollBackAnAppendAsync(tenant, 1);
        await _fixture.AppendNEventsAsync(tenant, 1);

        return tenant;
    }

    // The mark is at 7 and the detector last saw it at 5
    private async Task assertHoldsTheNextLiveGapAsync(HighWaterDetector detector, string tenant)
    {
        await using (var open = await OpenAppend.StartAsync(_fixture.Store, tenant, 2)) // 8 and 9
        {
            await _fixture.AppendNEventsAsync(tenant, 1); // 10

            var held = await detectAsync(detector, tenant);
            held.LastMark.ShouldBe(7);
            held.HighestSequence.ShouldBe(10);
            held.CurrentMark.ShouldBe(7, "an append that is still open can fill the gap above 7");
            held.IncludesSkipping.ShouldBeFalse();

            // However old the gap gets
            await waitOutTheThresholdAsync();
            (await detectAsync(detector, tenant)).CurrentMark.ShouldBe(7);

            await open.CommitAsync();
        }

        var advanced = await detectAsync(detector, tenant);
        advanced.CurrentMark.ShouldBe(10);
        advanced.IncludesSkipping.ShouldBeFalse();
    }

    private HighWaterDetector newDetector() => new(
        (MartenDatabase)_fixture.Store.Storage.Database, _fixture.Store.Options.EventGraph, NullLogger.Instance);

    private static async Task<HighWaterStatistics> detectAsync(HighWaterDetector detector, string tenant)
    {
        var vector = await detector.DetectForTenantsAsync([tenant], CancellationToken.None);
        vector.TryGetStatistics(tenant, out var statistics).ShouldBeTrue();
        return statistics;
    }

    private Task waitOutTheThresholdAsync()
        => Task.Delay(_fixture.Store.Options.Projections.StaleSequenceThreshold + 500.Milliseconds(),
            TestContext.Current.CancellationToken);

    private async Task rollBackAnAppendAsync(string tenant, int count)
    {
        await using var open = await OpenAppend.StartAsync(_fixture.Store, tenant, count);
    }
}
