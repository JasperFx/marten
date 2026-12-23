using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     marten#6418: <c>mt_quick_append_events</c> stamped <c>mt_events.timestamp</c> with
///     <c>now() at time zone 'utc'</c>, the defect #5379 removed from the document metadata and from a replaced
///     event. The naive UTC wall-clock value is re-interpreted in the session's <c>TimeZone</c> when it lands in the
///     <c>timestamptz</c> column, so on a Europe/Berlin session an appended event was an hour early in winter and two
///     in summer.
/// </summary>
/// <remarks>
///     CI runs Postgres at <c>Etc/UTC</c>, where the bug is invisible, so the session time zone is set on the
///     connection string. The append to an existing stream goes through the function; the stream start can take the
///     per-event route, and is checked as well.
/// </remarks>
public partial class event_schema_regressions
{
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6418_quick_append_timestamp_on_non_utc_session.quick_append_stamps_the_actual_instant")]
    [InlineData(StreamIdentity.AsString, true, "Europe/Berlin")]
    [InlineData(StreamIdentity.AsString, false, "Europe/Berlin")]
    [InlineData(StreamIdentity.AsGuid, false, "America/Chicago")]
    public async Task quick_append_stamps_the_actual_instant(StreamIdentity identity, bool archivedPartitioning,
        string timeZone)
    {
        StoreOptions(opts =>
        {
            opts.Connection(new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
            {
                Timezone = timeZone
            }.ConnectionString);

            opts.Events.StreamIdentity = identity;
            opts.Events.UseArchivedStreamPartitioning = archivedPartitioning;
            opts.Events.AppendMode = EventAppendMode.Quick;
        });

        var guidId = Guid.NewGuid();
        var stringId = "bug6418-" + guidId;

        // The database's clock is the one the function stamps with
        var floor = await databaseNowAsync();

        await using (var start = theStore.LightweightSession())
        {
            if (identity == StreamIdentity.AsString)
            {
                start.Events.StartStream<Letters>(stringId, new AEvent(), new BEvent());
            }
            else
            {
                start.Events.StartStream<Letters>(guidId, new AEvent(), new BEvent());
            }

            await start.SaveChangesAsync();
        }

        await using (var append = theStore.LightweightSession())
        {
            if (identity == StreamIdentity.AsString)
            {
                append.Events.Append(stringId, new CEvent(), new DEvent());
            }
            else
            {
                append.Events.Append(guidId, new CEvent(), new DEvent());
            }

            await append.SaveChangesAsync();
        }

        var ceiling = await databaseNowAsync();

        await using var query = theStore.QuerySession();
        var events = identity == StreamIdentity.AsString
            ? await query.Events.FetchStreamAsync(stringId)
            : await query.Events.FetchStreamAsync(guidId);

        events.Count.ShouldBe(4);
        foreach (var e in events)
        {
            e.Timestamp.ShouldBeGreaterThanOrEqualTo(floor, $"event version {e.Version}");
            e.Timestamp.ShouldBeLessThanOrEqualTo(ceiling, $"event version {e.Version}");
        }
    }
}
