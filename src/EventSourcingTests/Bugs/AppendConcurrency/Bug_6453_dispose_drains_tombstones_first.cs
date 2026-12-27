using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6453, a follow-up to #5688. A failed save starts its tombstone write with Task.Run and does not await it.
/// DocumentStore.DisposeAsync disposed the data source before the event graph waited for those writes, so a
/// write that had not opened its connection yet failed on the disposed data source, and a clean
/// <c>await using</c> shutdown straight after a failed save could leave a sequence gap nothing fills.
/// </summary>
public partial class event_append_concurrency_regressions
{
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6453_dispose_drains_tombstones_first.disposing_the_store_right_after_a_failed_save_keeps_the_tombstones")]
    public async Task disposing_the_store_right_after_a_failed_save_keeps_the_tombstones()
    {
        const string schema = "b6453_dispose";
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($"drop schema if exists {schema} cascade").ExecuteNonQueryAsync();
        }

        DocumentStore BuildStore() => DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            opts.DisableNpgsqlLogging = true;
        });

        Target target;
        await using (var seedStore = BuildStore())
        {
            await seedStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            target = Target.Random();
            await using var seed = seedStore.LightweightSession();
            seed.Insert(target);
            await seed.SaveChangesAsync();
        }

        // The race is narrow: the issue measured 3 lost of 40 processes. Each round is one failed save and one
        // disposal, as an `await using` would do it.
        const int rounds = 25;
        for (var i = 0; i < rounds; i++)
        {
            var store = BuildStore();
            try
            {
                await using var session = store.LightweightSession();
                session.Events.StartStream<SimpleAggregate>(Guid.NewGuid(), new AEvent(), new BEvent());
                session.Insert(target);

                var ex = await Record.ExceptionAsync(() => session.SaveChangesAsync());
                ex.ShouldNotBeNull();
            }
            finally
            {
                await store.DisposeAsync();
            }
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            var lastValue = Convert.ToInt64(
                await conn.CreateCommand($"select last_value from {schema}.mt_events_sequence").ExecuteScalarAsync());
            var maxSeq = Convert.ToInt64(
                await conn.CreateCommand($"select coalesce(max(seq_id), 0) from {schema}.mt_events").ExecuteScalarAsync());
            var tombstones = Convert.ToInt64(await conn
                .CreateCommand($"select count(*) from {schema}.mt_events where type = 'tombstone'")
                .ExecuteScalarAsync());

            (tombstones, lastValue - maxSeq).ShouldBe((2L * rounds, 0L),
                "(tombstones written, sequence numbers left unfilled above the highest committed seq_id)");
        }
    }
}
