using System;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Daemon;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Internals;

/// <summary>
///     #6312: the rows of mt_high_water_skips and mt_high_water_late_events are kept for
///     <c>ProjectionOptions.HighWaterSkipRetention</c>, and then the owner of the database deletes them.
/// </summary>
public class high_water_skip_retention: DaemonContext
{
    public high_water_skip_retention(ITestOutputHelper output): base(output)
    {
        // Its own schema, so no daemon another test left running purges or probes these rows first
        _schemaName = "skip_retention_6312";
    }

    private string Schema => theStore.Events.DatabaseSchemaName;

    private async Task configure(bool lateEventDetection, TimeSpan? retention = null, bool keepEverything = false)
    {
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = lateEventDetection;
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);

            if (keepEverything)
            {
                opts.Projections.HighWaterSkipRetention = null;
            }
            else if (retention != null)
            {
                opts.Projections.HighWaterSkipRetention = retention;
            }
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    private async Task execute(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    private async Task<long> scalar(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return Convert.ToInt64(await conn.CreateCommand(sql).ExecuteScalarAsync() ?? 0L);
    }

    // PostgreSQL reads a decimal point only, whatever the culture of the machine is
    private static string daysAgo(double days) => FormattableString.Invariant($"now() - interval '{days} days'");

    // A skip of the store-global mark over (ending - 10, ending], recorded `recordedDaysAgo` days ago and closed
    // `closedDaysAgo` days ago, or still open
    private Task skip(long ending, double recordedDaysAgo, double? closedDaysAgo)
    {
        var closed = closedDaysAgo == null ? "null" : daysAgo(closedDaysAgo.Value);
        return execute(
            $"insert into {Schema}.{EventProgressionSkippingTable.Name} (ending_sequence, tenant_id, starting_sequence, reason, gaps, timestamp, closed_at) " +
            $"values ({ending}, '', {ending - 10}, 'LiveTransaction', '{{{ending - 5},{ending - 5}}}', {daysAgo(recordedDaysAgo)}, {closed})");
    }

    private Task lateEvent(long sequence, double detectedDaysAgo, string repaired)
    {
        return execute(
            $"insert into {Schema}.{LateEventsTable.Name} (seq_id, tenant_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence, skip_reason, detected_at, repaired_projections) " +
            $"values ({sequence}, '*DEFAULT*', '{Guid.NewGuid()}', 'late_tally_ticked', {sequence - 5}, {sequence + 5}, 'LiveTransaction', {daysAgo(detectedDaysAgo)}, '{repaired}')");
    }

    private Task<long> skipExists(long ending) =>
        scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where ending_sequence = {ending}");

    private Task<long> lateEventExists(long sequence) =>
        scalar($"select count(*) from {Schema}.{LateEventsTable.Name} where seq_id = {sequence}");

    private LateEventRecovery recoveryWithoutDaemon() =>
        new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            NullLogger.Instance).LateEvents;

    [Fact]
    public void the_default_retention_is_seven_days_and_must_be_positive()
    {
        var options = new StoreOptions();
        options.Projections.HighWaterSkipRetention.ShouldBe(7.Days());

        Should.Throw<ArgumentOutOfRangeException>(() => options.Projections.HighWaterSkipRetention = TimeSpan.Zero);
        Should.Throw<ArgumentOutOfRangeException>(() => options.Projections.HighWaterSkipRetention = -1.Days());

        options.Projections.HighWaterSkipRetention = null;
        options.Projections.HighWaterSkipRetention.ShouldBeNull();
    }

    [Fact]
    public async Task with_detection_on_only_skips_closed_past_the_retention_are_deleted()
    {
        await configure(lateEventDetection: true);

        await skip(100, recordedDaysAgo: 10, closedDaysAgo: 9);
        await skip(200, recordedDaysAgo: 3, closedDaysAgo: 2);

        // Never closed while detection is on: the probe and the compaction guard still need it
        await skip(300, recordedDaysAgo: 30, closedDaysAgo: null);

        var purged = await recoveryWithoutDaemon().PurgeAsync(CancellationToken.None);
        purged.Skips.ShouldBe(1);

        (await skipExists(100)).ShouldBe(0);
        (await skipExists(200)).ShouldBe(1);
        (await skipExists(300)).ShouldBe(1);
    }

    [Fact]
    public async Task with_detection_off_skips_recorded_past_the_retention_are_deleted_open_or_closed()
    {
        // Nothing closes a skip or reads an open one with detection off, which is the default
        await configure(lateEventDetection: false);

        await skip(100, recordedDaysAgo: 10, closedDaysAgo: null);
        await skip(200, recordedDaysAgo: 2, closedDaysAgo: null);
        await skip(300, recordedDaysAgo: 10, closedDaysAgo: 9);

        var purged = await recoveryWithoutDaemon().PurgeAsync(CancellationToken.None);
        purged.Skips.ShouldBe(2);

        (await skipExists(100)).ShouldBe(0);
        (await skipExists(200)).ShouldBe(1);
        (await skipExists(300)).ShouldBe(0);
    }

    [Fact]
    public async Task late_events_are_deleted_past_the_retention_once_repaired_and_no_open_skip_covers_them()
    {
        await configure(lateEventDetection: true);

        // Old and repaired by the store's only async single-stream projection
        await lateEvent(1005, detectedDaysAgo: 10, repaired: "{LateTally}");

        // Old, but LateTally has not taken it in yet
        await lateEvent(2005, detectedDaysAgo: 10, repaired: "{}");

        // Repaired, but not old enough
        await lateEvent(3005, detectedDaysAgo: 2, repaired: "{LateTally}");

        // Old and repaired, but an open skip still covers it, so the probe would find and report it again
        await skip(4010, recordedDaysAgo: 0.01, closedDaysAgo: null);
        await lateEvent(4005, detectedDaysAgo: 10, repaired: "{LateTally}");

        var purged = await recoveryWithoutDaemon().PurgeAsync(CancellationToken.None);
        purged.LateEvents.ShouldBe(1);

        (await lateEventExists(1005)).ShouldBe(0);
        (await lateEventExists(2005)).ShouldBe(1);
        (await lateEventExists(3005)).ShouldBe(1);
        (await lateEventExists(4005)).ShouldBe(1);
    }

    [Fact]
    public async Task the_retention_is_configurable_but_never_shorter_than_the_detection_window()
    {
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.LateEventDetectionWindow = 3.Days();
            opts.Projections.HighWaterSkipRetention = 1.Hours();
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        LateEventRecovery.EffectiveRetention(theStore.Events).ShouldBe(3.Days());

        await skip(100, recordedDaysAgo: 10, closedDaysAgo: 4);
        await skip(200, recordedDaysAgo: 3, closedDaysAgo: 2);

        await recoveryWithoutDaemon().PurgeAsync(CancellationToken.None);

        (await skipExists(100)).ShouldBe(0);
        (await skipExists(200)).ShouldBe(1);
    }

    [Fact]
    public async Task a_null_retention_keeps_every_row()
    {
        await configure(lateEventDetection: false, keepEverything: true);

        await skip(100, recordedDaysAgo: 400, closedDaysAgo: 399);
        await lateEvent(1005, detectedDaysAgo: 400, repaired: "{LateTally}");

        var recovery = recoveryWithoutDaemon();
        (await recovery.PurgeAsync(CancellationToken.None)).ShouldBe((0, 0));

        (await skipExists(100)).ShouldBe(1);
        (await lateEventExists(1005)).ShouldBe(1);
    }

    [Fact]
    public async Task a_detector_without_a_daemon_never_purges_from_the_poll()
    {
        await configure(lateEventDetection: false);
        await skip(100, recordedDaysAgo: 10, closedDaysAgo: null);

        var recovery = recoveryWithoutDaemon();
        recovery.PurgeInterval = 10.Milliseconds();

        for (var i = 0; i < 5; i++)
        {
            await recovery.PurgeIfDueAsync(CancellationToken.None);
            await Task.Delay(20);
        }

        recovery.Purges.ShouldBe(0);
        (await skipExists(100)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_node_running_the_lead_shard_purges_on_its_high_water_poll(bool lateEventDetection)
    {
        await configure(lateEventDetection);

        await skip(100, recordedDaysAgo: 10, closedDaysAgo: 9);
        await lateEvent(1005, detectedDaysAgo: 10, repaired: "{LateTally}");

        var database = (MartenDatabase)theStore.Tenancy.Default.Database;
        var daemon = (ProjectionDaemon)database.StartProjectionDaemon(theStore, NullLogger.Instance);
        daemon.LateEvents!.PurgeInterval = 100.Milliseconds();
        await daemon.StartAllAsync();
        try
        {
            var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
            while (await skipExists(100) > 0 || await lateEventExists(1005) > 0)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException("The owner never purged the rows past the retention");
                }

                await Task.Delay(100);
            }

            daemon.LateEvents.IsOwner().ShouldBeTrue();
            daemon.LateEvents.Purges.ShouldBeGreaterThan(0);
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    [Fact]
    public async Task the_first_owner_poll_purges_after_startup_polls_ran_before_any_shard_was_running()
    {
        // #6409: StartAllAsync polls high water before any shard is Running, so IsOwner() is false.
        // Leave PurgeInterval at the default hour: a skipped first purge cannot hide behind a short interval.
        await configure(lateEventDetection: false);
        await skip(100, recordedDaysAgo: 10, closedDaysAgo: null);

        var database = (MartenDatabase)theStore.Tenancy.Default.Database;
        var daemon = (ProjectionDaemon)database.StartProjectionDaemon(theStore, NullLogger.Instance);
        daemon.LateEvents!.PurgeInterval.ShouldBe(1.Hours());

        daemon.LateEvents.IsOwner().ShouldBeFalse();
        await daemon.LateEvents.PurgeIfDueAsync(TestContext.Current.CancellationToken);
        daemon.LateEvents.Purges.ShouldBe(0);
        (await skipExists(100)).ShouldBe(1);

        await daemon.StartAllAsync();
        try
        {
            var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
            while (!daemon.LateEvents.IsOwner() || await skipExists(100) > 0)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException(
                        "The owner never purged the skip past the retention after acquiring the lead shard");
                }

                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            daemon.LateEvents.IsOwner().ShouldBeTrue();
            daemon.LateEvents.Purges.ShouldBeGreaterThan(0);
            (await skipExists(100)).ShouldBe(0);
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    [Fact]
    public async Task purge_runs_as_soon_as_ownership_is_acquired_rather_than_waiting_the_purge_interval()
    {
        // #6409: a poll while this node is not yet the owner must not consume the first owner slot.
        await configure(lateEventDetection: false);
        await skip(100, recordedDaysAgo: 10, closedDaysAgo: null);

        var database = (MartenDatabase)theStore.Tenancy.Default.Database;
        var daemon = (ProjectionDaemon)database.StartProjectionDaemon(theStore, NullLogger.Instance);
        daemon.LateEvents!.PurgeInterval = 1.Hours();

        await daemon.LateEvents.PurgeIfDueAsync(TestContext.Current.CancellationToken);
        daemon.LateEvents.IsOwner().ShouldBeFalse();
        daemon.LateEvents.Purges.ShouldBe(0);

        await daemon.StartAgentAsync("LateTally:All", TestContext.Current.CancellationToken);
        try
        {
            var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
            while (!daemon.LateEvents.IsOwner())
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException("The lead shard never reached Running");
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            await daemon.LateEvents.PurgeIfDueAsync(TestContext.Current.CancellationToken);

            daemon.LateEvents.Purges.ShouldBe(1);
            (await skipExists(100)).ShouldBe(0);
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }
}
