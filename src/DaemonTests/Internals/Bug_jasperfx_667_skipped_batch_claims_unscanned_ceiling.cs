using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.MultiTenancy;
using DaemonTests.Resiliency;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Internals;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql.SqlGeneration;
using Xunit;

namespace DaemonTests.Internals;

/// <summary>
/// jasperfx#667 (JasperFx #670) carried into Marten's <see cref="EventLoader" />. When every row of a
/// full batch is skipped, <c>EventPage.CalculateCeiling</c> has no surviving event to take a ceiling
/// from. Unless the loader reports the last row it read through <c>EventPage.LastObservedSequence</c>,
/// the page claims the high-water mark (or, on the window-step walk, the window ceiling). The LIMIT
/// stopped the query at the end of the batch, so the rows beyond it were never looked at, and the
/// daemon writes that ceiling as durable progress: the events past the batch are skipped for good.
///
/// <para>
/// Marten's loader set <c>LastObservedSequence</c> only for the events it parks. Rows skipped under
/// <c>SkipUnknownEvents</c> (on by default for continuous builds) or <c>SkipSerializationErrors</c>
/// left it unset. A removed or renamed event type on a shard with no event-type filter fills a batch
/// with exactly those rows.
/// </para>
/// </summary>
public partial class skipped_batch_claims_unscanned_ceiling: OneOffConfigurationsContext
{
    private const int BatchSize = 3;

    [Fact(DisplayName = "DaemonTests.Internals.Bug_jasperfx_667_skipped_batch_claims_unscanned_ceiling.a_batch_of_unknown_events_claims_only_the_rows_it_read")]
    public async Task a_batch_of_unknown_events_claims_only_the_rows_it_read()
    {
        // Seq 1..4 have an event type this store cannot resolve, seq 5..7 are ordinary events
        await arrangeFourBadEventsThenThreeGoodOnesAsync(makeUnknown);

        var loader = new EventLoader(theStore, (MartenDatabase)theStore.Tenancy.Default.Database,
            new AsyncOptions { BatchSize = BatchSize }, []);

        var page = await loader.LoadAsync(requestFrom(0, 7), CancellationToken.None);

        // Three rows read, three skipped. Pre-fix this is 7, the high-water mark, which tells the daemon
        // it has processed events 4..7 when it never looked at them.
        page.Count.ShouldBe(0);
        page.Ceiling.ShouldBe(BatchSize);
    }

    [Fact(DisplayName = "DaemonTests.Internals.Bug_jasperfx_667_skipped_batch_claims_unscanned_ceiling.paging_past_unknown_events_still_reaches_the_known_ones")]
    public async Task paging_past_unknown_events_still_reaches_the_known_ones()
    {
        await arrangeFourBadEventsThenThreeGoodOnesAsync(makeUnknown);

        var loader = new EventLoader(theStore, (MartenDatabase)theStore.Tenancy.Default.Database,
            new AsyncOptions { BatchSize = BatchSize }, []);

        // Feed each ceiling back as the next floor, which is what the daemon does
        var sequences = await drainAsync(floor => loader.LoadAsync(requestFrom(floor, 7), CancellationToken.None), 7);

        sequences.ShouldBe([5, 6, 7]);
    }

    [Fact(DisplayName = "DaemonTests.Internals.Bug_jasperfx_667_skipped_batch_claims_unscanned_ceiling.a_batch_of_skipped_serialization_errors_claims_only_the_rows_it_read")]
    public async Task a_batch_of_skipped_serialization_errors_claims_only_the_rows_it_read()
    {
        await arrangeFourBadEventsThenThreeGoodOnesAsync(makeUndeserializable);

        var loader = new EventLoader(theStore, (MartenDatabase)theStore.Tenancy.Default.Database,
            new AsyncOptions { BatchSize = BatchSize }, []);

        var page = await loader.LoadAsync(requestFrom(0, 7), CancellationToken.None);

        page.Count.ShouldBe(0);
        page.Ceiling.ShouldBe(BatchSize);

        var sequences = await drainAsync(floor => loader.LoadAsync(requestFrom(floor, 7), CancellationToken.None), 7);
        sequences.ShouldBe([5, 6, 7]);
    }

    [Fact(DisplayName = "DaemonTests.Internals.Bug_jasperfx_667_skipped_batch_claims_unscanned_ceiling.the_window_step_walk_claims_only_the_rows_it_read")]
    public async Task the_window_step_walk_claims_only_the_rows_it_read()
    {
        // The window-step walk only runs for a shard with an event-type filter, so the bad rows here are
        // of a registered type that fails to deserialize, the case a type filter still lets through
        await arrangeFourBadEventsThenThreeGoodOnesAsync(makeUndeserializable);

        var loader = new EventLoader(theStore, (MartenDatabase)theStore.Tenancy.Default.Database,
            new AsyncOptions { BatchSize = BatchSize },
            new ISqlFragment[] { new EventTypeFilter(theStore.Events, [typeof(MTAEvent), typeof(MTBEvent)]) });

        var page = await loader.LoadWithWindowStepAsync(requestFrom(0, 7), CancellationToken.None);

        // The whole range fits one window, so pre-fix this claims the window ceiling: 7
        page.Count.ShouldBe(0);
        page.Ceiling.ShouldBe(BatchSize);

        // Only seq 5 (MTBEvent) passes the type filter; 6 and 7 are MTCEvent and MTDEvent
        var sequences = await drainAsync(
            floor => loader.LoadWithWindowStepAsync(requestFrom(floor, 7), CancellationToken.None), 7);
        sequences.ShouldBe([5]);
    }

    [Fact(DisplayName = "DaemonTests.Internals.Bug_jasperfx_667_skipped_batch_claims_unscanned_ceiling.the_daemon_projects_the_events_after_a_batch_of_unknown_ones")]
    public async Task the_daemon_projects_the_events_after_a_batch_of_unknown_ones()
    {
        // End to end with the default error handling, where SkipUnknownEvents is on. The projection reads
        // every event type, so its shard has no event-type filter and the unknown rows reach the loader.
        var projection = new WeirdCustomAggregation();
        projection.Options.BatchSize = BatchSize;
        StoreOptions(opts => opts.Projections.Add(projection, ProjectionLifecycle.Async));

        var streamId = await arrangeFourBadEventsThenThreeGoodOnesAsync(makeUnknown);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var session = theStore.LightweightSession();
        var aggregate = await session.LoadAsync<MyAggregate>(streamId, TestContext.Current.CancellationToken);

        // Pre-fix the shard's first page claims the high-water mark and the aggregate is never written
        aggregate.ShouldNotBeNull();
        aggregate.BCount.ShouldBe(1);
        aggregate.CCount.ShouldBe(1);
        aggregate.DCount.ShouldBe(1);
    }

    // A removed or renamed event type: neither the alias nor the .NET type resolves any more
    private static string makeUnknown(string schema) =>
        $"update {schema}.mt_events set type = 'removed_event', mt_dotnet_type = 'Gone.RemovedEvent, Gone' where seq_id <= 4";

    // A registered event type whose stored body no longer deserializes
    private static string makeUndeserializable(string schema) =>
        $"update {schema}.mt_events set data = '[1, 2, 3]'::jsonb where seq_id <= 4";

    private async Task<Guid> arrangeFourBadEventsThenThreeGoodOnesAsync(Func<string, string> rig)
    {
        await theStore.Advanced.Clean.DeleteAllEventDataAsync(TestContext.Current.CancellationToken);

        // The assertions are in absolute sequence numbers, so pin the sequence rather than inherit it
        await executeAsync($"select setval('{theStore.Options.Events.DatabaseSchemaName}.mt_events_sequence', 1, false);");

        var streamId = Guid.NewGuid();
        theSession.Events.StartStream<MyAggregate>(streamId,
            new MTAEvent(), new MTAEvent(), new MTAEvent(), new MTAEvent(),
            new MTBEvent(), new MTCEvent(), new MTDEvent());
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        await executeAsync(rig(theStore.Options.Events.DatabaseSchemaName));

        return streamId;
    }

    private static async Task<List<long>> drainAsync(Func<long, Task<EventPage>> load, long highWater)
    {
        var sequences = new List<long>();
        var floor = 0L;

        // Bounded, so a loader that stops advancing fails the test instead of hanging it
        for (var i = 0; i < 10 && floor < highWater; i++)
        {
            var page = await load(floor);
            foreach (var e in page) sequences.Add(e.Sequence);

            page.Ceiling.ShouldBeGreaterThan(floor);
            floor = page.Ceiling;
        }

        floor.ShouldBe(highWater);
        return sequences;
    }

    private static EventRequest requestFrom(long floor, long highWater) => new()
    {
        Floor = floor,
        HighWater = highWater,
        BatchSize = BatchSize,
        ErrorOptions = new ErrorHandlingOptions { SkipUnknownEvents = true, SkipSerializationErrors = true },
        Runtime = new NulloDaemonRuntime(),
        Name = new ShardName("Letters", "All", 1)
    };

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
