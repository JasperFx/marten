using System;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using Marten;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Internals;

// #6114 follow-up: does ArchiveStream hide an event from late event recovery while an open skip still covers it?
public class late_event_recovery_and_archived_streams: DaemonContext
{
    public late_event_recovery_and_archived_streams(ITestOutputHelper output): base(output)
    {
        _schemaName = "late_archive_6114";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_archived_stream_inside_an_open_skip_is_still_recorded_as_late(bool partitioned)
    {
        StoreOptions(opts =>
        {
            opts.Events.UseArchivedStreamPartitioning = partitioned;
            opts.Events.EnableAdvancedAsyncTracking = true;
            opts.Projections.EnableLateEventDetection = true;
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var streamId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new LateTallyStarted(), new LateTallyTicked(1), new LateTallyTicked(2));
            await session.SaveChangesAsync();
        }

        var schema = theStore.Events.DatabaseSchemaName;
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"insert into {schema}.mt_high_water_skips (ending_sequence, tenant_id, starting_sequence, reason, gaps, timestamp) " +
                "values (10, '', 0, 'LiveTransaction', array[1,3]::bigint[], now())", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.ArchiveStream(streamId);
            await session.SaveChangesAsync();
        }

        var detector = new HighWaterDetector((MartenDatabase)theStore.Tenancy.Default.Database, theStore.Events,
            NullLogger.Instance);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        await using var check = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await check.OpenAsync();
        await using var count = new NpgsqlCommand($"select count(*) from {schema}.{LateEventsTable.Name}", check);
        ((long)(await count.ExecuteScalarAsync())!).ShouldBe(3);
    }
}
