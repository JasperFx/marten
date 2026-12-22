using System;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Aggregation;
using Marten.Storage;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DaemonTests.Bugs;

public record FailureTelemetryEvent();

public class FailureTelemetryStream { public Guid Id { get; set; } }

public partial class FailureTelemetryProjection: SingleStreamProjection<FailureTelemetryStream, Guid>
{
    public void Apply(FailureTelemetryEvent @event, FailureTelemetryStream projection) { }
}

// #5048 / jasperfx#565. ShardState.Failure now rides along on the paused/stopped states the daemon
// publishes; these tests pin the persistence half. A supervisor polling the database -- CritterWatch
// when the publishing node is DOWN, which is exactly when this matters -- must see the same classified
// reason an in-process observer does, and must stop seeing it once the shard recovers.
//
// Follows the #5022 pattern from extended_progression_batch_write: seed the committed progression rows
// directly instead of running a daemon, so the ONLY writer against these rows is the call under test.
public partial class daemon_progress_regressions: DaemonContext
{
    private const string TheShard = "FailureTelemetryStream:All";


    private async Task seedProgressionRowAsync()
    {
        StoreOptions(x =>
        {
            x.Events.EnableExtendedProgressionTracking = true;
            x.Projections.Add(new FailureTelemetryProjection(), ProjectionLifecycle.Async);
        });

        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await using var session = theStore.LightweightSession();
        session.QueueSqlCommand(
            $"select {theStore.Events.DatabaseSchemaName}.mt_mark_event_progression(?, ?)", TheShard, 10L);
        await session.SaveChangesAsync();
    }

    private async Task<(object? category, object? sequence, object? eventType, object? tenantId)> readFailureAsync()
    {
        await using var session = theStore.QuerySession();
        await using var reader = await (await session.GetConnectionAsync())
            .CreateCommand(
                $"select failure_category, failure_event_sequence, failure_event_type, failure_event_tenant_id from {theStore.Events.DatabaseSchemaName}.mt_event_progression where name = :name")
            .With("name", TheShard)
            .ExecuteReaderAsync();

        if (!await reader.ReadAsync()) return (null, null, null, null);

        object? at(int i) => reader.GetValue(i) is DBNull ? null : reader.GetValue(i);
        return (at(0), at(1), at(2), at(3));
    }

    private static ShardState paused(ShardFailureCategory category, long sequence, string eventTypeName,
        string? tenantId = null)
    {
        var failure = new ShardFailure
        {
            Category = category,
            ExceptionType = "JasperFx.Events.EventDeserializationFailureException",
            RootExceptionType = "System.DivideByZeroException",
            Message = "Boom!",
            Detail = "JasperFx.Events.EventDeserializationFailureException: Boom!\n   at Somewhere",
            OccurredAt = DateTimeOffset.UtcNow,
            Event = new EventFailureDetails
            {
                Sequence = sequence, EventTypeName = eventTypeName, TenantId = tenantId
            }
        };

        return new ShardState(TheShard, 10)
        {
            Action = ShardAction.Paused,
            AgentStatus = "Paused",
            PauseReason = failure.Detail,
            Failure = failure,
            LastHeartbeat = DateTimeOffset.UtcNow
        };
    }

    private static ShardState withoutFailure(ShardAction action, string status)
    {
        return new ShardState(TheShard, 10)
        {
            Action = action, AgentStatus = status, LastHeartbeat = DateTimeOffset.UtcNow
        };
    }

    [Fact(DisplayName = "DaemonTests.Bug_5048_shard_failure_progression_columns.persists_the_classified_failure_on_a_paused_shard")]
    public async Task persists_the_classified_failure_on_a_paused_shard()
    {
        await seedProgressionRowAsync();
        var database = (MartenDatabase)theStore.Storage.Database;

        await database.WriteExtendedProgressionAsync(
            paused(ShardFailureCategory.EventSerialization, 4815, "failure_telemetry_event", "tenant-a"), TestContext.Current.CancellationToken);

        var row = await readFailureAsync();

        // The enum NAME, never the ordinal -- reordering ShardFailureCategory must not silently re-label
        // rows that were written by an older deployment.
        row.category.ShouldBe(nameof(ShardFailureCategory.EventSerialization));
        Convert.ToInt64(row.sequence).ShouldBe(4815);
        row.eventType.ShouldBe("failure_telemetry_event");
        row.tenantId.ShouldBe("tenant-a");
    }

    [Fact(DisplayName = "DaemonTests.Bug_5048_shard_failure_progression_columns.a_recovered_shard_stops_reporting_the_reason_it_paused")]
    public async Task a_recovered_shard_stops_reporting_the_reason_it_paused()
    {
        await seedProgressionRowAsync();
        var database = (MartenDatabase)theStore.Storage.Database;

        await database.WriteExtendedProgressionAsync(
            paused(ShardFailureCategory.ApplyEvent, 99, "failure_telemetry_event"), TestContext.Current.CancellationToken);
        (await readFailureAsync()).category.ShouldNotBeNull();

        // A restart supersedes whatever paused the agent last. Without this, every supervisor built on
        // these columns alerts forever on a failure the operator already fixed.
        await database.WriteExtendedProgressionAsync(withoutFailure(ShardAction.Started, "Running"), TestContext.Current.CancellationToken);

        var row = await readFailureAsync();
        row.category.ShouldBeNull();
        row.sequence.ShouldBeNull();
        row.eventType.ShouldBeNull();
        row.tenantId.ShouldBeNull();
    }

    [Fact(DisplayName = "DaemonTests.Bug_5048_shard_failure_progression_columns.a_failureless_non_start_publication_leaves_the_reason_alone")]
    public async Task a_failureless_non_start_publication_leaves_the_reason_alone()
    {
        await seedProgressionRowAsync();
        var database = (MartenDatabase)theStore.Storage.Database;

        await database.WriteExtendedProgressionAsync(
            paused(ShardFailureCategory.EventSerialization, 4815, "failure_telemetry_event"), TestContext.Current.CancellationToken);

        // This is the load-bearing case: SubscriptionAgent publishes a plain Stopped state (no Failure)
        // right behind the Paused one, and a heartbeat can arrive with no failure at all. An
        // unconditional write would erase the reason microseconds after recording it.
        await database.WriteExtendedProgressionAsync(withoutFailure(ShardAction.Stopped, "Stopped"), TestContext.Current.CancellationToken);
        await database.WriteExtendedProgressionAsync(withoutFailure(ShardAction.Updated, "Running"), TestContext.Current.CancellationToken);

        var row = await readFailureAsync();
        row.category.ShouldBe(nameof(ShardFailureCategory.EventSerialization));
        Convert.ToInt64(row.sequence).ShouldBe(4815);
    }

    // jasperfx#1493: rehydrates_the_failure_on_the_read_side and a_healthy_shard_reports_no_failure read the failure
    // back through AllProjectionProgress only, so they moved to the shared ExtendedProgressionCompliance
    // (the_failure_on_a_paused_shard_is_read_back_whole, a_healthy_shard_reports_no_failure). The facts above and below
    // read the failure columns themselves, which stays with Marten.

    [Fact(DisplayName = "DaemonTests.Bug_5048_shard_failure_progression_columns.never_inserts_a_row_and_never_touches_committed_progression")]
    public async Task never_inserts_a_row_and_never_touches_committed_progression()
    {
        await seedProgressionRowAsync();
        var database = (MartenDatabase)theStore.Storage.Database;

        await database.WriteExtendedProgressionAsync([
            paused(ShardFailureCategory.ApplyEvent, 7, "failure_telemetry_event"),
            // A shard that has never committed progression has nowhere to record a reason: skipped
            // silently, exactly like every other extended-progression write.
            new ShardState("NoSuchProjection:All:98123456", 10)
            {
                Action = ShardAction.Paused, AgentStatus = "Paused", LastHeartbeat = DateTimeOffset.UtcNow
            }
        ], TestContext.Current.CancellationToken);

        await using var session = theStore.QuerySession();
        var rows = Convert.ToInt64(await (await session.GetConnectionAsync())
            .CreateCommand($"select count(*) from {theStore.Events.DatabaseSchemaName}.mt_event_progression")
            .ExecuteScalarAsync(TestContext.Current.CancellationToken));
        rows.ShouldBe(1);

        var sequence = Convert.ToInt64(await (await session.GetConnectionAsync())
            .CreateCommand(
                $"select last_seq_id from {theStore.Events.DatabaseSchemaName}.mt_event_progression where name = :name")
            .With("name", TheShard)
            .ExecuteScalarAsync(TestContext.Current.CancellationToken));
        sequence.ShouldBe(10); // committed progress untouched
    }
}
