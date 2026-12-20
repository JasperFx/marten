#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

#region sample_dcb_date_only_tag
// A day as a DCB tag: a date column in its tag table
public readonly record struct BookingDay(DateOnly Value);

public record DayRoomBooked(string Guest, [property: DcbTag] BookingDay Day);
#endregion

public record DayRoomCancelled(string Guest, [property: DcbTag] BookingDay Day);

[BoundaryAggregate]
public class BookingDayLoad
{
    public int Bookings { get; set; }

    public void Apply(DayRoomBooked e) => Bookings++;

    public void Apply(DayRoomCancelled e) => Bookings--;
}

/// <summary>
/// #6341. A <see cref="DateOnly" /> DCB tag value, wrapped as <see cref="BookingDay" />, in every storage shape: a
/// <c>date</c> column in tag tables, text in HStore, quick and rich append, single and conjoined tenancy, and a session
/// whose DateStyle is not ISO. Wherever the value is text it is TagValueCodec's <c>yyyy-MM-dd</c>, whatever the culture
/// of the process or the DateStyle of the session. JasperFx's DcbDateOnlyTagCompliance (enrolled as
/// <c>dcb_date_only_tag_compliance</c>) runs the default mode; these facts cover the rest.
/// </summary>
[Collection("OneOffs")]
public class date_only_tags: OneOffConfigurationsContext
{
    private const string Tenant = "tenant-a";

    private bool _conjoined;

    public static TheoryData<DcbStorageMode, EventAppendMode, bool> Modes => new()
    {
        { DcbStorageMode.TagTables, EventAppendMode.Quick, false },
        { DcbStorageMode.TagTables, EventAppendMode.Rich, false },
        { DcbStorageMode.TagTables, EventAppendMode.Quick, true },
        { DcbStorageMode.HStore, EventAppendMode.Quick, false },
        { DcbStorageMode.HStore, EventAppendMode.Rich, false },
        { DcbStorageMode.HStore, EventAppendMode.Quick, true }
    };

    private void configure(DcbStorageMode mode, EventAppendMode appendMode, bool conjoined,
        string? dateStyle = null, bool register = true)
    {
        _conjoined = conjoined;

        StoreOptions(opts =>
        {
            if (dateStyle != null)
            {
                // A DateStyle whose date text is neither ISO nor month-first, so anything that renders a date with a
                // plain ::text cast reads back the wrong text
                var builder = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
                {
                    Options = $"-c DateStyle={dateStyle}"
                };
                opts.Connection(builder.ConnectionString);
            }

            opts.Events.DcbStorageMode = mode;
            opts.Events.AppendMode = appendMode;
            if (conjoined)
            {
                opts.Events.TenancyStyle = TenancyStyle.Conjoined;
                opts.Policies.AllDocumentsAreMultiTenanted();
            }

            opts.Events.AddEventType<DayRoomBooked>();
            opts.Events.AddEventType<DayRoomCancelled>();

            // jasperfx#1451: without RegisterTagType, the [DcbTag] member's type is discovered from the event types
            if (register) opts.Events.RegisterTagType<BookingDay>("booking_day");
        });
    }

    private IDocumentSession session() => _conjoined ? theStore.LightweightSession(Tenant) : theStore.LightweightSession();

    private IQuerySession query() => _conjoined ? theStore.QuerySession(Tenant) : theStore.QuerySession();

    // A day nothing else in the class uses
    private static BookingDay aDay() => new(new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 2_000_000)));

    private static async Task<T> underCulture<T>(string cultureName, Func<Task<T>> action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
        try
        {
            return await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private async Task<bool> bookAsync(BookingDay day, string guest)
    {
        await using var s = session();
        s.Events.StartStream(Guid.NewGuid(), new DayRoomBooked(guest, day));
        await s.SaveChangesAsync();
        return true;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_date_tag_written_under_one_culture_is_found_and_read_back_under_another(
        DcbStorageMode mode, EventAppendMode appendMode, bool conjoined)
    {
        configure(mode, appendMode, conjoined);
        var day = aDay();

        await underCulture("de-DE", () => bookAsync(day, "Alice"));

        var events = await underCulture("ar-SA", async () =>
        {
            await using var q = query();
            return await q.Events.QueryByTagsAsync(new EventTagQuery().Or(day), true);
        });

        var booked = events.ShouldHaveSingleItem();
        booked.Data.ShouldBe(new DayRoomBooked("Alice", day));
        booked.Tags.ShouldNotBeNull().ShouldContain(new EventTag(typeof(BookingDay), day));

        await using var q2 = query();
        (await q2.Events.EventsExistAsync(new EventTagQuery().Or(day))).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task a_date_tag_boundary_aggregates_under_a_calendar_with_another_year(
        DcbStorageMode mode, EventAppendMode appendMode, bool conjoined)
    {
        configure(mode, appendMode, conjoined);
        var day = aDay();

        await bookAsync(day, "Bob");

        var aggregate = await underCulture("th-TH", async () =>
        {
            await using var q = query();
            return await q.Events.AggregateByTagsAsync<BookingDayLoad>(new EventTagQuery().Or(day));
        });

        aggregate.ShouldNotBeNull().Bookings.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task the_dcb_check_sees_a_conflict_written_under_another_culture(
        DcbStorageMode mode, EventAppendMode appendMode, bool conjoined)
    {
        configure(mode, appendMode, conjoined);
        var day = aDay();
        await bookAsync(day, "Carol");

        await using var reader = session();
        var boundary = await underCulture("ar-SA",
            () => reader.Events.FetchForWritingByTags<BookingDayLoad>(new EventTagQuery().Or(day)));

        // Another process, with another culture, books the same day before the first one saves
        await underCulture("de-DE", () => bookAsync(day, "Dave"));

        boundary.AppendOne(new DayRoomBooked("Erin", day));

        await underCulture("ar-SA", async () =>
        {
            await Should.ThrowAsync<DcbConcurrencyException>(() => reader.SaveChangesAsync());
            return true;
        });
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task an_unrelated_day_is_not_a_conflict(DcbStorageMode mode, EventAppendMode appendMode,
        bool conjoined)
    {
        configure(mode, appendMode, conjoined);
        var day = aDay();
        await bookAsync(day, "Frank");

        await using var writer = session();
        var boundary = await writer.Events.FetchForWritingByTags<BookingDayLoad>(new EventTagQuery().Or(day));

        await bookAsync(new BookingDay(day.Value.AddDays(1)), "Grace");

        boundary.AppendOne(new DayRoomCancelled("Frank", day));
        await writer.SaveChangesAsync();
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task the_tag_value_listing_shows_the_canonical_text_in_date_order(DcbStorageMode mode,
        EventAppendMode appendMode, bool conjoined)
    {
        configure(mode, appendMode, conjoined);

        var days = new[] { new DateOnly(1999, 3, 10), new DateOnly(1999, 3, 2), new DateOnly(1999, 3, 21) }
            .Select(x => new BookingDay(x)).ToArray();

        foreach (var day in days)
        {
            await underCulture("th-TH", () => bookAsync(day, "Heidi"));
        }

        var database = (IEventDatabase)theStore.Storage.Database;
        var tenantId = conjoined ? Tenant : null;
        var page = await underCulture("ar-SA", async () => await database.FetchTagValuesAsync(
            new TagValueQuery("BookingDay") { Prefix = "1999-03", TenantId = tenantId }));

        page.Values.Select(x => x.Value).ShouldBe(["1999-03-02", "1999-03-10", "1999-03-21"]);

        var next = await database.FetchTagValuesAsync(
            new TagValueQuery("BookingDay") { Prefix = "1999-03", After = "1999-03-02", TenantId = tenantId });
        next.Values.Select(x => x.Value).ShouldBe(["1999-03-10", "1999-03-21"]);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task nothing_depends_on_the_session_date_style(DcbStorageMode mode)
    {
        configure(mode, EventAppendMode.Quick, false, dateStyle: "SQL,DMY");
        var day = new BookingDay(new DateOnly(2031, 7, 4));

        await bookAsync(day, "Ivan");

        await using (var q = query())
        {
            var events = await q.Events.QueryByTagsAsync(new EventTagQuery().Or(day), true);
            events.ShouldHaveSingleItem().Tags.ShouldNotBeNull().ShouldContain(new EventTag(typeof(BookingDay), day));
        }

        // The concurrency check's keys are read back as text: under SQL, DMY a ::text cast gives 04/07/2031
        await using var reader = session();
        var boundary = await reader.Events.FetchForWritingByTags<BookingDayLoad>(new EventTagQuery().Or(day));
        boundary.Aggregate.ShouldNotBeNull().Bookings.ShouldBe(1);

        await bookAsync(day, "Judy");

        boundary.AppendOne(new DayRoomBooked("Ken", day));
        await Should.ThrowAsync<DcbConcurrencyException>(() => reader.SaveChangesAsync());

        var database = (IEventDatabase)theStore.Storage.Database;
        var page = await database.FetchTagValuesAsync(new TagValueQuery("BookingDay") { Prefix = "2031-07" });
        page.Values.Select(x => x.Value).ShouldBe(["2031-07-04"]);
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_date_tag_type_is_discovered_from_its_dcb_tag_member(DcbStorageMode mode)
    {
        // jasperfx#1451 and #6341 together: nothing registers BookingDay
        configure(mode, EventAppendMode.Quick, false, register: false);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        theStore.Options.EventGraph.FindTagType(typeof(BookingDay)).ShouldNotBeNull()
            .SimpleType.ShouldBe(typeof(DateOnly));

        var day = aDay();
        await bookAsync(day, "Liam");

        await using var q = query();
        (await q.Events.QueryByTagsAsync(new EventTagQuery().Or(day))).ShouldHaveSingleItem();
    }
}
