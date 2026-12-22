using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Daemon;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Schema;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Internals;

/// <summary>
///     #6007: an event that commits inside a sequence range the high water mark already skipped is found, recorded,
///     reported, and folded into the async single-stream projections that handle it.
/// </summary>
public class late_events_in_skipped_ranges: DaemonContext
{
    private readonly ITestOutputHelper _output;

    public late_events_in_skipped_ranges(ITestOutputHelper output): base(output)
    {
        _output = output;

        // Its own schema, so no daemon another test left running on "daemon" probes these ranges first
        _schemaName = "late_events_6007";
    }

    private string Schema => theStore.Events.DatabaseSchemaName;

    [Fact]
    public async Task an_event_committed_after_a_capped_skip_is_recorded_reported_and_folded_into_its_stream_exactly_once()
    {
        StoreOptions(opts =>
        {
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
            opts.Projections.SkipStaleGapsDespiteLiveTransactionsAfter = 1.Seconds();
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.LateEventProbeInterval = 100.Milliseconds();
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new LateTallyStarted(), new LateTallyTicked(1), new LateTallyTicked(2));
            await session.SaveChangesAsync();
        }

        var daemon = ((MartenDatabase)theStore.Tenancy.Default.Database).StartProjectionDaemon(theStore, logger);
        await daemon.StartAllAsync();
        try
        {
            await theStore.Storage.Database.WaitForNonStaleProjectionDataAsync(30.Seconds());

            // A slow append to the same stream: it draws sequence 4 and stays open
            var (conn, tx, lateSequence) = await startOutstandingAppend(streamId, new LateTallyTicked(3));
            try
            {
                lateSequence.ShouldBe(4);

                // Committed above it, so the mark is held under the open append until the cap runs out
                await using (var session = theStore.LightweightSession())
                {
                    session.Events.StartStream(Guid.NewGuid(), new LateTallyStarted(), new LateTallyTicked(10));
                    await session.SaveChangesAsync();
                }

                await waitFor(async () => await highWaterMark() >= 6, 20.Seconds(),
                    "the high water mark never skipped past the open append");

                await waitFor(async () => await shardProgress("LateTally:All") >= 6, 20.Seconds(),
                    "the projection shard never got past the skipped range");

                // The skip is recorded with the sequence number that was still missing
                (await scalarString(
                        $"select reason from {Schema}.{EventProgressionSkippingTable.Name} where tenant_id = '' and ending_sequence = 6"))
                    .ShouldBe(nameof(HighWaterSkipReason.LiveTransaction));
                (await scalarString(
                        $"select array_to_string(gaps, ',') from {Schema}.{EventProgressionSkippingTable.Name} where ending_sequence = 6"))
                    .ShouldBe("4,4");

                await tx.CommitAsync();
            }
            finally
            {
                await conn.DisposeAsync();
            }

            // Recorded in the ledger
            await waitFor(async () => await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}") == 1,
                15.Seconds(), "the late event was never recorded");

            await using (var conn2 = await openConnection())
            {
                await using var reader = await conn2
                    .CreateCommand(
                        $"select seq_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence, skip_reason from {Schema}.{LateEventsTable.Name}")
                    .ExecuteReaderAsync();
                (await reader.ReadAsync()).ShouldBeTrue();
                reader.GetInt64(0).ShouldBe(lateSequence);
                reader.GetString(1).ShouldBe(streamId.ToString());
                reader.GetString(2).ShouldBe(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
                reader.GetInt64(3).ShouldBe(3);
                reader.GetInt64(4).ShouldBe(6);
                reader.GetString(5).ShouldBe(nameof(HighWaterSkipReason.LiveTransaction));
            }

            // Folded into the stream's document, exactly once
            await waitFor(async () =>
            {
                await using var query = theStore.QuerySession();
                var tally = await query.LoadAsync<LateTally>(streamId);
                return tally?.Numbers.Count == 3;
            }, 15.Seconds(), "the late event never reached the single stream projection");

            await waitFor(
                async () => await scalar(
                    $"select count(*) from {Schema}.{LateEventsTable.Name} where repaired_projections @> '{{LateTally}}'") == 1,
                15.Seconds(), "the repair was never recorded as done");

            // A few more probes must not fold it in again
            await Task.Delay(500);
            await using (var query = theStore.QuerySession())
            {
                var tally = await query.LoadAsync<LateTally>(streamId);
                tally.ShouldNotBeNull();
                tally.Numbers.ShouldBe([1, 2, 3]);
            }

            // Reported once
            metrics.Recorded.ShouldBe([nameof(HighWaterSkipReason.LiveTransaction)]);
            logger.Messages.Count(x =>
                    x.Level == LogLevel.Warning && x.Message.Contains($"Event {lateSequence} ")
                                                && x.Message.Contains("committed inside the sequence range (3, 6]"))
                .ShouldBe(1);
            logger.Messages.ShouldNotContain(x => x.Level == LogLevel.Error && x.Message.Contains("bug"));
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    [Fact]
    public async Task an_event_filling_a_range_skipped_by_proof_is_logged_as_a_detector_bug()
    {
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = await skipADeadGapByProof(logger);

        // Nothing could have filled sequence 4, so this is the detector's mistake to report
        await insertCommittedEvent(4, streamId, new LateTallyTicked(3));

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            logger);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalarString($"select skip_reason from {Schema}.{LateEventsTable.Name} where seq_id = 4"))
            .ShouldBe(nameof(HighWaterSkipReason.Proven));
        logger.Messages.Count(x => x.Level == LogLevel.Error && x.Message.Contains("Event 4 ")
                                                             && x.Message.Contains("bug in Marten's high water detection"))
            .ShouldBe(1);
        metrics.Recorded.ShouldBe([nameof(HighWaterSkipReason.Proven)]);

        // Found once, whoever probes again
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        metrics.Recorded.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_skipped_range_that_stays_empty_past_the_window_is_closed_and_not_checked_again()
    {
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
            opts.Projections.LateEventDetectionWindow = 300.Milliseconds();
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = await skipADeadGapByProof(logger);
        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            logger);

        // Still inside the window: checked, nothing there, stays open
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
            .ShouldBe(1);

        await Task.Delay(500);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
            .ShouldBe(0);

        await insertCommittedEvent(4, streamId, new LateTallyTicked(3));
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(0);
        metrics.Recorded.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_event_committed_after_a_manual_advance_is_recorded()
    {
        StoreOptions(opts => opts.Projections.EnableLateEventDetection = true);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new LateTallyStarted(), new LateTallyTicked(1), new LateTallyTicked(2));
            await session.SaveChangesAsync();
        }

        await execute($"select {Schema}.mt_mark_event_progression('HighWaterMark', 3)");

        var (conn, tx, lateSequence) = await startOutstandingAppend(streamId, new LateTallyTicked(3));
        try
        {
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(Guid.NewGuid(), new LateTallyStarted());
                await session.SaveChangesAsync();
            }

            await theStore.Advanced.AdvanceHighWaterMarkToLatestAsync(CancellationToken.None);
            await tx.CommitAsync();
        }
        finally
        {
            await conn.DisposeAsync();
        }

        (await scalarString(
                $"select reason || ':' || array_to_string(gaps, ',') from {Schema}.{EventProgressionSkippingTable.Name} where ending_sequence = 5"))
            .ShouldBe($"{nameof(HighWaterSkipReason.Manual)}:4,4");

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            logger);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalarString($"select skip_reason from {Schema}.{LateEventsTable.Name} where seq_id = {lateSequence}"))
            .ShouldBe(nameof(HighWaterSkipReason.Manual));
        metrics.Recorded.ShouldBe([nameof(HighWaterSkipReason.Manual)]);
    }

    [Fact]
    public async Task nothing_is_recorded_when_no_range_was_skipped()
    {
        StoreOptions(opts => opts.Projections.EnableLateEventDetection = true);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new LateTallyStarted(), new LateTallyTicked(1));
            await session.SaveChangesAsync();
        }

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            new CapturingLogger(_output));
        (await detector.Detect(CancellationToken.None)).CurrentMark.ShouldBe(2);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(0);
        metrics.Recorded.ShouldBeEmpty();
    }

    [Fact]
    public async Task skips_without_gaps_never_make_the_probe_read_mt_events()
    {
        // #6259: skips recorded before 10.0 have no gaps. They give the probe nothing to look at, but it joined them
        // against mt_events anyway. With the events of many tenants and no statistics on the skip columns 10.0
        // added, the planner put a seq scan of mt_events on the outside of that join: on a large table the probe
        // never finished, so the gap-less skips were never closed and every probe started over
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Projections.EnableLateEventDetection = true;
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await appendEventsOfManyTenants();

        await recordSkipsFromBefore10(2, 1000);

        (await mtEventsNodesExecutedBy(LateEventRecovery.RecordLateEventsSql(theStore.Events))).ShouldBeEmpty();

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            new CapturingLogger(_output));
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
            .ShouldBe(0);
        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(0);
    }

    [Fact]
    public async Task the_probe_reads_mt_events_only_through_the_recorded_gaps()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var logger = new CapturingLogger(_output);
        var streamId = await skipADeadGapByProof(logger);

        await appendEventsOfManyTenants();

        await recordSkipsFromBefore10(10000, 11000);

        await insertCommittedEvent(4, streamId, new LateTallyTicked(3));

        // #6306: what matters is that mt_events is read one gap at a time, not the node type. A seq scan of a small
        // table can be the right plan, and an index scan without a bound on seq_id reads the whole index. So no hash
        // or merge join may sit over mt_events, and every read of it is either bounded by the gap or reads no more
        // than the one event in it
        var nodes = await mtEventsNodesExecutedBy(LateEventRecovery.RecordLateEventsSql(theStore.Events));
        nodes.ShouldNotBeEmpty();
        assertReadOneGapAtATime(nodes, gapEvents: 1);

        // The plan above was rolled back, so the probe still finds the event
        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            logger);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalarString($"select skip_reason from {Schema}.{LateEventsTable.Name} where seq_id = 4"))
            .ShouldBe(nameof(HighWaterSkipReason.Proven));
    }

    [Fact]
    public async Task late_event_detection_is_off_by_default_and_skips_are_still_recorded()
    {
        // #6309: no EnableLateEventDetection here
        StoreOptions(opts =>
        {
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
            opts.Projections.LateEventProbeInterval = 100.Milliseconds();
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        theStore.Options.Projections.EnableLateEventDetection.ShouldBeFalse();
        theStore.Events.EnableAdvancedAsyncTracking.ShouldBeTrue();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        // The skip is recorded, gaps and all, with detection off
        var streamId = await skipADeadGapByProof(logger);
        await insertCommittedEvent(4, streamId, new LateTallyTicked(3));

        var daemon = (ProjectionDaemon)((MartenDatabase)theStore.Tenancy.Default.Database)
            .StartProjectionDaemon(theStore, logger);
        await daemon.StartAllAsync();
        try
        {
            await waitFor(async () => await shardProgress("LateTally:All") >= 6, 20.Seconds(),
                "the projection shard never caught up");

            // Many polls and probe intervals
            await Task.Delay(2.Seconds());

            daemon.LateEvents.ShouldNotBeNull();
            daemon.LateEvents.OwnerProbes.ShouldBe(0);
            daemon.LateEvents.RepairOnlyProbes.ShouldBe(0);
            daemon.LateEvents.NextProbeAt.ShouldBeNull();

            (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(0);
            (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
                .ShouldBe(1);
            metrics.Recorded.ShouldBeEmpty();
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    [Fact]
    public async Task with_no_open_skip_holding_gaps_recording_reads_neither_the_skips_nor_mt_events()
    {
        // #6309: the pre-check in front of the recording statement
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Projections.EnableLateEventDetection = true;
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await appendEventsOfManyTenants();

        // Gap-less open skips, and a closed skip whose gap holds an event
        await recordSkipsFromBefore10(2, 1000);
        await execute($@"insert into {Schema}.{EventProgressionSkippingTable.Name}
(ending_sequence, tenant_id, starting_sequence, reason, gaps, closed_at) values (2000, '', 1, 'Proven', '{{2,3}}', now())");

        var plan = await planOf(LateEventRecovery.RecordLateEventsSql(theStore.Events));

        // The pre-check itself ran
        plan.ShouldContain(x => x.Relation == EventProgressionSkippingTable.Name && x.Loops > 0);

        // The expansion of the skips into gaps never did, and neither did any read of mt_events
        var expansion = plan.Where(x => x.Subplans.Contains("CTE s")).ToList();
        expansion.ShouldNotBeEmpty();
        expansion.ShouldAllBe(x => x.Loops == 0);
        plan.ShouldNotContain(x => x.Relation != null && x.Relation.StartsWith("mt_events") && x.Loops > 0);

        // Nothing to record, and the gap-less skips are closed by the rest of the probe
        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            new CapturingLogger(_output));
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(0);
        (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
            .ShouldBe(0);
    }

    [Fact]
    public async Task the_probe_runs_without_jit_compilation()
    {
        // #6408: the planner estimates the recording statement far past jit_above_cost however little it reads, so
        // PostgreSQL JIT-compiled it on every probe: ~150 ms of compilation for under a millisecond of work. Make
        // every statement worth compiling here, and check the probe's own settings switch that off.
        StoreOptions(opts => opts.Projections.EnableLateEventDetection = true);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new LateTallyStarted(), new LateTallyTicked(1));
            await session.SaveChangesAsync();
        }

        await execute($@"insert into {Schema}.{EventProgressionSkippingTable.Name}
(ending_sequence, tenant_id, starting_sequence, reason, gaps) values (20, '', 5, 'Stale', '{{10,10}}')");

        var record = LateEventRecovery.RecordLateEventsSql(theStore.Events);

        // What the probe compiled before: the same statement with no settings of its own
        (await jitFunctionsCompiledBy(record, settings: null)).ShouldBeGreaterThan(0);

        // The probe's own settings
        (await jitFunctionsCompiledBy(record, LateEventRecovery.ProbeSettingsSql)).ShouldBe(0);

        // And the probe still runs and closes nothing it should keep open
        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            new CapturingLogger(_output));
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalar($"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null"))
            .ShouldBe(1);
    }

    // How many functions PostgreSQL JIT-compiled for the statement, on a connection where everything is worth it
    private async Task<long> jitFunctionsCompiledBy(string sql, string? settings)
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            Options = "-c jit=on -c jit_above_cost=0"
        };

        await using var conn = new NpgsqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        if (settings != null)
        {
            var set = conn.CreateCommand(settings);
            set.Transaction = tx;
            await set.ExecuteNonQueryAsync();
        }

        var cmd = conn.CreateCommand($"explain (analyze, format json) {sql}");
        cmd.Transaction = tx;
        var json = (string)(await cmd.ExecuteScalarAsync())!;
        await tx.RollbackAsync();

        _output.WriteLine(json);

        using var plan = System.Text.Json.JsonDocument.Parse(json);
        return plan.RootElement[0].TryGetProperty("JIT", out var jit)
            ? jit.GetProperty("Functions").GetInt64()
            : 0;
    }

    [Fact]
    public async Task with_no_open_skip_holding_gaps_the_probe_still_closes_skips_and_hands_out_repairs()
    {
        // #6309: the pre-check gates only the recording statement. Closing skips and reading the repairs owed must
        // keep running, or skips stay open and repairs stall.
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
            opts.Projections.LateEventProbeInterval = 100.Milliseconds();
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = await skipADeadGapByProof(logger);

        // The skip that had a gap was already checked and closed by an earlier probe. What is left open has no gaps.
        await execute($"update {Schema}.{EventProgressionSkippingTable.Name} set closed_at = now()");
        await recordSkipsFromBefore10(100, 101);

        var daemon = (ProjectionDaemon)((MartenDatabase)theStore.Tenancy.Default.Database)
            .StartProjectionDaemon(theStore, logger);
        await daemon.StartAllAsync();
        try
        {
            await waitFor(async () => await shardProgress("LateTally:All") >= 6, 20.Seconds(),
                "the projection shard never caught up");

            // An event that an earlier probe recorded, which the projection has not taken in yet
            await insertCommittedEvent(4, streamId, new LateTallyTicked(3));
            await execute($@"insert into {Schema}.{LateEventsTable.Name}
(seq_id, tenant_id, stream_id, event_type, skip_starting_sequence, skip_ending_sequence, skip_reason)
values (4, '*DEFAULT*', '{streamId}', '{theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName}', 3, 6, 'Proven')");

            await waitFor(async () => await scalar(
                    $"select count(*) from {Schema}.{EventProgressionSkippingTable.Name} where closed_at is null") == 0,
                15.Seconds(), "the gap-less skips were never closed");

            await waitFor(
                async () => await scalar(
                    $"select count(*) from {Schema}.{LateEventsTable.Name} where repaired_projections @> '{{LateTally}}'") == 1,
                15.Seconds(), "the repair was never handed out");

            await using (var query = theStore.QuerySession())
            {
                var tally = await query.LoadAsync<LateTally>(streamId);
                tally.ShouldNotBeNull();
                tally.Numbers.ShouldBe([1, 2, 3]);
            }

            daemon.LateEvents!.OwnerProbes.ShouldBeGreaterThan(0);
            metrics.Recorded.ShouldBeEmpty();
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    [Fact]
    public async Task only_the_node_running_the_lead_shard_records_late_events()
    {
        // #6309: two daemons on one database, as two HotCold nodes holding the locks of different shards. LateTally:All
        // sorts before ZzLateOther:All, so the daemon running it owns late event detection for the database.
        StoreOptions(opts =>
        {
            opts.Projections.EnableLateEventDetection = true;
            opts.Projections.StaleSequenceThreshold = 250.Milliseconds();
            opts.Projections.LateEventProbeInterval = 100.Milliseconds();
            opts.Projections.Add(new LateTallyProjection(), ProjectionLifecycle.Async);
            opts.Projections.Add(new LateOtherProjection(), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        LateEventRecovery.LeadShard(theStore.Events)!.Identity.ShouldBe("LateTally:All");

        using var metrics = new LateEventMetrics(theStore.Events.EventMappingFor<LateTallyTicked>().EventTypeName);
        var logger = new CapturingLogger(_output);

        var streamId = await skipADeadGapByProof(logger);

        var database = (MartenDatabase)theStore.Tenancy.Default.Database;
        var owner = (ProjectionDaemon)database.StartProjectionDaemon(theStore, logger);
        var other = (ProjectionDaemon)database.StartProjectionDaemon(theStore, logger);
        await owner.StartAgentAsync("LateTally:All", CancellationToken.None);
        await other.StartAgentAsync("ZzLateOther:All", CancellationToken.None);
        try
        {
            await insertCommittedEvent(4, streamId, new LateTallyTicked(3));

            await waitFor(async () => await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}") == 1,
                15.Seconds(), "the late event was never recorded");

            // Both nodes have had their turns
            await waitFor(() => Task.FromResult(owner.LateEvents!.OwnerProbes > 1 && other.LateEvents!.RepairOnlyProbes > 1),
                15.Seconds(), "the probes never came round");

            other.LateEvents!.OwnerProbes.ShouldBe(0);
            other.LateEvents.IsOwner().ShouldBeFalse();
            owner.LateEvents!.RepairOnlyProbes.ShouldBe(0);
            owner.LateEvents.IsOwner().ShouldBeTrue();

            (await other.LateEvents.ProbeAsNodeAsync(CancellationToken.None)).ShouldBe(LateEventProbeRole.RepairsOnly);
            (await owner.LateEvents.ProbeAsNodeAsync(CancellationToken.None)).ShouldBe(LateEventProbeRole.Owner);

            metrics.Recorded.ShouldBe([nameof(HighWaterSkipReason.Proven)]);
        }
        finally
        {
            await owner.StopAllAsync();
            await other.StopAllAsync();
            owner.Dispose();
            other.Dispose();
        }
    }

    [Fact]
    public void each_database_probes_at_its_own_place_in_the_interval()
    {
        // #6309: 200 tenant databases owned by one node must not all probe on the same poll
        var interval = 10.Seconds();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, 123, TimeSpan.Zero);

        var next = Enumerable.Range(1, 200)
            .Select(i => LateEventRecovery.NextProbeAfter(now, interval, $"tenant{i}:public"))
            .ToList();

        next.ShouldAllBe(x => x > now && x <= now + interval);
        next.Distinct().Count().ShouldBeGreaterThan(195);

        // Every tenth of the interval gets some of them, and none gets more than twice its share
        var tenths = next.GroupBy(x => (int)((x - now).Ticks * 10 / interval.Ticks)).ToList();
        tenths.Count.ShouldBe(10);
        tenths.ShouldAllBe(x => x.Count() <= 40);

        // A database keeps its place: from anywhere before its slot it is due at that slot, and from the slot on at
        // the next one, exactly one interval later
        for (var i = 1; i <= 20; i++)
        {
            var key = $"tenant{i}:public";
            var slot = next[i - 1];
            LateEventRecovery.NextProbeAfter(slot - 1.Milliseconds(), interval, key).ShouldBe(slot);
            LateEventRecovery.NextProbeAfter(slot, interval, key).ShouldBe(slot + interval);
        }
    }

    [Fact]
    public async Task open_skips_are_found_through_a_partial_index()
    {
        // #6309: closed skips are never deleted, so the probe and the compaction guard must not scan the history
        StoreOptions(opts => opts.Projections.EnableLateEventDetection = true);
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent));

        (await scalarString($@"select indexdef from pg_indexes
where schemaname = '{Schema}' and indexname = '{EventProgressionSkippingTable.OpenSkipsIndex}'"))
            .ShouldContain("WHERE (closed_at IS NULL)");

        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    #region helpers

    // Stream with events 1..3, mark at 3, sequence 4 burned by a rolled-back append, 5..6 committed, and a
    // detector that skips (3, 6] because nothing alive could fill 4
    private async Task<Guid> skipADeadGapByProof(ILogger logger)
    {
        var streamId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new LateTallyStarted(), new LateTallyTicked(1), new LateTallyTicked(2));
            await session.SaveChangesAsync();
        }

        await execute($"select {Schema}.mt_mark_event_progression('HighWaterMark', 3)");

        var (conn, tx, seq) = await startOutstandingAppend(streamId, new LateTallyTicked(3));
        try
        {
            seq.ShouldBe(4);
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(Guid.NewGuid(), new LateTallyStarted(), new LateTallyTicked(10));
                await session.SaveChangesAsync();
            }

            await tx.RollbackAsync();
        }
        finally
        {
            await conn.DisposeAsync();
        }

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            logger);
        (await detector.DetectInSafeZone(CancellationToken.None)).CurrentMark.ShouldBe(3);
        await Task.Delay(400);
        var skipped = await detector.DetectInSafeZone(CancellationToken.None);
        skipped.CurrentMark.ShouldBe(6);
        skipped.IncludesSkipping.ShouldBeTrue();

        (await scalarString(
                $"select reason || ':' || array_to_string(gaps, ',') from {Schema}.{EventProgressionSkippingTable.Name} where ending_sequence = 6"))
            .ShouldBe($"{nameof(HighWaterSkipReason.Proven)}:4,4");

        return streamId;
    }

    // 2,000 events over 500 tenants of a conjoined store, so mt_events.tenant_id has as many distinct values as
    // a real multi-tenant store and the planner takes the probe's tenant match for a selective join
    private async Task appendEventsOfManyTenants()
    {
        await using var session = theStore.LightweightSession();
        for (var tenant = 0; tenant < 500; tenant++)
        {
            session.ForTenant($"tenant{tenant}").Events.StartStream(Guid.NewGuid(), new LateTallyStarted(),
                new LateTallyTicked(1), new LateTallyTicked(2), new LateTallyTicked(3));
        }

        await session.SaveChangesAsync();
    }

    // Skips of (n - 1, n] the way 9.x recorded them, without reason or gaps, and the statistics a database
    // upgraded from 9.x has: the table was analyzed before 10.0 added tenant_id, reason, gaps and closed_at, and nothing writes to it
    // afterwards, so autovacuum never analyzes it again and the planner falls back to its default estimates for
    // those columns
    private async Task recordSkipsFromBefore10(long from, long to)
    {
        var skips = $"{Schema}.{EventProgressionSkippingTable.Name}";
        await execute($@"
alter table {skips} set (autovacuum_enabled = off);
insert into {skips} (ending_sequence, starting_sequence, timestamp)
select n, n - 1, now() - interval '30 days' from generate_series({from}, {to}) as n;
analyze {skips} (ending_sequence, starting_sequence, timestamp);
analyze {Schema}.mt_events;");
    }

    // One node of an EXPLAIN (ANALYZE, FORMAT JSON) plan, with the node types and subplan names above it
    internal sealed record PlanNode(string NodeType, string? Relation, double Loops, double Rows, string? IndexCond,
        string? Filter, IReadOnlyList<string> Ancestors, IReadOnlyList<string> Subplans);

    // Every node of the plan of the statement, from an EXPLAIN ANALYZE in a transaction that is rolled back
    private async Task<IReadOnlyList<PlanNode>> planOf(string sql)
    {
        await using var conn = await openConnection();
        await using var tx = await conn.BeginTransactionAsync();
        var cmd = conn.CreateCommand($"explain (analyze, format json) {sql}");
        cmd.Transaction = tx;
        var json = (string)(await cmd.ExecuteScalarAsync())!;
        await tx.RollbackAsync();

        _output.WriteLine(json);

        var nodes = new List<PlanNode>();
        using var plan = System.Text.Json.JsonDocument.Parse(json);
        void walk(System.Text.Json.JsonElement node, List<string> ancestors, List<string> subplans)
        {
            string? text(string name) => node.TryGetProperty(name, out var value) ? value.GetString() : null;

            var subplan = text("Subplan Name");
            var mySubplans = subplan == null ? subplans : [..subplans, subplan];

            var type = node.GetProperty("Node Type").GetString()!;
            nodes.Add(new PlanNode(type, text("Relation Name"), node.GetProperty("Actual Loops").GetDouble(),
                node.GetProperty("Actual Rows").GetDouble(), text("Index Cond"), text("Filter"), ancestors.ToList(),
                mySubplans.ToList()));

            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray()) walk(child, [..ancestors, type], mySubplans);
            }
        }

        walk(plan.RootElement[0].GetProperty("Plan"), [], []);
        return nodes;
    }

    // The plan nodes over mt_events (or its partitions) that ran at least once
    private async Task<IReadOnlyList<PlanNode>> mtEventsNodesExecutedBy(string sql)
        => (await planOf(sql)).Where(x => x.Relation != null && x.Relation.StartsWith("mt_events") && x.Loops > 0)
            .ToList();

    // #6306: mt_events read one gap at a time
    private static void assertReadOneGapAtATime(IReadOnlyList<PlanNode> nodes, int gapEvents)
    {
        foreach (var node in nodes)
        {
            node.Ancestors.ShouldNotContain("Hash Join", $"{node.NodeType} on {node.Relation} sits under a hash join");
            node.Ancestors.ShouldNotContain("Merge Join", $"{node.NodeType} on {node.Relation} sits under a merge join");

            var bounded = (node.IndexCond ?? "").Contains("first_missing") || (node.Filter ?? "").Contains("first_missing");
            (bounded || node.Rows * node.Loops <= gapEvents).ShouldBeTrue(
                $"{node.NodeType} on {node.Relation} read {node.Rows * node.Loops} rows without a bound on the gap");
        }
    }

    private async Task<NpgsqlConnection> openConnection()
    {
        var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task<long> scalar(string sql)
    {
        await using var conn = await openConnection();
        var raw = await conn.CreateCommand(sql).ExecuteScalarAsync();
        return raw is long l ? l : Convert.ToInt64(raw ?? 0L);
    }

    private async Task<string> scalarString(string sql)
    {
        await using var conn = await openConnection();
        return (string)(await conn.CreateCommand(sql).ExecuteScalarAsync())!;
    }

    private async Task execute(string sql)
    {
        await using var conn = await openConnection();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    private Task<long> highWaterMark()
        => scalar($"select coalesce(max(last_seq_id), 0) from {Schema}.mt_event_progression where name = 'HighWaterMark'");

    private Task<long> shardProgress(string shard)
        => scalar($"select coalesce(max(last_seq_id), 0) from {Schema}.mt_event_progression where name = '{shard}'");

    private string insertEventSql(long seq, Guid streamId, object @event)
    {
        var mapping = theStore.Events.EventMappingFor(@event.GetType());
        var json = theStore.Options.Serializer().ToJson(@event).Replace("'", "''");

        return $@"
insert into {Schema}.mt_events(seq_id, id, stream_id, version, data, type, timestamp, tenant_id, mt_dotnet_type, is_archived)
select {seq}, gen_random_uuid(), '{streamId}', (select max(version) + 1 from {Schema}.mt_events where stream_id = '{streamId}'),
       '{json}'::jsonb, '{mapping.EventTypeName}', now(), '*DEFAULT*', '{mapping.DotNetTypeName}', false";
    }

    // A slow append to an existing stream: draws the next sequence number and writes its event without committing
    private async Task<(NpgsqlConnection conn, NpgsqlTransaction tx, long seq)> startOutstandingAppend(Guid streamId,
        object @event)
    {
        var conn = await openConnection();
        var tx = await conn.BeginTransactionAsync();
        var seq = (long)(await conn.CreateCommand($"select nextval('{Schema}.mt_events_sequence')")
            .ExecuteScalarAsync())!;
        await conn.CreateCommand(insertEventSql(seq, streamId, @event)).ExecuteNonQueryAsync();
        return (conn, tx, seq);
    }

    private Task insertCommittedEvent(long seq, Guid streamId, object @event) =>
        execute(insertEventSql(seq, streamId, @event));

    private static async Task waitFor(Func<Task<bool>> condition, TimeSpan timeout, string failure)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }

        throw new ShouldAssertException(failure);
    }

    // Listens to the marten.daemon.late_events counter for this test's event type only
    private sealed class LateEventMetrics: IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly object _gate = new();
        private readonly List<string> _recorded = new();
        private readonly string _eventType;

        public LateEventMetrics(string eventType)
        {
            _eventType = eventType;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == OpenTelemetryOptions.LateEventsMetricName) listener.EnableMeasurementEvents(instrument);
            };

            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? eventType = null;
                string? reason = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "event.type") eventType = tag.Value as string;
                    if (tag.Key == OpenTelemetryOptions.SkipReasonTag) reason = tag.Value as string;
                }

                if (eventType != _eventType) return;

                lock (_gate)
                {
                    for (var i = 0; i < value; i++) _recorded.Add(reason!);
                }
            });

            _listener.Start();
        }

        public IReadOnlyList<string> Recorded
        {
            get
            {
                lock (_gate)
                {
                    return _recorded.ToList();
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class CapturingLogger: ILogger
    {
        private readonly ITestOutputHelper _output;
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _messages = new();

        public CapturingLogger(ITestOutputHelper output) => _output = output;

        public IReadOnlyList<(LogLevel Level, string Message)> Messages
        {
            get
            {
                lock (_gate)
                {
                    return _messages.ToList();
                }
            }
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate)
            {
                _messages.Add((logLevel, message));
            }

            try
            {
                _output.WriteLine($"{logLevel}: {message}{(exception == null ? "" : " " + exception)}");
            }
            catch (InvalidOperationException)
            {
                // The test is over
            }
        }

        private sealed class NullScope: IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    #endregion
}

public record LateTallyStarted;

public record LateTallyTicked(int Number);

public class LateTally
{
    public Guid Id { get; set; }
    public List<int> Numbers { get; set; } = new();
}

public class LateTallyProjection: SingleStreamProjection<LateTally, Guid>
{
    public LateTallyProjection()
    {
        Name = "LateTally";
    }

    public LateTally Create(LateTallyStarted _) => new();

    public void Apply(LateTallyTicked e, LateTally tally) => tally.Numbers.Add(e.Number);
}

public record LateOtherHappened;

public class LateOther
{
    public Guid Id { get; set; }
}

// Sorts after LateTally, so it is never the lead shard
public class LateOtherProjection: SingleStreamProjection<LateOther, Guid>
{
    public LateOtherProjection()
    {
        Name = "ZzLateOther";
    }

    public LateOther Create(LateOtherHappened _) => new();
}
