using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Projections.MultiStreamProjections.RangeEvents;

// marten#6300: one event that covers many documents (a range of nights), fanned out with Identities() and
// enriched with EnrichEventsAsync(), after the HotelManagement sample's RoomAvailability read model

#region sample_range_events

// A booking names a range of nights, not a night: [CheckIn, CheckOut)
public record RoomBooked(Guid BookingId, int RoomNumber, Guid GuestId, DateOnly CheckIn, DateOnly CheckOut);

// An early checkout gives back the nights from LeftOn up to the booking's own checkout date. The handler that
// appends this event has the booking in hand, so it puts BookedCheckOut on the event: the projection needs it to
// know which nights the event covers
public record CheckedOut(Guid BookingId, int RoomNumber, DateOnly LeftOn, DateOnly BookedCheckOut);

#endregion

// Reference data, stored as a plain document
public class Guest
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

#region sample_range_events_read_model

// One room on one night. No event carries this key: each event names a range of nights
public class RoomNight
{
    public string Id { get; set; } = "";
    public int RoomNumber { get; set; }
    public DateOnly Night { get; set; }
    public Guid? BookingId { get; set; }
    public string? GuestName { get; set; }

    public static string IdFor(int roomNumber, DateOnly night) => $"{roomNumber}:{night:yyyy-MM-dd}";

    // Every night in [from, until)
    public static IReadOnlyList<string> IdsFor(int roomNumber, DateOnly from, DateOnly until)
    {
        var ids = new List<string>();
        for (var night = from; night < until; night = night.AddDays(1))
        {
            ids.Add(IdFor(roomNumber, night));
        }

        return ids;
    }

    public static RoomNight For(string id)
    {
        var parts = id.Split(':');
        return new RoomNight { Id = id, RoomNumber = int.Parse(parts[0]), Night = DateOnly.Parse(parts[1]) };
    }
}

#endregion

#region sample_range_events_enriched_event

// What a RoomBooked becomes once enrichment has found the guest. It lives only in the projection's batch
public record GuestBookedNight(RoomBooked Booking, string GuestName);

#endregion

#region sample_range_events_projection

public partial class RoomNightProjection: MultiStreamProjection<RoomNight, string>
{
    public RoomNightProjection()
    {
        // One event, many documents. Each id is computed from the event alone
        Identities<RoomBooked>(e => RoomNight.IdsFor(e.RoomNumber, e.CheckIn, e.CheckOut));
        Identities<CheckedOut>(e => RoomNight.IdsFor(e.RoomNumber, e.LeftOn, e.BookedCheckOut));
    }

    // Runs once per batch, after the events are grouped by night and before any is applied. It can't
    // change which nights an event reaches, but it can supply what an event needs to apply: here the
    // guest's name, loaded once for the whole batch instead of once per night
    public override Task EnrichEventsAsync(SliceGroup<RoomNight, string> group, IQuerySession querySession,
        CancellationToken cancellation)
    {
        return group
            .EnrichWith<Guest>()
            .ForEvent<RoomBooked>()
            .ForEntityId(e => e.GuestId)
            // Called once for each night the booking reached
            .EnrichAsync((slice, e, guest) => slice.ReplaceEvent(e, new GuestBookedNight(e.Data, guest.Name)));
    }

    // Evolve() is handed the document's id, which is the night: the events don't say which one it is
    public override RoomNight? Evolve(RoomNight? snapshot, string id, IEvent e)
    {
        switch (e.Data)
        {
            case GuestBookedNight booked:
                snapshot ??= RoomNight.For(id);
                snapshot.BookingId = booked.Booking.BookingId;
                snapshot.GuestName = booked.GuestName;
                break;

            // No guest document was found, so the event was not replaced
            case RoomBooked booked:
                snapshot ??= RoomNight.For(id);
                snapshot.BookingId = booked.BookingId;
                break;

            case CheckedOut checkedOut when snapshot?.BookingId == checkedOut.BookingId:
                snapshot.BookingId = null;
                snapshot.GuestName = null;
                break;
        }

        return snapshot;
    }
}

#endregion

public class range_events_fan_out: OneOffConfigurationsContext
{
    private static readonly DateOnly Monday = new(2027, 3, 1);

    private async Task configureAsync(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts => opts.Projections.Add<RoomNightProjection>(lifecycle));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(RoomNight));
    }

    private async Task catchUpAsync(ProjectionLifecycle lifecycle)
    {
        if (lifecycle != ProjectionLifecycle.Async) return;

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
    }

    private async Task<Dictionary<DateOnly, RoomNight>> nightsOfRoomAsync(int roomNumber)
    {
        await using var query = theStore.QuerySession();
        var nights = await query.Query<RoomNight>().Where(x => x.RoomNumber == roomNumber).ToListAsync();
        return nights.ToDictionary(x => x.Night);
    }

    // Async only: the inline path of a multi-stream projection does not call EnrichEventsAsync() (JasperFx.Events
    // 3.24), which the docs recipe says
    [Fact]
    public async Task one_booking_reaches_every_night_and_is_enriched_on_each()
    {
        const ProjectionLifecycle lifecycle = ProjectionLifecycle.Async;
        await configureAsync(lifecycle);

        var guest = new Guest { Id = Guid.NewGuid(), Name = "Ada" };
        theSession.Store(guest);
        await theSession.SaveChangesAsync();

        var booking = Guid.NewGuid();
        theSession.Events.StartStream(booking, new RoomBooked(booking, 101, guest.Id, Monday, Monday.AddDays(3)));
        await theSession.SaveChangesAsync();

        await catchUpAsync(lifecycle);

        var nights = await nightsOfRoomAsync(101);
        nights.Keys.OrderBy(x => x).ShouldBe([Monday, Monday.AddDays(1), Monday.AddDays(2)]);
        nights.Values.ShouldAllBe(x => x.BookingId == booking && x.GuestName == "Ada");
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task nights_created_earlier_in_the_same_batch_are_folded_with_the_rest(ProjectionLifecycle lifecycle)
    {
        await configureAsync(lifecycle);

        // Booked for four nights and checked out after two, all in one SaveChangesAsync, so the nights the
        // checkout gives back are created by the same batch
        var booking = Guid.NewGuid();
        theSession.Events.StartStream(booking,
            new RoomBooked(booking, 202, Guid.NewGuid(), Monday, Monday.AddDays(4)),
            new CheckedOut(booking, 202, Monday.AddDays(2), Monday.AddDays(4)));
        await theSession.SaveChangesAsync();

        await catchUpAsync(lifecycle);

        var nights = await nightsOfRoomAsync(202);
        nights.Count.ShouldBe(4);
        nights[Monday].BookingId.ShouldBe(booking);
        nights[Monday.AddDays(1)].BookingId.ShouldBe(booking);
        nights[Monday.AddDays(2)].BookingId.ShouldBeNull();
        nights[Monday.AddDays(3)].BookingId.ShouldBeNull();
    }
}
