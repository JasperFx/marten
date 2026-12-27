---
description: "Recipes for Marten multi-stream projections: a single global document, date ranges, and one document per month."
---

# Multi-Stream Projection Recipes

These recipes solve common read model problems with an ordinary
[multi-stream projection](/events/projections/multi-stream-projections).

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

With [conjoined tenancy](/multi-tenancy/events) on the events, the projection's documents have to be conjoined as well,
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
`TenancyGrouping` to `AcrossTenants`, as described in [Grouping across tenants](/events/projections/multi-stream-projections#grouping-across-tenants).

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

If an event can't carry the data that picks its documents, group it with a [custom grouper](/events/projections/custom-grouping#custom-grouper) that
resolves the ids from the batch's own events first and the database second, as in
[Pattern 4](/events/projections/custom-grouping#pattern-4-batch-aware-grouper-with-in-memory-lookup-plus-db-fallback).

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
