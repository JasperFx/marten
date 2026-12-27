---
description: "Build documents from the events of many streams with Marten, including grouping and fan out rules."
---

# Multi-Stream Projections

::: warning
**We recommend registering Multi-Stream Projections as async.** Every registration names its lifecycle, and `Async` is the safe choice for a multi-stream projection because under heavy load you can easily have contention between requests that effectively stomps over previous updates and leads to apparent "event skipping" and invalid results. Still, you can register them `Inline` if you're aware of that tradeoff.

**Registering projection as async means that it requires running the
[Async Daemon](/events/projections/async-daemon) as hosted service.**

If you have Multi-Stream Projections registered as async and Async Daemon is not running, then projection won't be processed. Marten will issue a warning in logs during startup in case of such a mismatch.
:::

Multi stream projections are designed to handle multi-stream projections where a view is aggregated over events between streams. The `MultiStreamProjection<TDoc, TId>`
base class shares the same method conventions and inline event handling as [Single Stream Projection](/events/projections/aggregate-projections), but allows
the user to specify how events apply to aggregated views in ways besides the simple aggregation by stream model.

For simple event to aggregate groupings, you can use the:

- `Identity<TEvent>(Func<TEvent, TId> func)` method to assign an incoming event to a single aggregate by the aggregate id. Do note that this method works
  with common base classes or common interfaces so you don't have to specify this for every single event type
- `Identities<TEvent>(Func<TEvent, IReadOnlyList<TId>> identitiesFunc)` method to assign an incoming event to multiple aggregates
- `IdentityFromStream<TEvent>()` to group an event by the stream it was appended to. Prefer it to `Identity<TEvent>(e => e.StreamId)`, for the reason below
- `IdentityFromTag<TTag>()` to group events by a stored [DCB tag](/events/dcb). We recommend it over `Identity()` delegates where it fits, for the same reason. See [Grouping by DCB Tags](#grouping-by-dcb-tags) below and [Grouping by Tags](/events/projections/grouping-by-tags)
- For grouping rules that fall outside those methods, `CustomGrouping()`, either with a custom `IAggregateGrouper<TId>` or with a
  `Func<IQuerySession, IReadOnlyList<IEvent>, IEventGrouping<TId>, Task>`, sorts events into aggregate groups of events by aggregate id.
  See [Custom Grouper](#custom-grouper)

These options are additive, so one projection can combine them for different event types. A custom grouping can use
additional information in the underlying Marten database.

## Grouping that can park a failing identity <Badge type="tip" text="10.0" /> {#grouping-that-can-park-a-failing-identity}

By default in Marten 10, when an async projection throws while applying an event, the daemon
[parks the identity that failed](/events/projections/async-daemon#parking-a-failing-identity) and keeps going for every
other document. To park one identity, the daemon has to be able to find that identity's events again, and how it can
depends on the grouping:

- `IdentityFromStream<TEvent>()` and `IdentityFromTag<TTag>()` are exact: the stream id or the tag finds the events.
  A failing identity is parked, and `RebuildIdentityAsync()` can rebuild one identity on its own.
- `Identity()`, `Identities()` and `CustomGrouping()` are delegates the daemon can't run backwards, so on an apply error the
  projection **pauses**, the same as before Marten 10 for every error. `Identity<IEvent<T>>(e => e.StreamId)` is still a
  delegate, even though it picks the stream id.
- `TenancyGrouping.AcrossTenants` and `RollUpByTenant()` also pause.

A slice index makes the other groupings exact too. `Options.UseSliceIndex()` makes the daemon record which identities
each event went to, at the cost of one more write per batch. It does not help `RollUpByTenant()`, which always pauses, or
a custom grouping combined with a [fan out](#event-fan-out-rules) that runs before grouping:

```cs
public class InvoiceSummaryProjection: MultiStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceSummaryProjection()
    {
        Identity<InvoiceLineAdded>(x => x.InvoiceId);

        // Lets the daemon park, and replay, one failing InvoiceSummary
        Options.UseSliceIndex();
    }

    // Apply() methods...
}
```

A custom grouping is replayed from the index as it was recorded. Call `RerunCustomGroupingOnReplay()` on the slice
index options to run the grouping again on replay instead. Marten writes a log line at startup for each async
projection saying whether it parks or pauses. See [Rebuilding](/events/projections/rebuilding) for rebuilding one
identity, which needs the same exact grouping.

Jumping right into an example, having defined events and views as:

<!-- snippet: sample_view-projection-test-classes -->
<a id='snippet-sample_view-projection-test-classes'></a>
```cs
public interface IUserEvent
{
    Guid UserId { get; }
}

// License events
public class LicenseCreated
{
    public Guid LicenseId { get; }

    public string Name { get; }

    public LicenseCreated(Guid licenseId, string name)
    {
        LicenseId = licenseId;
        Name = name;
    }
}

public class LicenseFeatureToggled
{
    public Guid LicenseId { get; }

    public string FeatureToggleName { get; }

    public LicenseFeatureToggled(Guid licenseId, string featureToggleName)
    {
        LicenseId = licenseId;
        FeatureToggleName = featureToggleName;
    }
}

public class LicenseFeatureToggledOff
{
    public Guid LicenseId { get; }

    public string FeatureToggleName { get; }

    public LicenseFeatureToggledOff(Guid licenseId, string featureToggleName)
    {
        LicenseId = licenseId;
        FeatureToggleName = featureToggleName;
    }
}

// User Groups events

public class UserGroupCreated
{
    public Guid GroupId { get; }

    public string Name { get; }

    public UserGroupCreated(Guid groupId, string name)
    {
        GroupId = groupId;
        Name = name;
    }
}

public class SingleUserAssignedToGroup : IUserEvent
{
    public Guid GroupId { get; }

    public Guid UserId { get; }

    public SingleUserAssignedToGroup(Guid groupId, Guid userId)
    {
        GroupId = groupId;
        UserId = userId;
    }
}

public class MultipleUsersAssignedToGroup
{
    public Guid GroupId { get; }

    public List<Guid> UserIds { get; }

    public MultipleUsersAssignedToGroup(Guid groupId, List<Guid> userIds)
    {
        GroupId = groupId;
        UserIds = userIds;
    }
}

// User Events
public class UserRegistered : IUserEvent
{
    public Guid UserId { get; }

    public string Email { get; }

    public UserRegistered(Guid userId, string email)
    {
        UserId = userId;
        Email = email;
    }
}

public class UserLicenseAssigned
{
    public Guid UserId { get; }

    public Guid LicenseId { get; }

    public UserLicenseAssigned(Guid userId, Guid licenseId)
    {
        UserId = userId;
        LicenseId = licenseId;
    }
}

public class UserFeatureToggles
{
    public Guid Id { get; set; }

    public Guid LicenseId { get; set; }

    public List<string> FeatureToggles { get; set; } = new();
}

public class UserGroupsAssignment
{
    public Guid Id { get; set; }

    public List<Guid> Groups { get; set; } = new();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/TestClasses.cs#L6-L138' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-test-classes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Simple Event to Single Cross-Stream Projection

Here's a simple example of creating an aggregated view by user id:

<!-- snippet: sample_view-projection-simple -->
<a id='snippet-sample_view-projection-simple'></a>
```cs
public partial class UserGroupsAssignmentProjection: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection()
    {
        // This is just specifying the aggregate document id
        // per event type. This assumes that each event
        // applies to only one aggregated view document
        Identity<UserRegistered>(x => x.UserId);
        Identity<SingleUserAssignedToGroup>(x => x.UserId);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
        => view.Id = @event.UserId;

    public void Apply(SingleUserAssignedToGroup @event, UserGroupsAssignment view)
        => view.Groups.Add(@event.GroupId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection.cs#L11-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that the primary difference between this and `SingleStreamProjection<TDoc, TId>` is the calls to `Identity<TEvent>()` to specify how the events are grouped
into separate aggregates across streams. We can also do the equivalent of the code above by using a common interface `IUserEvent` on the event types
we care about and use this:

<!-- snippet: sample_view-projection-simple-2 -->
<a id='snippet-sample_view-projection-simple-2'></a>
```cs
public partial class UserGroupsAssignmentProjection2: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection2()
    {
        // This is just specifying the aggregate document id
        // per event type. This assumes that each event
        // applies to only one aggregated view document

        // The easiest possible way to do this is to use
        // a common interface or base type, and specify
        // the identity rule on that common type
        Identity<IUserEvent>(x => x.UserId);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
        => view.Id = @event.UserId;

    public void Apply(SingleUserAssignedToGroup @event, UserGroupsAssignment view)
        => view.Groups.Add(@event.GroupId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection.cs#L32-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple-2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As of Marten V7, you can also use `IEvent` metadata as part of creating the identity rules as shown in this example:

<!-- snippet: sample_using_ievent_for_document_identity_in_projections -->
<a id='snippet-sample_using_ievent_for_document_identity_in_projections'></a>
```cs
public partial class CustomerInsightsProjection : MultiStreamProjection<CustomerInsightsResponse, string>
{

    public CustomerInsightsProjection()
    {
        Identity<IEvent<CustomerCreated>>(x => DateOnly.FromDateTime(x.Timestamp.Date).ToString(CultureInfo.InvariantCulture));
        Identity<IEvent<CustomerDeleted>>(x => DateOnly.FromDateTime(x.Timestamp.Date).ToString(CultureInfo.InvariantCulture));
    }

    public CustomerInsightsResponse Create(IEvent<CustomerCreated> @event)
        => new(@event.Timestamp.Date.ToString(CultureInfo.InvariantCulture), DateOnly.FromDateTime(@event.Timestamp.DateTime), 1);

    public CustomerInsightsResponse Apply(IEvent<CustomerCreated> @event, CustomerInsightsResponse current)
        => current with { NewCustomers = current.NewCustomers + 1 };

    public CustomerInsightsResponse Apply(IEvent<CustomerDeleted> @event, CustomerInsightsResponse current)
        => current with { NewCustomers = current.NewCustomers - 1 };
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Bugs/MultiStream/Bug_2883_ievent_not_working_as_identity_source_in_multistream_projections.cs#L70-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_ievent_for_document_identity_in_projections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Simple Example of Events Updating Multiple Views

In the following projection, we apply the `MultipleUsersAssignedToGroup` event to multiple
different `UserGroupsAssignment` projected documents with the usage of the `Identities()` method
shown below:

<!-- snippet: sample_view-projection-simple-with-one-to-many -->
<a id='snippet-sample_view-projection-simple-with-one-to-many'></a>
```cs
public partial class UserGroupsAssignmentProjection: MultiStreamProjection<UserGroupsAssignment, Guid>
{
    public UserGroupsAssignmentProjection()
    {
        Identity<UserRegistered>(x => x.UserId);

        // You can now use IEvent<T> as well as declaring this against the core event type
        Identities<IEvent<MultipleUsersAssignedToGroup>>(x => x.Data.UserIds);
    }

    public void Apply(UserRegistered @event, UserGroupsAssignment view)
    {
        view.Id = @event.UserId;
    }

    public void Apply(MultipleUsersAssignedToGroup @event, UserGroupsAssignment view)
    {
        view.Groups.Add(@event.GroupId);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/simple_multi_stream_projection_wih_one_to_many.cs#L14-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-simple-with-one-to-many' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## A single global document {#a-single-global-document}

A sales report, a dashboard total, or any other read model that exists exactly once is a `MultiStreamProjection` whose
identity rules all return the same well-known id. No special projection type is needed, and a dedicated one wouldn't be
any faster.

Two events contribute to the report:

<!-- snippet: sample_global_document_events -->
<a id='snippet-sample_global_document_events'></a>
```cs
public record FolioSettled(Guid BookingId, decimal TotalCharges);

public record FolioRefunded(Guid BookingId, decimal Amount);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/global_document_projection.cs#L16-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The document carries its own well-known id, and every `Identity()` rule returns it. The `Apply()` methods are written
as usual:

<!-- snippet: sample_global_document_projection -->
<a id='snippet-sample_global_document_projection'></a>
```cs
public class SalesReport
{
    // The one well-known identity. Every contributing event maps to it
    public const string TheReport = "sales";

    public string Id { get; set; } = TheReport;
    public decimal TotalRevenue { get; set; }
    public int TransactionCount { get; set; }
    public decimal AverageBookingValue { get; set; }
}

public partial class SalesReportProjection: MultiStreamProjection<SalesReport, string>
{
    public SalesReportProjection()
    {
        // One Identity() rule per contributing event type, all naming the same document.
        // A common interface or base type on the events would need just one rule
        Identity<FolioSettled>(_ => SalesReport.TheReport);
        Identity<FolioRefunded>(_ => SalesReport.TheReport);
    }

    public void Apply(FolioSettled e, SalesReport report)
    {
        report.TotalRevenue += e.TotalCharges;
        report.TransactionCount++;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }

    public void Apply(FolioRefunded e, SalesReport report)
    {
        report.TotalRevenue -= e.Amount;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/global_document_projection.cs#L24-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register it as `Async`:

<!-- snippet: sample_registering_global_document_projection -->
<a id='snippet-sample_registering_global_document_projection'></a>
```cs
// Async: the daemon is the only writer of the one row every contributing event updates
opts.Projections.Add<SalesReportProjection>(ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/global_document_projection.cs#L70-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_global_document_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every contributing event updates the same row. An `Inline` registration would have each transaction that appends one of
those events read the row and write it back, so concurrent transactions would overwrite each other's totals. The async
daemon is the only writer of an `Async` projection's documents, and it folds a whole batch of events into the document in
one update.

Read it by its id:

<!-- snippet: sample_reading_global_document -->
<a id='snippet-sample_reading_global_document'></a>
```cs
var report = await session.LoadAsync<SalesReport>(SalesReport.TheReport);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/global_document_projection.cs#L95-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_global_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From an HTTP endpoint, you can skip deserializing the document entirely and stream its stored JSON to the response with
[`Marten.AspNetCore`](/documents/aspnetcore):

<!-- snippet: sample_streaming_global_document -->
<a id='snippet-sample_streaming_global_document'></a>
```cs
// The report's stored JSON goes straight to the response, with a 404 if it doesn't exist yet
app.MapGet("/sales-report", (IQuerySession session, HttpContext context) =>
    session.Json.WriteById<SalesReport>(SalesReport.TheReport, context));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.AspNetCore.Testing/HttpContextHelpersDocsSamples.cs#L39-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_streaming_global_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a Wolverine HTTP endpoint, return `StreamOne<T>` from `Marten.AspNetCore` over a query for the report's id to do the
same. Wolverine's `[Entity]` attribute loads the document as an argument when the request carries its id, for example
from a `/reports/{id}` route. See [Wolverine's Marten integration](https://wolverinefx.net/guide/http/marten.html).

### Under conjoined tenancy

With [conjoined tenancy](/events/multitenancy) on the events, the projection's documents have to be conjoined as well,
and each tenant gets its own copy of the global document. Every tenant has a `"sales"` report, made from that tenant's
events and read through a session opened for that tenant:

<!-- snippet: sample_global_document_under_conjoined_tenancy -->
<a id='snippet-sample_global_document_under_conjoined_tenancy'></a>
```cs
opts.Events.TenancyStyle = TenancyStyle.Conjoined;

// The projected document has to be conjoined too. Each tenant then gets its own "sales" report
opts.Schema.For<SalesReport>().MultiTenanted();

opts.Projections.Add<SalesReportProjection>(ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/global_document_projection.cs#L114-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_under_conjoined_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For one report across every tenant instead, leave the document single-tenanted and set the projection's
`TenancyGrouping` to `AcrossTenants`, as described in [Grouping across tenants](#grouping-across-tenants).

## Events that cover a range of documents {#events-that-cover-a-range-of-documents}

Some events name a range rather than one thing. A hotel booking covers every night from check-in to check-out, and a
read model with one row per room per night has a key that no event carries. `Identities()` handles this without a
hand-written projection: it computes every id the event covers, and the event is applied once to each of those
documents.

The events below each name a range of nights:

<!-- snippet: sample_range_events -->
<a id='snippet-sample_range_events'></a>
```cs
// A booking names a range of nights, not a night: [CheckIn, CheckOut)
public record RoomBooked(Guid BookingId, int RoomNumber, Guid GuestId, DateOnly CheckIn, DateOnly CheckOut);

// An early checkout gives back the nights from LeftOn up to the booking's own checkout date. The handler that
// appends this event has the booking in hand, so it puts BookedCheckOut on the event: the projection needs it to
// know which nights the event covers
public record CheckedOut(Guid BookingId, int RoomNumber, DateOnly LeftOn, DateOnly BookedCheckOut);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/range_events_fan_out.cs#L21-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_range_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The read model is one room on one night, keyed by both:

<!-- snippet: sample_range_events_read_model -->
<a id='snippet-sample_range_events_read_model'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/range_events_fan_out.cs#L40-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_range_events_read_model' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The projection fans each event out to the nights it covers. The booking's guest is reference data held as a document,
so the projection uses [event enrichment](/events/projections/enrichment) to look up every guest in the batch at once
and replace each `RoomBooked` with an enriched event that carries the guest's name:

<!-- snippet: sample_range_events_enriched_event -->
<a id='snippet-sample_range_events_enriched_event'></a>
```cs
// What a RoomBooked becomes once enrichment has found the guest. It lives only in the projection's batch
public record GuestBookedNight(RoomBooked Booking, string GuestName);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/range_events_fan_out.cs#L74-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_range_events_enriched_event' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_range_events_projection -->
<a id='snippet-sample_range_events_projection'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/range_events_fan_out.cs#L81-L133' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_range_events_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things make this work:

- **Grouping happens before folding, across the whole batch.** Marten groups a batch's events by document id, then
  folds each document's events in order. When a booking and an early checkout arrive in the same batch, including the
  same `Inline` `SaveChangesAsync()`, the nights the booking creates are folded together with the checkout that gives
  them back. Nothing has to query the database for rows that the batch is still creating, which is what a custom
  grouper that looks up the read model can't do.
- **`Identities()` sees only the event.** An event has to carry whatever picks the documents it covers. Here
  `CheckedOut` carries the booking's own `BookedCheckOut` date, because the nights to give back run from the day the
  guest left up to that date. The handler that appends the event has the booking loaded, so that is the place to add
  it.
- **Enrichment supplies what an event needs to *apply*, not where it goes.** `EnrichEventsAsync()` runs after the batch
  has been grouped and before any event is applied, so it can't change which documents an event reaches. It is the
  place to load reference data that the `Apply()` or `Evolve()` code needs, once per batch instead of once per document.
  The `EnrichAsync()` callback runs once for each document an event reached, so `ReplaceEvent()` swaps the event in
  every night's slice.
- **`Evolve()` gets the document's id.** A fanned-out event doesn't say which of its documents is being updated. The
  explicit `Evolve(snapshot, id, e)` override receives the id, so a new night can be built from it.

::: warning
Register a projection that relies on `EnrichEventsAsync()` as `Async`. The async daemon calls it for every batch, but
as of JasperFx.Events 3.24 the `Inline` path of a multi-stream projection does not, so an `Inline` registration
applies the events without enrichment. Here that would leave `GuestName` empty.
:::

If an event can't carry the data that picks its documents, group it with a [custom grouper](#custom-grouper) that
resolves the ids from the batch's own events first and the database second, as in
[Pattern 4](#pattern-4-batch-aware-grouper-with-in-memory-lookup-plus-db-fallback).

### When a hand-written projection is still the answer

`Identities()` covers an event whose documents can be listed from its own data, plus anything enrichment loads to
apply it. A custom [`IProjection`](/events/projections/custom) that loads the affected rows and folds the batch by hand
is still the right tool when:

- **The documents an event touches depend on their current state.** For example, "the room is clean" applies to every
  cleaning job for that room that still needs cleaning. No id can be computed from the event, and a grouper that
  queries the read model doesn't see the rows that earlier events in the same batch created or changed. Consider
  re-keying the read model first, so that the event names its document. Write the projection by hand when that isn't
  possible.
- **An event removes or rewrites documents that it can't enumerate**, such as "drop every night before this date" when
  the event doesn't say where the previous range started.
- **One document's result depends on another's** in the same batch, so the documents can't be folded independently.

## Grouping by DCB Tags <Badge type="tip" text="10.0" /> {#grouping-by-dcb-tags}

If your events are tagged with [DCB tags](/events/dcb), a multi-stream projection can group them by a tag type with
`IdentityFromTag<TTag>()`. Every event carrying a `TTag` tag goes to the document whose identity is the tag's value, no
matter which stream it was appended to:

<!-- snippet: sample_identity_from_tag_projection -->
<a id='snippet-sample_identity_from_tag_projection'></a>
```cs
public class MemberActivity
{
    public Guid Id { get; set; }
    public int BooksBorrowed { get; set; }
    public int BooksOut { get; set; }
    public decimal FinesOwed { get; set; }
}

public class MemberActivityProjection: MultiStreamProjection<MemberActivity, Guid>
{
    public MemberActivityProjection()
    {
        // Every event tagged with a MemberId goes to the member the tag names,
        // whichever stream it was appended to
        IdentityFromTag<MemberId>();
    }

    public void Apply(BookBorrowed e, MemberActivity activity)
    {
        activity.BooksBorrowed++;
        activity.BooksOut++;
    }

    public void Apply(BookReturned e, MemberActivity activity) => activity.BooksOut--;

    public void Apply(FineIssued e, MemberActivity activity) => activity.FinesOwed += e.Amount;

    public void Apply(FinePaid e, MemberActivity activity) => activity.FinesOwed -= e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L38-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The events get their tags from a [tag rule](/events/dcb#tag-rules), so there's no `Identity()` delegate to write for each
event type, and no call site that can forget to tag an event:

<!-- snippet: sample_identity_from_tag_with_a_tag_rule -->
<a id='snippet-sample_identity_from_tag_with_a_tag_rule'></a>
```cs
// One tag table, mt_event_tag_member
opts.Events.RegisterTagType<MemberId>("member");

// Tag every member event with its member when the event is built,
// whatever stream it goes to
opts.Events.TagWith<IMemberEvent>(e => new MemberId(e.Member));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L85-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_with_a_tag_rule' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the projection like any other. This one runs inline:

<!-- snippet: sample_registering_an_inline_identity_from_tag_projection -->
<a id='snippet-sample_registering_an_inline_identity_from_tag_projection'></a>
```cs
// Updated in the same transaction as the events
opts.Projections.Add<MemberActivityProjection>(ProjectionLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L162-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_an_inline_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tags are stored with the events, and `IdentityFromTag()` makes the async daemon read them back. An async projection,
or a rebuild of this one, groups the events the same way:

<!-- snippet: sample_rebuilding_an_identity_from_tag_projection -->
<a id='snippet-sample_rebuilding_an_identity_from_tag_projection'></a>
```cs
// The daemon reads each event's stored tags back from the tag tables,
// and groups the events again by member
await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L203-L209' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_an_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The projection's identity can be the value the tag wraps, like `Guid` here, or the tag type itself if that's a `struct`
Marten can use as a [strong-typed identifier](/documents/identity#strong-typed-identifiers). The whole example, with the
events and the appends, is in [A Projected Document per Tag Value](/events/dcb#projecting-by-tag). Grouping by a tag is
also exact, so the daemon can park, replay or rebuild one document at a time. See
[Grouping Multi-Stream Projections by Tags](/events/projections/grouping-by-tags).

When the tag is the projection's only grouping, [`SingleTagProjection<TDoc, TTag, TId>`](/events/projections/single-tag-projections)
<Badge type="tip" text="10.2" /> declares `IdentityFromTag<TTag>()` for you, and an `[AggregateByTag]` document does
without a projection class at all.

## Custom Grouper

::: warning
If your grouping logic requires you to access the aggregate view itself, `MultiStreamProjection` **will not function correctly**
because of operation ordering (grouping happens in parallel to building projection views as a performance optimization). If
your grouping logic does require loading the actual aggregate documents, you need to author a custom implementation of the raw
`IProjection` interface.
:::

As simpler mechanism to group events to aggregate documents is to supply a custom `IAggregateGrouper<TId>` as shown below:

<!-- snippet: sample_view-projection-custom-grouper-with-querysession -->
<a id='snippet-sample_view-projection-custom-grouper-with-querysession'></a>
```cs
public class LicenseFeatureToggledEventGrouper: IAggregateGrouper<Guid>
{
    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        var licenseFeatureTogglesEvents = events
            .OfType<IEvent<LicenseFeatureToggled>>()
            .ToList();

        if (!licenseFeatureTogglesEvents.Any())
        {
            return;
        }

        // TODO -- let's build more samples first, but see if there's a useful
        // pattern for the next 3/4 operations later
        var licenseIds = licenseFeatureTogglesEvents
            .Select(e => e.Data.LicenseId)
            .ToList();

        var result = await session.Query<UserFeatureToggles>()
            .Where(x => licenseIds.Contains(x.LicenseId))
            .Select(x => new {x.Id, x.LicenseId})
            .ToListAsync();

        var streamIds = (IDictionary<Guid, List<Guid>>)result.GroupBy(ks => ks.LicenseId, vs => vs.Id)
            .ToDictionary(ks => ks.Key, vs => vs.ToList());

        grouping.AddEvents<LicenseFeatureToggled>(e => streamIds[e.LicenseId], licenseFeatureTogglesEvents);
    }

}

// projection with documentsession
public partial class UserFeatureTogglesProjection: MultiStreamProjection<UserFeatureToggles, Guid>
{
    public UserFeatureTogglesProjection()
    {
        Identity<UserRegistered>(@event => @event.UserId);
        Identity<UserLicenseAssigned>(@event => @event.UserId);

        CustomGrouping(new LicenseFeatureToggledEventGrouper());
    }

    public void Apply(UserRegistered @event, UserFeatureToggles view)
    {
        view.Id = @event.UserId;
    }

    public void Apply(UserLicenseAssigned @event, UserFeatureToggles view)
    {
        view.LicenseId = @event.LicenseId;
    }

    public void Apply(LicenseFeatureToggled @event, UserFeatureToggles view)
    {
        view.FeatureToggles.Add(@event.FeatureToggleName);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/custom_grouper_with_document_session.cs#L18-L78' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-projection-custom-grouper-with-querysession' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Grouping events when the aggregate id is not on the event

It is very common that follow up events do not carry the id of the document you want to update. This can happen when:

- the initial event in a single stream still contains enough information to determine the multi stream group key
- later events in that same single stream no longer carry that information, even though they still need to update the same projected document

Below are four practical patterns to group events into the right `MultiStreamProjection` document without falling back to a full custom `IProjection`.

### Pattern 1, resolve the aggregate id through an inline lookup projection

Use this when events have a stable single stream identifier, but do not carry the multi stream aggregate id.

The idea is:

1. An inline single stream projection maintains a lookup document, or a flat table, that maps from the single stream id to the aggregate id
2. A custom `IAggregateGrouper` batches lookups for a range of events, then assigns those events to the right aggregate id

::: tip
Register the lookup projection as inline so the mapping is available when the async multi stream projection is grouping events.
:::

#### Example

Events are produced per external account, and an admin can link that external account to a billing customer later.

<!-- snippet: sample_external-account-link-events -->
<a id='snippet-sample_external-account-link-events'></a>
```cs
public interface IExternalAccountEvent
{
    string ExternalAccountId { get; }
}

public record CustomerRegistered(Guid CustomerId, string DisplayName);

public record CustomerLinkedToExternalAccount(Guid CustomerId, string ExternalAccountId);

public record ShippingLabelCreated(string ExternalAccountId): IExternalAccountEvent;

public record TrackingItemSeen(string ExternalAccountId, string Mode): IExternalAccountEvent;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L19-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lookup document projected per external account:

<!-- snippet: sample_external-account-link -->
<a id='snippet-sample_external-account-link'></a>
```cs
public class ExternalAccountLink
{
    public required string Id { get; set; } // ExternalAccountId
    public required Guid CustomerId { get; set; }
}

public partial class ExternalAccountLinkProjection: SingleStreamProjection<ExternalAccountLink, string>
{
    public void Apply(CustomerLinkedToExternalAccount e, ExternalAccountLink link)
    {
        link.Id = e.ExternalAccountId;
        link.CustomerId = e.CustomerId;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L36-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Custom grouper that resolves `CustomerId` in bulk per event range:

<!-- snippet: sample_external-account-link-grouper -->
<a id='snippet-sample_external-account-link-grouper'></a>
```cs
public class ExternalAccountToCustomerGrouper: IAggregateGrouper<Guid>
{
    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        var usageEvents = events
            .Where(e => e.Data is IExternalAccountEvent)
            .ToList();

        if (usageEvents.Count == 0) return;

        var externalIds = usageEvents
            .Select(e => ((IExternalAccountEvent)e.Data).ExternalAccountId)
            .Distinct()
            .ToList();

        var links = await session.Query<ExternalAccountLink>()
            .Where(x => externalIds.Contains(x.Id))
            .Select(x => new { x.Id, x.CustomerId })
            .ToListAsync();

        var map = links.ToDictionary(x => x.Id, x => x.CustomerId!);

        foreach (var @event in usageEvents)
        {
            var externalId = ((IExternalAccountEvent)@event.Data).ExternalAccountId;

            if (map.TryGetValue(externalId, out var customerId))
                grouping.AddEvent(customerId, @event);
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L55-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The multi stream projection stays focused on applying events:

<!-- snippet: sample_external-account-link-multi-stream-projection -->
<a id='snippet-sample_external-account-link-multi-stream-projection'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public int ShippingLabels { get; set; }
    public int TrackingEvents { get; set; }
    public HashSet<string> ModesSeen { get; set; } = [];
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        // notice you can mix custom grouping and Identity<T>(...)
        Identity<CustomerRegistered>(e => e.CustomerId);
        CustomGrouping(new ExternalAccountToCustomerGrouper());
    }

    public CustomerBillingMetrics Create(CustomerRegistered e)
        => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _)
        => view.ShippingLabels++;

    public void Apply(CustomerBillingMetrics view, TrackingItemSeen e)
    {
        view.TrackingEvents++;
        view.ModesSeen.Add(e.Mode);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L91-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-multi-stream-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Registration:

<!-- snippet: sample_external-account-link-lookup-registration -->
<a id='snippet-sample_external-account-link-lookup-registration'></a>
```cs
opts.Projections.Add<ExternalAccountLinkProjection>(ProjectionLifecycle.Inline);
opts.Projections.Add<CustomerBillingProjection>(ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L129-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-lookup-registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Pattern 2, keep the linked single stream ids on the projected document, then query by containment

::: danger
**Not recommended.** This pattern is racy under the async projection lifecycle.

If a link event (for example `CustomerLinkedToExternalAccount`) and a usage event
(for example `ShippingLabelCreated`) land in the **same** `SaveChangesAsync` batch,
the custom grouper queries `CustomerBillingMetrics.LinkedExternalAccounts` before
the link event has been applied to the aggregate in that batch cycle. The containment
query returns nothing, the usage event is silently dropped, and no exception is raised.

This is the same failure mode the general warning in [Custom Grouper](#custom-grouper)
describes: *"If your grouping logic requires you to access the aggregate view itself,
`MultiStreamProjection` will not function correctly."* Pattern 2 violates that rule by querying
the projection being built.

If you must keep this shape (because you genuinely need the bounded linked-id list
on the projected document), the grouper has to be coded defensively:

1. Scan the current batch's `IReadOnlyList<IEvent>` for in-flight link events and seed
   an in-memory lookup from those first.
2. Then query the projected document (or a dedicated lookup) to cover links committed
   by an earlier batch.
3. Keep a grouper-instance or tenant-scoped cache of resolved links to avoid repeating
   the DB lookup across every daemon cycle.

That is essentially [Pattern 4](#pattern-4-batch-aware-grouper-with-in-memory-lookup-plus-db-fallback)
— so prefer Pattern 4 outright.
:::

Use this pattern only when all three of the following hold:

- The number of linked ids per aggregate stays small.
- The link event is guaranteed to precede the first usage event by at least one
  async daemon batch cycle (the link is "committed before usage").
- You cannot use Pattern 1 or Pattern 4.

#### Example

<!-- snippet: sample_external-account-link-id-list-grouper -->
<a id='snippet-sample_external-account-link-id-list-grouper'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public List<string> LinkedExternalAccounts { get; set; } = new();

    public int ShippingLabels { get; set; }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<CustomerRegistered>(e => e.CustomerId);
        Identity<CustomerLinkedToExternalAccount>(e => e.CustomerId);

        CustomGrouping(async (session, events, grouping) =>
        {
            var labelEvents = events
                .OfType<IEvent<ShippingLabelCreated>>()
                .ToList();

            if (labelEvents.Count == 0) return;

            var externalIds = labelEvents
                .Select(x => x.Data.ExternalAccountId)
                .Distinct()
                .ToList();

            var owners = await session.Query<CustomerBillingMetrics>()
                .Where(x => x.LinkedExternalAccounts.Any(id => externalIds.Contains(id)))
                .Select(x => new { x.Id, x.LinkedExternalAccounts })
                .ToListAsync();

            var map = owners
                .SelectMany(o => o.LinkedExternalAccounts.Select(id => new { ExternalId = id, CustomerId = o.Id }))
                .ToDictionary(x => x.ExternalId, x => x.CustomerId);

            foreach (var e in labelEvents)
            {
                if (map.TryGetValue(e.Data.ExternalAccountId, out var customerId))
                    grouping.AddEvent(customerId, e);
            }
        });
    }

    public CustomerBillingMetrics Create(CustomerRegistered e)
        => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, CustomerLinkedToExternalAccount e)
    {
        if (!view.LinkedExternalAccounts.Contains(e.ExternalAccountId))
            view.LinkedExternalAccounts.Add(e.ExternalAccountId);
    }

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _)
        => view.ShippingLabels++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L141-L200' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_external-account-link-id-list-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Pattern 4, batch-aware grouper with in-memory lookup plus DB fallback

Use this as the general-purpose fix for the same-batch race that breaks Pattern 2
and is only accidentally avoided by Pattern 1. It is the recommended shape whenever
link events and usage events can appear in a single `SaveChangesAsync` batch.

The idea is:

1. The grouper scans the current batch's `IReadOnlyList<IEvent>` for in-flight link
   events first, seeding an in-memory map from external id to aggregate id.
2. For any usage events whose external id is not in the map, the grouper queries
   a dedicated lookup document (the same one Pattern 1 uses) to pick up links
   committed by an earlier batch.
3. A grouper-instance cache (a `ConcurrentDictionary`, or equivalent) avoids
   repeating the DB lookup for external ids that have already been resolved.

Step 1 is what makes the pattern safe under same-batch ordering: by the time the
DB is consulted, any links sharing the batch have already been recorded in the
in-memory map.

#### Example

Events and the inline lookup projection are identical to Pattern 1 (`CustomerRegistered`,
`CustomerLinkedToExternalAccount`, `ShippingLabelCreated`, plus `ExternalAccountLink` /
`ExternalAccountLinkProjection`). Only the grouper and its registration differ:

<!-- snippet: sample_batch-aware-grouper -->
<a id='snippet-sample_batch-aware-grouper'></a>
```cs
public class CustomerBillingMetrics
{
    public Guid Id { get; set; }
    public int ShippingLabels { get; set; }
}

public class ExternalAccountLink
{
    public required string Id { get; set; }
    public required Guid CustomerId { get; set; }
}

public partial class ExternalAccountLinkProjection: SingleStreamProjection<ExternalAccountLink, string>
{
    public void Apply(CustomerLinkedToExternalAccount e, ExternalAccountLink link)
    {
        link.Id = e.ExternalAccountId;
        link.CustomerId = e.CustomerId;
    }
}

/// <summary>
/// Batch-aware grouper: consults in-batch link events first, then falls back to
/// a DB lookup for any external ids still unresolved. Maintains a small
/// grouper-instance cache to avoid repeated DB round-trips across daemon cycles.
/// </summary>
public class BatchAwareExternalAccountGrouper: IAggregateGrouper<Guid>
{
    private readonly ConcurrentDictionary<string, Guid> _cache = new();

    public async Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        // events is now IReadOnlyList<IEvent> per jasperfx#201 — drop the
        // defensive materialize-or-ToList() that used to be required when
        // the parameter was a bare IEnumerable<IEvent>.
        var labelEvents = events.OfType<IEvent<ShippingLabelCreated>>().ToList();
        if (labelEvents.Count == 0) return;

        // 1) Pick up any link events that share THIS batch.
        foreach (var linkEvent in events.OfType<IEvent<CustomerLinkedToExternalAccount>>())
        {
            _cache[linkEvent.Data.ExternalAccountId] = linkEvent.Data.CustomerId;
        }

        // 2) For any external ids still unresolved, query the lookup table.
        var unresolved = labelEvents
            .Select(x => x.Data.ExternalAccountId)
            .Distinct()
            .Where(id => !_cache.ContainsKey(id))
            .ToList();

        if (unresolved.Count > 0)
        {
            var links = await session.Query<ExternalAccountLink>()
                .Where(x => unresolved.Contains(x.Id))
                .Select(x => new { x.Id, x.CustomerId })
                .ToListAsync();

            foreach (var link in links)
            {
                _cache[link.Id] = link.CustomerId;
            }
        }

        // 3) Route each usage event to the matching customer id.
        foreach (var e in labelEvents)
        {
            if (_cache.TryGetValue(e.Data.ExternalAccountId, out var customerId))
            {
                grouping.AddEvent(customerId, e);
            }
        }
    }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<CustomerRegistered>(e => e.CustomerId);
        CustomGrouping(new BatchAwareExternalAccountGrouper());
    }

    public CustomerBillingMetrics Create(CustomerRegistered e) => new() { Id = e.CustomerId };

    public void Apply(CustomerBillingMetrics view, ShippingLabelCreated _) => view.ShippingLabels++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L220-L310' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch-aware-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the lookup projection inline and the multi-stream projection async, exactly
as in Pattern 1:

```cs
opts.Projections.Add<ExternalAccountLinkProjection>(ProjectionLifecycle.Inline);
opts.Projections.Add<CustomerBillingProjection>(ProjectionLifecycle.Async);
```

::: tip
The grouper-instance cache is safe because `IAggregateGrouper<TId>` is kept alive
for the lifetime of the projection registration. It will, however, grow without
bound in long-running processes if every external id is unique. Either add an LRU
eviction policy, or reset the cache periodically, if that matters for your workload.
:::

### Pattern 3, emit a derived event that contains the group key, using live aggregation plus the aggregate handler workflow

Use this when you only know enough information near the end of a process, and earlier events should not affect the multi stream read model yet.

The idea is:

1. Let fine grained events flow into their natural single stream
2. On a terminal command, load the current aggregate state, compute what you need
3. Return one derived event that contains the aggregate id plus the computed metrics
4. The multi stream projection becomes a simple `Identity` projection on that derived event

#### Example

Fine grained events:

<!-- snippet: sample_shipment-events -->
<a id='snippet-sample_shipment-events'></a>
```cs
public record ShipmentStarted(string ExternalAccountId, Guid CustomerId);

public record ItemScanned(string ItemId);

public record ShipmentCompleted;

public record ShipmentBilled(Guid CustomerId, Guid ShipmentId, int UniqueItems);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L315-L329' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Live aggregate state:

<!-- snippet: sample_shipment -->
<a id='snippet-sample_shipment'></a>
```cs
public class Shipment
{
    public required string ExternalAccountId { get; set; }
    public required Guid CustomerId { get; set; }
    public HashSet<string> Items { get; set; } = [];

    public Shipment Create(ShipmentStarted e) => new()
    {
        ExternalAccountId = e.ExternalAccountId, CustomerId = e.CustomerId
    };

    public void Apply(ItemScanned e) => Items.Add(e.ItemId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L331-L347' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Derived event that is projection friendly (includes `CustomerId` again):

<!-- snippet: sample_shipment-events-billed -->
<a id='snippet-sample_shipment-events-billed'></a>
```cs
public record ShipmentBilled(Guid CustomerId, Guid ShipmentId, int UniqueItems);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L323-L327' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events-billed' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Command endpoint using the aggregate handler workflow, Wolverine loads the aggregate for you, you return the event, Wolverine appends it to the same stream:

```cs
public record CompleteShipment(int Version);

public static class CompleteShipmentEndpoint
{
    [WolverinePost("/api/shipments/{shipmentId:guid}/complete")]
    public static ShipmentBilled Post(CompleteShipment command, Guid shipmentId, [WriteAggregate] Shipment shipment)
    {
        return new ShipmentBilled(shipment.CustomerId, shipmentId, shipment.Items.Count);
    }
}
```

Now the multi stream projection is straightforward:

<!-- snippet: sample_shipment-events-multi-stream-projection -->
<a id='snippet-sample_shipment-events-multi-stream-projection'></a>
```cs
public class CustomerBillingMetrics
{
    public required Guid Id { get; set; } // CustomerId
    public required int Shipments { get; set; }
    public required int Items { get; set; }
}

public partial class CustomerBillingProjection: MultiStreamProjection<CustomerBillingMetrics, Guid>
{
    public CustomerBillingProjection()
    {
        Identity<ShipmentBilled>(e => e.CustomerId);
    }

    public CustomerBillingMetrics Create(ShipmentBilled e)
        => new() { Id = e.CustomerId, Shipments = 1, Items = e.UniqueItems };

    public void Apply(CustomerBillingMetrics view, ShipmentBilled e)
    {
        view.Shipments++;
        view.Items += e.UniqueItems;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/grouping_examples_for_unknown_ids.cs#L349-L375' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shipment-events-multi-stream-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
This style matches the [Wolverine aggregate handler workflow](https://wolverinefx.net/tutorials/cqrs-with-marten.html#appending-events-to-an-existing-stream) section about appending events by returning them from your endpoint or handler.
:::

## Rollup by Tenant Id <Badge type="tip" text="7.15.0" />

::: info
This feature was built specifically for a [JasperFx](https://jasperfx.net) client who indeed had this use case in their system
:::

Let's say that your are using conjoined tenancy within your event storage, but want to create some kind of summarized roll up
document per tenant id in a projected document -- like maybe the number of open "accounts" or "issues" or "users."

To do that, there's a recipe for the "event slicing" in multi-stream projections with Marten to just group by the event's
tenant id and make that the identity of the projected document. That usage is shown below:

<!-- snippet: sample_rollup_projection_by_tenant_id -->
<a id='snippet-sample_rollup_projection_by_tenant_id'></a>
```cs
public partial class RollupProjection: MultiStreamProjection<Rollup, string>
{
    public RollupProjection()
    {
        // This opts into doing the event slicing by tenant id
        RollUpByTenant();
    }

    public void Apply(Rollup state, AEvent e) => state.ACount++;
    public void Apply(Rollup state, BEvent e) => state.BCount++;
}

public class Rollup
{
    [Identity]
    public string TenantId { get; set; }
    public int ACount { get; set; }
    public int BCount { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/rolling_up_by_tenant.cs#L92-L114' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rollup_projection_by_tenant_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`RollUpByTenant()` needs no other configuration.

### Grouping across tenants

By default, a multi-stream projection over a conjoined multi-tenanted event store groups each tenant's events
separately, so every tenant gets its own documents (`TenancyGrouping.RespectTenant`). To group events from every tenant
into the same documents instead, set the projection's `TenancyGrouping`:

```cs
public class GlobalProductSalesProjection: MultiStreamProjection<ProductSales, Guid>
{
    public GlobalProductSalesProjection()
    {
        // Events from every tenant are grouped together
        TenancyGrouping = TenancyGrouping.AcrossTenants;

        Identity<ProductSold>(x => x.ProductId);
    }

    // Apply() methods...
}
```

## Event "Fan Out" Rules

The `MultiStreamProjection` also provides the ability to "fan out" child events from a parent event into the segment of events being used to
create an aggregated view. As an example, a `Travel` event we use in Marten testing contains a list of `Movement` objects:

<!-- snippet: sample_travel_movements -->
<a id='snippet-sample_travel_movements'></a>
```cs
public IList<Movement> Movements { get; set; } = new List<Movement>();
public List<Stop> Stops { get; set; } = new();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/TestingSupport/Travel.cs#L40-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_travel_movements' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a sample `MultiStreamProjection`, we do a "fan out" of the `Travel.Movements` members into separate events being processed through the projection:

<!-- snippet: sample_showing_fanout_rules -->
<a id='snippet-sample_showing_fanout_rules'></a>
```cs
public partial class DayProjection: MultiStreamProjection<Day, int>
{
    public DayProjection()
    {
        // Tell the projection how to group the events
        // by Day document
        Identity<IDayEvent>(x => x.Day);

        // This just lets the projection work independently
        // on each Movement child of the Travel event
        // as if it were its own event
        FanOut<Travel, Movement>(x => x.Movements);

        // You can also access Event data
        FanOut<Travel, Stop>(x => x.Data.Stops);

        Name = "Day";

        // Opt into 2nd level caching of up to 1000
        // most recently encountered aggregates as a
        // performance optimization
        Options.CacheLimitPerTenant = 1000;

        // With large event stores of relatively small
        // event objects, moving this number up from the
        // default can greatly improve throughput and especially
        // improve projection rebuild times
        Options.BatchSize = 5000;
    }

    public void Apply(Day day, TripStarted e)
    {
        day.Started++;
    }

    public void Apply(Day day, TripEnded e)
    {
        day.Ended++;
    }

    public void Apply(Day day, Movement e)
    {
        switch (e.Direction)
        {
            case Direction.East:
                day.East += e.Distance;
                break;
            case Direction.North:
                day.North += e.Distance;
                break;
            case Direction.South:
                day.South += e.Distance;
                break;
            case Direction.West:
                day.West += e.Distance;
                break;

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    public void Apply(Day day, Stop e)
    {
        day.Stops++;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Aggregations/multi_stream_projections.cs#L254-L324' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_showing_fanout_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Fanning Out before Grouping {#fanning-out-before-grouping}

By default, Marten groups the parent events into documents first and fans them out afterward
(`FanoutMode.AfterGrouping`), so all the children of an event go to the documents that the parent event belongs to. If
the children of one event belong to *different* documents, use `FanoutMode.BeforeGrouping` and give the child type its
own `Identity()` rule:

<!-- snippet: sample_fan_out_before_grouping -->
<a id='snippet-sample_fan_out_before_grouping'></a>
```cs
public class WarehouseShipmentsProjection: MultiStreamProjection<WarehouseShipments, string>
{
    public WarehouseShipmentsProjection()
    {
        // Split each ParcelShipped event into its lines first. The lines are combined
        // so that there is only one for each warehouse...
        FanOut<ParcelShipped, ParcelLine>(
            x => x.Lines
                .GroupBy(line => line.WarehouseId)
                .Select(g => new ParcelLine(g.Key, g.Sum(line => line.Quantity))),
            FanoutMode.BeforeGrouping);

        // ...so that every line can go to a different document
        Identity<ParcelLine>(x => x.WarehouseId);
    }

    public void Apply(WarehouseShipments view, ParcelLine line) => view.Quantity += line.Quantity;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/projection_option_samples.cs#L34-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_out_before_grouping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
With `BeforeGrouping`, a document only receives the **first** child of each parent event that maps to it. Any others are
dropped without an error. Return at most one child per document from the fan out function, as the sample does by combining
the lines of each warehouse. `AfterGrouping` does not have this limit.
:::

## Using Custom Grouper with Fan Out Feature for Event Projections

In Marten, the `MultiStreamProjection` feature allows for complex transformations and aggregations of events. However, there might be scenarios where a single event in your domain carries information that is more suitable to be distributed across multiple instances of your projected read model. This is where the combination of a Custom Grouper and the Fan Out feature comes into play.

### The Scenario

Imagine you have a system where `EmployeeAllocated` events contain a list of allocations for specific days. The goal is to project this information into a monthly summary.

### Custom Projection with Custom Grouper

The `MonthlyAllocationProjection` class uses a custom grouper for this transformation. Here, `TransformsEvent<EmployeeAllocated>()` indicates that events of type `EmployeeAllocated` will be used even if there are no direct handlers for this event type in the projection.

<!-- snippet: sample_view-custom-grouper-with-transformation-projection -->
<a id='snippet-sample_view-custom-grouper-with-transformation-projection'></a>
```cs
public partial class MonthlyAllocationProjection: MultiStreamProjection<MonthlyAllocation, string>
{
    public MonthlyAllocationProjection()
    {
        CustomGrouping(new MonthlyAllocationGrouper());
        TransformsEvent<EmployeeAllocated>();
    }

    public void Apply(MonthlyAllocation allocation, EmployeeAllocatedInMonth @event)
    {
        allocation.EmployeeId = @event.EmployeeId;
        allocation.Month = @event.Month;

        var hours = @event
            .Allocations
            .Sum(x => x.Hours);

        allocation.Hours += hours;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/custom_grouper_with_events_transformation.cs#L43-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-custom-grouper-with-transformation-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Fan Out Using Custom Grouper

The custom grouper, `MonthlyAllocationGrouper`, is responsible for the logic of how events are grouped and fan-out.

<!-- snippet: sample_view-custom-grouper-with-transformation-grouper -->
<a id='snippet-sample_view-custom-grouper-with-transformation-grouper'></a>
```cs
public class MonthlyAllocationGrouper: IAggregateGrouper<string>
{
    public Task Group(IQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<string> grouping)
    {
        var allocations = events
            .OfType<IEvent<EmployeeAllocated>>();

        var monthlyAllocations = allocations
            .SelectMany(@event =>
                @event.Data.Allocations.Select(
                    allocation => new
                    {
                        @event.Data.EmployeeId,
                        Allocation = allocation,
                        Month = allocation.Day.ToStartOfMonth(),
                        Source = @event
                    }
                )
            )
            .GroupBy(allocation =>
                new { allocation.EmployeeId, allocation.Month, allocation.Source }
            )
            .Select(monthlyAllocation =>
                new
                {

                    Key = $"{monthlyAllocation.Key.EmployeeId}|{monthlyAllocation.Key.Month:yyyy-MM-dd}",
                    Event = monthlyAllocation.Key.Source.WithData(
                        new EmployeeAllocatedInMonth(
                            monthlyAllocation.Key.EmployeeId,
                            monthlyAllocation.Key.Month,
                            monthlyAllocation.Select(a => a.Allocation).ToList())
                    )

                }
            );

        foreach (var monthlyAllocation in monthlyAllocations)
        {
            grouping.AddEvents(
                monthlyAllocation.Key,
                new[] { monthlyAllocation.Event }
            );
        }

        return Task.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/custom_grouper_with_events_transformation.cs#L68-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-custom-grouper-with-transformation-grouper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Utilizing the `WithData()` Extension Method

Inside the `Group()` method, `WithData()` is employed to create a new type of event (`EmployeeAllocatedInMonth`) that still carries some attributes from the original event. This is essential for creating more specialized projections.

<!-- snippet: sample_view-custom-grouper-with-transformation-grouper-with-data -->
<a id='snippet-sample_view-custom-grouper-with-transformation-grouper-with-data'></a>
```cs
Key = $"{monthlyAllocation.Key.EmployeeId}|{monthlyAllocation.Key.Month:yyyy-MM-dd}",
Event = monthlyAllocation.Key.Source.WithData(
    new EmployeeAllocatedInMonth(
        monthlyAllocation.Key.EmployeeId,
        monthlyAllocation.Key.Month,
        monthlyAllocation.Select(a => a.Allocation).ToList())
)
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/CustomGroupers/custom_grouper_with_events_transformation.cs#L95-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_view-custom-grouper-with-transformation-grouper-with-data' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Read also more in the [Event transformations, a tool to keep our processes loosely coupled](https://event-driven.io/en/event_transformations_and_loosely_coupling/?utm_source=marten_docs).

## Time-Based Segmentation: Monthly Activity per Account

A common real-world pattern is segmenting a single stream's events by time period — monthly
reports, daily summaries, billing periods, etc. Multi-stream projections handle this naturally
by routing events to documents with a **composite identity key** that combines the stream ID
with a time bucket.

This example builds a `MonthlyAccountActivity` read model that summarizes deposits, withdrawals,
and fees per account per calendar month. Each document's ID is `"{accountId}:{yyyy-MM}"`:

### Events

<!-- snippet: sample_monthly_account_activity_events -->
<a id='snippet-sample_monthly_account_activity_events'></a>
```cs
public record AccountOpened(string AccountName);
public record DepositRecorded(decimal Amount);
public record WithdrawalRecorded(decimal Amount);
public record FeeCharged(decimal Amount, string Reason);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/monthly_account_activity_projection.cs#L16-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_monthly_account_activity_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Read Model

<!-- snippet: sample_monthly_account_activity_document -->
<a id='snippet-sample_monthly_account_activity_document'></a>
```cs
/// <summary>
/// Read model that summarizes account activity for a single calendar month.
/// The Id is a composite key: "{streamId}:{yyyy-MM}"
/// </summary>
public class MonthlyAccountActivity
{
    public string Id { get; set; } = "";
    public Guid AccountId { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }
    public int TransactionCount { get; set; }
    public decimal TotalDeposits { get; set; }
    public decimal TotalWithdrawals { get; set; }
    public decimal TotalFees { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/monthly_account_activity_projection.cs#L25-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_monthly_account_activity_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Projection

The key technique is `Identity<IEvent<T>>()` which gives you access to both the stream ID
(`e.StreamId`) and event metadata (`e.Timestamp`) to build the composite key:

<!-- snippet: sample_monthly_account_activity_projection -->
<a id='snippet-sample_monthly_account_activity_projection'></a>
```cs
public partial class MonthlyAccountActivityProjection : MultiStreamProjection<MonthlyAccountActivity, string>
{
    public MonthlyAccountActivityProjection()
    {
        // Route each event to a document keyed by "{accountId}:{yyyy-MM}"
        // using the stream ID (account) + event timestamp (month)
        Identity<IEvent<DepositRecorded>>(e =>
            $"{e.StreamId}:{e.Timestamp:yyyy-MM}");

        Identity<IEvent<WithdrawalRecorded>>(e =>
            $"{e.StreamId}:{e.Timestamp:yyyy-MM}");

        Identity<IEvent<FeeCharged>>(e =>
            $"{e.StreamId}:{e.Timestamp:yyyy-MM}");
    }

    public MonthlyAccountActivity Create(IEvent<DepositRecorded> e)
    {
        var (accountId, year, month) = ParseKey(e);
        return new MonthlyAccountActivity
        {
            AccountId = accountId, Year = year, Month = month,
            TransactionCount = 1, TotalDeposits = e.Data.Amount
        };
    }

    public void Apply(IEvent<DepositRecorded> e, MonthlyAccountActivity activity)
    {
        activity.TransactionCount++;
        activity.TotalDeposits += e.Data.Amount;
    }

    public MonthlyAccountActivity Create(IEvent<WithdrawalRecorded> e)
    {
        var (accountId, year, month) = ParseKey(e);
        return new MonthlyAccountActivity
        {
            AccountId = accountId, Year = year, Month = month,
            TransactionCount = 1, TotalWithdrawals = e.Data.Amount
        };
    }

    public void Apply(IEvent<WithdrawalRecorded> e, MonthlyAccountActivity activity)
    {
        activity.TransactionCount++;
        activity.TotalWithdrawals += e.Data.Amount;
    }

    public MonthlyAccountActivity Create(IEvent<FeeCharged> e)
    {
        var (accountId, year, month) = ParseKey(e);
        return new MonthlyAccountActivity
        {
            AccountId = accountId, Year = year, Month = month,
            TransactionCount = 1, TotalFees = e.Data.Amount
        };
    }

    public void Apply(IEvent<FeeCharged> e, MonthlyAccountActivity activity)
    {
        activity.TransactionCount++;
        activity.TotalFees += e.Data.Amount;
    }

    private static (Guid AccountId, int Year, int Month) ParseKey(IEvent e)
    {
        return (e.StreamId, e.Timestamp.Year, e.Timestamp.Month);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/MultiStreamProjections/monthly_account_activity_projection.cs#L45-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_monthly_account_activity_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Registration

```cs
builder.Services.AddMarten(opts =>
{
    // Register as Async for production use with the daemon
    opts.Projections.Add<MonthlyAccountActivityProjection>(ProjectionLifecycle.Async);
});
```

### How It Works

When events are appended to an account stream, the projection routes each event to a
document based on `{streamId}:{yyyy-MM}`. If three deposits happen in January and two
in February, you get two separate `MonthlyAccountActivity` documents:

- `"{accountId}:2026-01"` — 3 transactions, January totals
- `"{accountId}:2026-02"` — 2 transactions, February totals

This pattern works because `Identity<IEvent<T>>()` gives you access to:

- **`e.StreamId`** — the account's stream identity (Guid)
- **`e.Timestamp`** — the event's timestamp for time bucketing
- **`e.Data`** — the event payload for any additional routing logic

You can adapt this pattern for any time granularity (daily, weekly, quarterly) by
changing the format string in the identity expression.
