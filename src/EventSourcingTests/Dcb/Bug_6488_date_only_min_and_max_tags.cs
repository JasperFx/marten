#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
///     #6488: a <see cref="DateOnly" /> tag of <see cref="DateOnly.MinValue" /> or <see cref="DateOnly.MaxValue" />, the
///     usual "no start" and "no end". <c>mt_quick_append_events</c> stores the day, but everything that bound the value
///     as a parameter went through Npgsql, which writes those two days as <c>-infinity</c> and <c>infinity</c>: the tag
///     reads found nothing a quick append stored, and a rich append stored <c>infinity</c>. Every write now stores the
///     day, and a read of either day also matches the infinity a rich append used to store, so no data has to move.
/// </summary>
[Collection("OneOffs")]
public class Bug_6488_date_only_min_and_max_tags: OneOffConfigurationsContext
{
    public static TheoryData<EventAppendMode, bool> Cases => new()
    {
        { EventAppendMode.Quick, false },
        { EventAppendMode.Quick, true },
        { EventAppendMode.QuickWithServerTimestamps, true },
        { EventAppendMode.Rich, false },
        { EventAppendMode.Rich, true }
    };

    private static DateOnly dayFor(bool max) => max ? DateOnly.MaxValue : DateOnly.MinValue;

    private void configure(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Events.AddEventType<DayRoomBooked>();
            opts.Events.AddEventType<DayRoomCancelled>();
            opts.Events.RegisterTagType<BookingDay>("booking_day");
        });
    }

    private async Task<T> scalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return (T)(await conn.CreateCommand(sql).ExecuteScalarAsync())!;
    }

    private async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    private async Task shouldFindAsync(BookingDay day, int count)
    {
        var query = new EventTagQuery().Or(day);

        await using var session = theStore.LightweightSession();
        (await session.Events.EventsExistAsync(query)).ShouldBeTrue();
        (await session.Events.QueryByTagsAsync(query)).Count.ShouldBe(count);
        (await session.Events.AggregateByTagsAsync<BookingDayLoad>(query)).ShouldNotBeNull().Bookings.ShouldBe(count);

        var boundary = await session.Events.FetchForWritingByTags<BookingDayLoad>(query);
        boundary.Aggregate.ShouldNotBeNull().Bookings.ShouldBe(count);

        (await session.Events.QueryAllRawEvents().Where(x => x.HasTag(day)).CountAsync()).ShouldBe(count);

        var page = await ((IReadOnlyEventStore)session.Events).QueryEventsAsync(
            new EventQuery { TagConditions = EventTagQuerySpec.From(query), PageSize = 100 }, CancellationToken.None);
        page.TotalCount.ShouldBe(count);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task a_started_stream_stores_the_day_and_is_found(EventAppendMode appendMode, bool max)
    {
        configure(appendMode);
        var day = new BookingDay(dayFor(max));

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Alice", day));
            await session.SaveChangesAsync();
        }

        // The day itself, never -infinity or infinity, whichever path wrote it
        (await scalarAsync<long>($"select count(*) from {SchemaName}.mt_event_tag_booking_day where isfinite(value)"))
            .ShouldBe(1);
        (await scalarAsync<long>(
                $"select count(*) from {SchemaName}.mt_event_tag_booking_day where value = date '{day.Value:yyyy-MM-dd}'"))
            .ShouldBe(1);

        await shouldFindAsync(day, 1);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task an_append_to_an_existing_stream_stores_the_day_and_is_found(EventAppendMode appendMode, bool max)
    {
        configure(appendMode);
        var day = new BookingDay(dayFor(max));
        var streamId = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(streamId, new DayRoomBooked("Alice", day));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(streamId, new DayRoomBooked("Bob", day));
            await session.SaveChangesAsync();
        }

        (await scalarAsync<long>($"select count(*) from {SchemaName}.mt_event_tag_booking_day where isfinite(value)"))
            .ShouldBe(2);

        await shouldFindAsync(day, 2);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task a_row_a_rich_append_stored_as_infinity_is_still_found(EventAppendMode appendMode, bool max)
    {
        configure(appendMode);
        var day = new BookingDay(dayFor(max));

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Alice", day));
            session.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Bob", day));
            await session.SaveChangesAsync();
        }

        // What a rich append stored before this fix
        var infinity = max ? "infinity" : "-infinity";
        await executeAsync(
            $"update {SchemaName}.mt_event_tag_booking_day set value = '{infinity}' where seq_id = (select min(seq_id) from {SchemaName}.mt_event_tag_booking_day)");

        await shouldFindAsync(day, 2);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task the_dcb_check_still_sees_a_conflict_on_the_day(EventAppendMode appendMode, bool max)
    {
        configure(appendMode);
        var day = new BookingDay(dayFor(max));

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<BookingDayLoad>(new EventTagQuery().Or(day));

        await using (var other = theStore.LightweightSession())
        {
            other.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Carol", day));
            await other.SaveChangesAsync();
        }

        boundary.AppendOne(new DayRoomBooked("Dave", day));
        await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_bulk_insert_stores_the_day(bool max)
    {
        configure(EventAppendMode.Quick);
        var day = new BookingDay(dayFor(max));

        await theStore.BulkInsertEventsAsync(new List<StreamAction>
        {
            StreamAction.Start(Guid.NewGuid(), theStore.Events.BuildEvent(new DayRoomBooked("Erin", day)))
        });

        (await scalarAsync<long>($"select count(*) from {SchemaName}.mt_event_tag_booking_day where isfinite(value)"))
            .ShouldBe(1);

        await shouldFindAsync(day, 1);
    }

    [Fact]
    public async Task an_ordinary_day_is_not_matched_by_infinity()
    {
        configure(EventAppendMode.Rich);
        var day = new BookingDay(new DateOnly(2040, 2, 29));

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Frank", new BookingDay(DateOnly.MaxValue)));
            session.Events.StartStream(Guid.NewGuid(), new DayRoomBooked("Grace", day));
            await session.SaveChangesAsync();
        }

        await executeAsync($"update {SchemaName}.mt_event_tag_booking_day set value = 'infinity' where value = date '9999-12-31'");

        await shouldFindAsync(day, 1);
    }
}
