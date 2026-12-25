using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6451. TryCreateTombstoneBatch added the tombstone stream row before it filtered the tombstone events on
/// Sequence != 0, so a failed save that had drawn no sequence numbers (a StartStream of an existing id, refused
/// before nextval) still wrote an empty mt_streams row for the tombstone stream: one more per process with Guid
/// stream ids, since that stream id is a per-process Guid.
/// </summary>
public partial class event_append_concurrency_regressions
{
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6451_no_empty_tombstone_stream.a_failed_save_with_no_sequenced_events_writes_no_tombstone_stream")]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Quick)]
    public async Task a_failed_save_with_no_sequenced_events_writes_no_tombstone_stream(EventAppendMode mode)
    {
        var schema = $"b6451_{mode.ToString().ToLowerInvariant()}";
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.CreateCommand($"drop schema if exists {schema} cascade").ExecuteNonQueryAsync();
        }

        var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.AppendMode = mode;
            opts.DisableNpgsqlLogging = true;
        });
        _disposables.Add(store);

        var streamId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<SimpleAggregate>(streamId, new AEvent());
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            // refused as an existing stream, before any sequence number is drawn
            session.Events.StartStream<SimpleAggregate>(streamId, new BEvent());
            var ex = await Record.ExceptionAsync(() => session.SaveChangesAsync());
            ex.ShouldNotBeNull();
        }

        await store.Options.EventGraph.WaitForPendingTombstonesAsync();

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand($"select count(*) from {schema}.mt_streams where id = :id");
            cmd.AddNamedParameter("id", Tombstone.StreamId);
            Convert.ToInt64(await cmd.ExecuteScalarAsync()).ShouldBe(0L);

            Convert.ToInt64(await conn.CreateCommand($"select count(*) from {schema}.mt_streams").ExecuteScalarAsync())
                .ShouldBe(1L);
        }
    }
}
