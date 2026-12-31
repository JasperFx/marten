---
description: "Enforce consistency rules across event streams in Marten with event tags and the Dynamic Consistency Boundary pattern."
---

# Dynamic Consistency Boundary (DCB)

The Dynamic Consistency Boundary (DCB) pattern allows you to query and enforce consistency across events from multiple streams using **tags** -- strong-typed identifiers attached to events at append time. This is useful when your consistency boundary doesn't align with a single event stream.

See also [Dynamic Consistency Boundaries in Practice](https://jasperfx.net/news/dynamic-consistency-boundaries-in-practice) for how this looks in an application with Wolverine, and [DCB Got Faster in Marten 10](https://jasperfx.net/news/dcb-got-faster-in-marten-10) for the benchmarks behind the current tag storage advice.

## Concept

In traditional event sourcing, consistency is enforced per-stream using optimistic concurrency on the stream version. DCB extends this by letting you:

1. **Tag** events with one or more strong-typed identifiers
2. **Query** events across streams by those tags
3. **Aggregate** tagged events into a view (like a live aggregation, but cross-stream)
4. **Enforce consistency** at save time -- detecting if new matching events were appended since you last read

::: tip
For a worked tutorial, see [Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries) on jasperfx.net.
:::

## Registering Tag Types

Tag types are strong-typed identifiers (typically `record` types wrapping a primitive). Register them during store configuration:

<!-- snippet: sample_marten_dcb_registering_tag_types -->
<a id='snippet-sample_marten_dcb_registering_tag_types'></a>
```cs
private void ConfigureStore()
{
    StoreOptions(opts =>
    {
        opts.Events.AddEventType<StudentEnrolled>();
        opts.Events.AddEventType<AssignmentSubmitted>();
        opts.Events.AddEventType<StudentDropped>();
        opts.Events.AddEventType<StudentGraded>();

        // Register tag types -- each gets its own table (mt_event_tag_student, mt_event_tag_course)
        opts.Events.RegisterTagType<StudentId>("student")
            .ForAggregate<StudentCourseEnrollment>();
        opts.Events.RegisterTagType<CourseId>("course")
            .ForAggregate<StudentCourseEnrollment>();

        opts.Projections.LiveStreamAggregation<StudentCourseEnrollment>();
    });
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L77-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_registering_tag_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each tag type gets its own table (`mt_event_tag_student`, `mt_event_tag_course`, etc.) with a composite primary key of `(value, seq_id)`.

### Automatic Tag Type Registration

When you register a `SingleStreamProjection<TDoc, TId>` or `MultiStreamProjection<TDoc, TId>` that uses a strong-typed identifier as its `TId`, Marten will **automatically register that type as a tag type** with `ForAggregate()` pointing to `TDoc`. This means you don't need to call `RegisterTagType<TId>()` explicitly in most cases:

<!-- snippet: sample_dcb_automatic_tag_type_registration -->
<a id='snippet-sample_dcb_automatic_tag_type_registration'></a>
```cs
// The projection's TId (TicketId) is auto-registered as a tag type
opts.Projections.Add<TicketSummaryProjection>(ProjectionLifecycle.Inline);

// No need for: opts.Events.RegisterTagType<TicketId>().ForAggregate<TicketSummary>();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L17-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_automatic_tag_type_registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Auto-discovery only applies to strong-typed identifiers (e.g., `record struct TicketId(Guid Value)`). Primitive types like `Guid`, `string`, `int`, `long`, `short` and `DateOnly` are not auto-registered.

<Badge type="tip" text="10.5" /> Auto-discovery also registers the type of every [`[DcbTag]` member](#dcb-tag-attribute)
on an event type you registered with `AddEventType()`, so a tag type that is only ever used through `[DcbTag]` needs no
`RegisterTagType()` call either. It sees the event types registered when the store is built. Register the event type
explicitly, or register the tag type, if Marten would otherwise first meet the event when it is appended.

If you explicitly register a tag type before auto-discovery runs, your explicit registration takes precedence. This lets you customize the table suffix when needed:

<!-- snippet: sample_dcb_explicit_tag_type_registration_with_custom_suffix -->
<a id='snippet-sample_dcb_explicit_tag_type_registration_with_custom_suffix'></a>
```cs
// Explicit registration with custom table suffix — auto-discovery won't overwrite this
opts.Events.RegisterTagType<TicketId>("custom_ticket")
    .ForAggregate<TicketSummary>();
opts.Projections.Add<TicketSummaryProjection>(ProjectionLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L29-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_explicit_tag_type_registration_with_custom_suffix' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every discovered tag type adds a table, with its foreign key and indexes, and a parameter on `mt_quick_append_events`, whether or not you ever write a tag. If you use strong-typed identifiers but not DCB, turn auto-discovery off:

```csharp
opts.Events.AutoDiscoverTagTypes = false;
```

Explicit `RegisterTagType<T>()` calls keep working with auto-discovery off. Turning it off on an existing database leaves any tag tables already there in place, and Marten will not remove them for you.

The order of the discovered tag types is not fixed between programs, and can change with something as small as a
library upgrade. Since #6490, Marten passes the tag arrays to `mt_quick_append_events` by parameter name, so an
application whose order differs from the function's still writes each tag into its own table. Two applications that
share an event store but discover their tag types in different orders still see each other's function as a schema
difference. To pin the order, register the tag types explicitly; explicit registrations keep their call order.

### Registering Tag Types under Trimming or Native AOT

`RegisterTagType<TTag>()` discovers the primitive inside your tag type by reflecting over its
members, and closes a generic registration type at runtime. Both are unsafe under trimming and
Native AOT, so those overloads are marked `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`,
and an AOT-analyzed application sees IL2026/IL3050 warnings where it calls them. For those
applications, register the tag type with an explicit unwrapper instead. It is backed by
`TagTypeRegistration.FromUnwrapper<TTag, TInner>()` in JasperFx.Events, and needs no reflection:

<!-- snippet: sample_dcb_aot_safe_tag_type_registration -->
<a id='snippet-sample_dcb_aot_safe_tag_type_registration'></a>
```cs
// Trim- and AOT-safe: the unwrapper says how to read the stored primitive out of the tag
opts.Events.RegisterTagType<StudentId, Guid>(id => id.Value, "student")
    .ForAggregate<StudentCourseEnrollment>();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L41-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_aot_safe_tag_type_registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The second type argument is the primitive the tag table stores, typically `Guid`, `string`, `int`
or `long`. The suffix is optional and defaults to the tag type's own name, exactly as it does for
the inferring overloads — so for a tag the inferring overload could have registered, the explicit
one registers the same inner type and the same table.

If you call an inferring overload anyway and it cannot do its work, it says which line to write.
A native image that has no instantiation of `TagTypeRegistration<TTag, TInner>` — or a trimmed
image that has lost the tag's members — throws an `InvalidOperationException` while the store is
being configured, naming the registration for the tag type in question and keeping the original
failure as its inner exception:

```text
The tag type Enrollment.StudentId could not be read as a strong-typed identifier. Either it is not
a single-value wrapper, or this image was trimmed and has lost the members that say so. Naming the
inner type and how to read it needs neither:

    opts.Events.RegisterTagType<StudentId, Guid>(x => x.Value, "student");
```

That message matters because the `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` warnings only
reach an application that is itself AOT-analyzed. A store configured from inside a library gets no
warning at build time, so the runtime message is the only thing that names the fix.

[Automatic tag type registration](#automatic-tag-type-registration) uses the inferring path too. It
cannot throw — it runs while the store initializes, and a tag type is not worth refusing to start
over — so it logs a warning naming the same line, including the projection's `ForAggregate<T>()`.
Under Native AOT, register those identity types explicitly as well rather than relying on it.

::: warning
An empty table suffix is refused. `mt_event_tag_` is a real table name, so `RegisterTagType<T>("")`
used to be accepted and would put every tag type registered that way into one shared table. Pass a
suffix, or `null` for the tag type's own name.
:::

A suffix keeps its case. `RegisterTagType<CourseId>("Course")` creates the table `"mt_event_tag_Course"`, and Marten
quotes that name everywhere it uses the table. Before the fix for #6489, every tagged append and tag query against such a
table failed with `42P01: relation "mt_event_tag_course" does not exist`.

### Tag Type Requirements

Tag types should be simple wrapper records around a primitive value:

<!-- snippet: sample_marten_dcb_tag_type_definitions -->
<a id='snippet-sample_marten_dcb_tag_type_definitions'></a>
```cs
// Strong-typed tag identifiers
public record StudentId(Guid Value);
public record CourseId(Guid Value);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L16-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_tag_type_definitions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Supported inner value types: `Guid`, `string`, `int`, `long`, `short` and, since 10.5, `DateOnly`. Each tag type gets a
tag table whose `value` column has the matching PostgreSQL type (`uuid`, `text`, `integer`, `bigint`, `smallint`,
`date`).

Any other inner type is refused where the tag type is registered: `RegisterTagType<TTag>()`, `RegisterTagType<TTag>(tableSuffix)`
and `RegisterTagType<TTag, TInner>(unwrapper)` all throw an `InvalidOperationException` while the store is
being configured. A tag type registered some other way is refused when the `DocumentStore` is built. Earlier versions
accepted such a tag and only refused it when its tag table was built, usually at host start:

```text
Unsupported tag value type 'DateTime' for tag type 'HotelManagement.BookingMoment'. Supported types: String, Guid,
Int32, Int64, Int16, DateOnly. A tag table keeps the tag's inner value in a column of that type, so wrap one of them
instead.
```

[Automatic tag type registration](#automatic-tag-type-registration) never throws, so an aggregate identity that wraps
an unsupported type is not registered as a tag type, and the store logs a warning with the same message.

#### A Day as a Tag <Badge type="tip" text="10.5" /> {#date-only-tags}

A day is a natural DCB key: a room's bookings for a night, or a team's capacity for a shift. Wrap a `DateOnly`:

<!-- snippet: sample_dcb_date_only_tag -->
<a id='snippet-sample_dcb_date_only_tag'></a>
```cs
// A day as a DCB tag: a date column in its tag table
public readonly record struct BookingDay(DateOnly Value);

public record DayRoomBooked(string Guest, [property: DcbTag] BookingDay Day);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/date_only_tags.cs#L19-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_date_only_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A `DateOnly` tag value is stored in a `date` column in `DcbStorageMode.TagTables`. Wherever it has to be text, it is
written as `yyyy-MM-dd`, whatever the culture of the process or the session's PostgreSQL `DateStyle`. That covers the
quick append function's arrays, `hstore` tags in `DcbStorageMode.HStore`, the DCB consistency check's keys,
[tag value listing](#listing-a-tags-values) and the tags read back with `QueryByTagsAsync(query, includeTags: true)`.
Two processes with different cultures that tag the same day lock the same key, and the consistency check sees each
other's appends. Listing a tag's values returns days in date order in both storage modes, and a `Prefix` of `2026-12`
selects a month.

`DateOnly.MinValue` (`0001-01-01`) and `DateOnly.MaxValue` (`9999-12-31`), the usual "no start" and "no end", are
stored as those days in every append mode and in `BulkInsertEventsAsync`, never as PostgreSQL's `-infinity` or
`infinity`, and every tag read finds them. In Marten 10.7 and earlier a **Rich** append stored them as `-infinity` and `infinity`
(Npgsql's default for those two values), and the tag reads missed what a **Quick** append stored. A tag read of either
day also matches the infinity, so rows written by an older version are still found and nothing has to be migrated.

`DateTime` and `DateTimeOffset` are still not supported, because the same instant has more than one text form. The list
of supported inner types is JasperFx's `TagValueCodec.SupportedValueTypes`.

Tags work with both **Rich** and **Quick** append modes (the default is `QuickWithServerTimestamps`). In Rich mode, tags are inserted using pre-assigned sequence numbers. In Quick mode, the `mt_quick_append_events` function writes the tags in the same call that inserts the events: one array parameter per registered tag type with `DcbStorageMode.TagTables`, or one `hstore[]` with `DcbStorageMode.HStore`. Those arrays carry one value of each tag type per event, so with `TagTables`, any further values of the same type on one event are written as follow-up tag rows, found by the event's id. A `StartStream` that does not go through the function (`EventAppendMode.Quick`, archived stream partitioning or strict stream identity) writes all of its tags with follow-up statements found by event id.

## Tagging Events

Use `BuildEvent` and `WithTag` to attach tags before appending:

<!-- snippet: sample_marten_dcb_tagging_events -->
<a id='snippet-sample_marten_dcb_tagging_events'></a>
```cs
var enrolled = theSession.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
enrolled.WithTag(studentId, courseId);
theSession.Events.Append(streamId, enrolled);
await theSession.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L113-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_tagging_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Events can have multiple tags of different types. Tags are persisted to their respective tag tables in the same transaction as the event.

A tag has to be of a registered tag type. Since 10.0, `WithTag()` with a type you never registered throws when the
event is appended, instead of saving the event and silently dropping a tag the store has nowhere to put.

### Tag Rules <Badge type="tip" text="9.30" /> {#tag-rules}

Tagging every event at its call site is a rule nothing enforces, and a forgotten tag is not an error to a
tag query -- it is simply absent from the answer. A tag rule states the rule once, and Marten applies it
wherever the event is built:

<!-- snippet: sample_dcb_tag_rules -->
<a id='snippet-sample_dcb_tag_rules'></a>
```cs
opts.Events.RegisterTagType<InvoiceId>("invoice");
opts.Events.RegisterTagType<LineId>("line");

// Declared on an interface, so it reaches every event that belongs to an invoice
opts.Events.TagWith<IInvoiceEvent>(e => new InvoiceId(e.Invoice));
opts.Events.TagWith<LineInvoiced>(e => new LineId(e.Line));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L52-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This closes the two gaps that [tag inference](#tag-routing) leaves open. Inference matches a property by
its *type*, so an event that names its identifiers as `Guid` or `string` can never be inferred, and it only
runs on the `IEventBoundary` path. A rule applies to ordinary appends, `StartStream`, aggregate handlers
and bulk inserts alike, because it runs where the event is built.

Rules compose the way you would expect:

- returning `null` leaves the event untagged;
- a rule declared on a base type or interface applies to every event assignable to it;
- several rules may contribute different tag types to one event;
- a tag type already on the event is left alone, so a rule never fights an explicit `WithTag` -- and never
  adds a second value of one tag type, which HStore mode refuses.

A rule that produces a tag type you never registered throws, rather than writing an event whose tag no
query can ever match.

#### Typed Tag Rules <Badge type="tip" text="10.0" /> {#typed-tag-rules}

Give `TagWith` a second type argument, the tag type the rule produces, and it tags the event exactly the same
way:

<!-- snippet: sample_marten_typed_dcb_tag_rules -->
<a id='snippet-sample_marten_typed_dcb_tag_rules'></a>
```cs
// The second type argument is the tag type the rule produces
opts.Events.TagWith<IInvoiceEvent, InvoiceId>(e => new InvoiceId(e.Invoice));
opts.Events.TagWith<LineInvoiced, LineId>(e => new LineId(e.Line));

// A struct tag type works too, and null still leaves the event untagged
opts.Events.TagWith<InvoiceRaised, InvoiceTermId>(e =>
    e.Amount == 0m ? null : new InvoiceTermId(e.Invoice));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/declarative_event_tag_rules.cs#L207-L217' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_typed_dcb_tag_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Prefer the typed form. An untyped rule returns `object`, so nothing outside the rule knows which tag it adds
until it runs. A typed rule declares its tag type, so `EventRegistry.TagTypesFromRules(eventType)` can list it
(counting rules declared on base types and interfaces), and an Event Model, Wolverine's `describe-event-model`
for one, can report the tag on the event the same way it reports a `[DcbTag]` member. `TagEventsBy()` below
can't declare its tag types, so an Event Model won't show the tags it adds.

When an application already owns a single place that knows what an event is about, hand that over whole
instead of restating it as one registration per tag type:

<!-- snippet: sample_dcb_tag_events_by -->
<a id='snippet-sample_dcb_tag_events_by'></a>
```cs
opts.Events.TagEventsBy(data => data switch
{
    LineInvoiced e => [new InvoiceId(e.Invoice), new LineId(e.Line)],
    IInvoiceEvent e => [new InvoiceId(e.Invoice)],
    _ => Array.Empty<object>()
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L66-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_events_by' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Return an empty sequence to leave an event untagged. The rule receives the event body: the stream is
assigned after the event is built, so it is not available here.

### Tag Members with `[DcbTag]` <Badge type="tip" text="10.0" /> {#dcb-tag-attribute}

When the identifiers are already members of the event, of the tag types themselves, mark them with `[DcbTag]` and
leave out the rule:

<!-- snippet: sample_dcb_tag_members -->
<a id='snippet-sample_dcb_tag_members'></a>
```cs
public record StudentEnrolledInCourse(
    [property: DcbTag] EnrollmentStudentId Student,
    [property: DcbTag] EnrollmentCourseId Course,
    string Note);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_tag_members_across_storage_modes.cs#L21-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_tag_members' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`DcbTagAttribute` lives in `JasperFx.Events`, so the same event types carry their tags on Marten, Polecat and Fisher.
It goes on properties and fields; a record's positional parameter needs the `property:` target, as above. Like a rule,
a `[DcbTag]` member applies wherever Marten builds the event, bulk inserts included. A member whose value is `null`
adds no tag. Since 10.5, [automatic tag type registration](#automatic-tag-type-registration) registers the member's
type for an event type registered with `AddEventType()`. Otherwise register the tag type as usual, or the event throws
when it is built, whatever the member's value.

The tags on an event come from three places, applied in this order, and each one leaves alone a tag type the event
already carries:

1. explicit `WithTag()` calls,
2. `[DcbTag]` members, base types' first,
3. tag rules, in the order they were registered.

The attribute, the generated readers behind it and the rules are shared with Polecat and Fisher. JasperFx's
[DCB tags](https://shared-libs.jasperfx.net/events/dcb-tags) page covers them in more detail.

## Projections Grouped by Tags

A multi-stream projection can group its events by a tag type with `IdentityFromTag<TTag>()`. See
[A Projected Document per Tag Value](#projecting-by-tag) below for an example, and
[Grouping Multi-Stream Projections by Tags](/events/projections/grouping-by-tags) for the rest.

## Querying Events by Tags

Use `EventTagQuery` to build a query, then execute it with `QueryByTagsAsync`:

<!-- snippet: sample_marten_dcb_query_by_single_tag -->
<a id='snippet-sample_marten_dcb_query_by_single_tag'></a>
```cs
var query = new EventTagQuery().Or<StudentId>(studentId);
var events = await theSession.Events.QueryByTagsAsync(query);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L120-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_query_by_single_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Multiple Tags (OR)

<!-- snippet: sample_marten_dcb_query_multiple_tags_or -->
<a id='snippet-sample_marten_dcb_query_multiple_tags_or'></a>
```cs
// Query for either student
var query = new EventTagQuery()
    .Or<StudentId>(student1)
    .Or<StudentId>(student2);

var events = await theSession.Events.QueryByTagsAsync(query);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L146-L153' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_query_multiple_tags_or' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Filtering by Event Type

<!-- snippet: sample_marten_dcb_query_by_event_type -->
<a id='snippet-sample_marten_dcb_query_by_event_type'></a>
```cs
// Query only AssignmentSubmitted events for this student
var query = new EventTagQuery()
    .Or<AssignmentSubmitted, StudentId>(studentId);

var events = await theSession.Events.QueryByTagsAsync(query);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L173-L179' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_query_by_event_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Events are always returned ordered by sequence number (global append order).

### Tags in a LINQ Where() {#has-tag-in-linq}

`HasTag<TTag>(value)` filters a LINQ query over raw events, such as `session.Events.QueryAllRawEvents()`, to the
events that carry that tag value. It goes in the same `Where()` as the other event predicates, such as the event type,
the timestamp or the stream:

<!-- snippet: sample_dcb_has_tag_in_where -->
<a id='snippet-sample_dcb_has_tag_in_where'></a>
```cs
// "Alice's events, but only the enrollments" — the tag predicate AND a normal event predicate.
var events = await theSession.Events.QueryAllRawEvents()
    .Where(e => e.HasTag<StudentId>(alice) && e.EventTypesAre(typeof(StudentEnrolled)))
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_tag_linq_where_tests.cs#L73-L78' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_has_tag_in_where' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`&&` of several `HasTag()` calls requires every tag. `TTag` must be a registered tag type, or the query throws
`InvalidOperationException`. For tags combined with `||`, use `EventTagQuery` and `QueryByTagsAsync` as shown above.
`HasTag()` works with both [storage modes](#storage-modes).

::: tip
The read-only tag queries, `QueryByTagsAsync`, `AggregateByTagsAsync` and `EventsExistAsync`, are on
`IQuerySession.Events` as well as on `IDocumentSession.Events`, so a read-only endpoint can call them
through a query session. `FetchForWritingByTags` needs a document session.
:::

### In a Batch Query <Badge type="tip" text="10.2" /> {#tag-queries-in-a-batch}

The read-only tag queries are in the [batch query](/documents/querying/batched-queries) API too, so they can share a
round trip with other loads, from a query session or a document session:

```cs
var batch = session.CreateBatchQuery();
var events = batch.Events.QueryByTags(new EventTagQuery().Or<StudentId>(studentId));
var enrollment = batch.Events.AggregateByTags<StudentCourseEnrollment>(
    new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId));
var exists = batch.Events.EventsExist(new EventTagQuery().Or<CourseId>(courseId));
await batch.Execute();
```

They read what `QueryByTagsAsync` and `AggregateByTagsAsync` read. Unlike `batch.Events.FetchForWritingByTags<T>()`,
they add nothing for `SaveChangesAsync()` to check. The batch has no `includeTags` overload.

### Reading Each Event's Tags <Badge type="tip" text="10.0" /> {#reading-each-events-tags}

An event read back from the store has a null `IEvent.Tags` by default, even one a tag query selected. Ask for the tags
and every returned event carries **all** of its tags, not only the one that selected it
([#6210](https://github.com/JasperFx/marten/issues/6210)):

```cs
// Every event tagged with the course, each with its student and course tags
var events = await session.Events.QueryByTagsAsync(
    new EventTagQuery().Or<CourseId>(courseId), includeTags: true);

// The same flag on the general event query, with or without a tag filter
var page = await ((IReadOnlyEventStore)session.Events).QueryEventsAsync(new EventQuery
{
    TagConditions = spec,
    IncludeTags = true
});
```

`Tags` is then never null: an event with no tags carries an empty list. A null `Tags` means the tags weren't asked for.
Marten reads them in one more query per page, by the page's sequences, through the same reader the async daemon uses
for [projections grouped by tags](/events/projections/grouping-by-tags): the `tags` column in `HStore` mode, or one
statement probing every tag table's `seq_id` index in `TagTables` mode. It stays inside the event's tenant under
conjoined tenancy and per-tenant partitioning. A read that doesn't ask pays nothing.

The `includeTags` overload of `QueryByTagsAsync` is on `IDocumentSession.Events`. `EventQuery.IncludeTags` works through
any session.

## Aggregating by Tags

Build an aggregate from tagged events, similar to `AggregateStreamAsync` but across streams. First define an aggregate that applies the tagged events:

<!-- snippet: sample_marten_dcb_aggregate -->
<a id='snippet-sample_marten_dcb_aggregate'></a>
```cs
// Aggregate for DCB
public class StudentCourseEnrollment
{
    public Guid Id { get; set; }
    public string StudentName { get; set; } = "";
    public string CourseName { get; set; } = "";
    public List<string> Assignments { get; set; } = new();
    public bool IsDropped { get; set; }

    public void Apply(StudentEnrolled e)
    {
        StudentName = e.StudentName;
        CourseName = e.CourseName;
    }

    public void Apply(AssignmentSubmitted e)
    {
        Assignments.Add(e.AssignmentName);
    }

    public void Apply(StudentDropped e)
    {
        IsDropped = true;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L35-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Then aggregate across streams by tag query:

<!-- snippet: sample_marten_dcb_aggregate_by_tags -->
<a id='snippet-sample_marten_dcb_aggregate_by_tags'></a>
```cs
var query = new EventTagQuery()
    .Or<StudentId>(studentId)
    .Or<CourseId>(courseId);

var aggregate = await theSession.Events.AggregateByTagsAsync<StudentCourseEnrollment>(query);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L200-L206' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_aggregate_by_tags' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Returns `null` if no matching events are found.

### A Projected Document per Tag Value <Badge type="tip" text="10.0" /> {#projecting-by-tag}

`AggregateByTagsAsync()` builds the aggregate from scratch every time you ask for it. If you'd rather keep that view
around as a stored document, write a multi-stream projection and group it by the tag with `IdentityFromTag<TTag>()`.
Every event that carries a `TTag` tag goes to the document whose identity is that tag's value, whatever stream the event
was appended to.

Here's a little library. Every loan and every fine is its own stream, and every event says which member it's about:

<!-- snippet: sample_identity_from_tag_events -->
<a id='snippet-sample_identity_from_tag_events'></a>
```cs
// The tag type: a strong-typed identifier wrapping one value
public record MemberId(Guid Value);

// Every event that's about a library member says which one
public interface IMemberEvent
{
    Guid Member { get; }
}

// Each loan is its own stream
public record BookBorrowed(Guid Member, string Title): IMemberEvent;
public record BookReturned(Guid Member, string Title): IMemberEvent;

// And so is each fine
public record FineIssued(Guid Member, decimal Amount): IMemberEvent;
public record FinePaid(Guid Member, decimal Amount): IMemberEvent;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L17-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the tag type, and add a [tag rule](#tag-rules) so that every member event gets tagged with its member when it's
built. Nobody has to remember to call `WithTag()`:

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

The projection only has to say which tag type it groups by:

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

Now append events to as many streams as you like. The tag rule does the tagging, and the projection collects each
member's events into one `MemberActivity` document:

<!-- snippet: sample_identity_from_tag_appending_across_streams -->
<a id='snippet-sample_identity_from_tag_appending_across_streams'></a>
```cs
await using var session = theStore.LightweightSession();

// Alice borrows two books and returns one. Every loan is a separate stream
var dune = session.Events.StartStream(new BookBorrowed(alice, "Dune")).Id;
session.Events.StartStream(new BookBorrowed(alice, "Emma"));
session.Events.Append(dune, new BookReturned(alice, "Dune"));

// Bob borrows one book, and runs up a fine that he pays half of
session.Events.StartStream(new BookBorrowed(bob, "Ulysses"));
var fine = session.Events.StartStream(new FineIssued(bob, 4m)).Id;
session.Events.Append(fine, new FinePaid(bob, 2m));

// No explicit WithTag() anywhere: the tag rule tagged every event
await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L115-L132' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_appending_across_streams' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A `TagEventsBy()` rule feeds the projection just the same:

<!-- snippet: sample_identity_from_tag_with_tag_events_by -->
<a id='snippet-sample_identity_from_tag_with_tag_events_by'></a>
```cs
opts.Events.RegisterTagType<MemberId>("member");

// The same tags, from one place that knows what every event is about
opts.Events.TagEventsBy(data => data switch
{
    IMemberEvent e => [new MemberId(e.Member)],
    _ => Array.Empty<object>()
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L99-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_identity_from_tag_with_tag_events_by' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The projection can run `Inline` or `Async`. Marten stores the tags with the events, and `IdentityFromTag()` tells the
async daemon to read them back, so the daemon and a rebuild group the events exactly the way the inline projection did:

<!-- snippet: sample_rebuilding_an_identity_from_tag_projection -->
<a id='snippet-sample_rebuilding_an_identity_from_tag_projection'></a>
```cs
// The daemon reads each event's stored tags back from the tag tables,
// and groups the events again by member
await daemon.RebuildProjectionAsync<MemberActivityProjection>(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/identity_from_tag_documentation_samples.cs#L203-L209' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_an_identity_from_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to know:

- Register the tag type with `RegisterTagType()`. Marten only stores tags of a registered type, and the async daemon
  and rebuilds can only group by what was stored.
- The projection's identity is either the value the tag wraps (`Guid` here) or the tag type itself. The tag type can only
  be the identity if it's a valid [strong-typed identifier](/documents/identity#strong-typed-identifiers) for a
  document, which means a `struct`. In that case Marten registers the tag type for you from the projection.
- An event tagged with two values of the tag type goes to both documents.
- An event with no tag of that type isn't applied to any document, even if the projection has an `Apply()` method for it.

Grouping by a tag also lets the daemon park, replay and rebuild one document at a time. See
[Grouping Multi-Stream Projections by Tags](/events/projections/grouping-by-tags).

### One Document per Tag Value with `SingleTagProjection` <Badge type="tip" text="10.2" /> {#single-tag-projection}

When a projection's only grouping is a tag, `SingleTagProjection<TDoc, TTag, TId>` (keyed by the value the tag wraps) or
`SingleTagProjection<TDoc, TTag>` (keyed by the tag itself) says so in one line. It is a `MultiStreamProjection` whose
constructor declares `IdentityFromTag<TTag>()` for you, so everything above applies: the tag type has to be registered,
an event tagged with several values folds into each of their documents, an event with no tag of that type reaches no
document, and the async daemon can park, replay and rebuild one document by its tag. It is the form for a tag whose events
are spread over many streams, such as a room number; a tag whose value is a stream's identity is better served by a
[stream-identity tag](#stream-identity-tags) and a single-stream projection.

<!-- snippet: sample_marten_single_tag_projection -->
<a id='snippet-sample_marten_single_tag_projection'></a>
```cs
// A room's events are spread over many streams: bookings, cleanings, repairs
public record RoomBooked(int Nights);
public record RoomCleaned;
public record RoomRetired;

public class Room
{
    public int Id { get; set; }
    public int Nights { get; set; }
    public int Cleanings { get; set; }
}

// One Room document per RoomNumber tag value, keyed by the int the tag wraps
public partial class RoomProjection: SingleTagProjection<Room, RoomNumber, int>
{
    public Room Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, Room room) => room.Nights += e.Nights;

    public void Apply(RoomCleaned e, Room room) => room.Cleanings++;

    public bool ShouldDelete(RoomRetired e) => true;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L18-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A self-aggregating document marked `[AggregateByTag(typeof(TTag))]` and registered with `Snapshot<T>()` is the same
projection with no projection class, and `Advanced.RebuildSingleTagAsync<T>(tagValue)` rebuilds one tag value's document.
Registration, the inline and async lifecycles, `[AggregateByTag]` documents, composites, rebuilding one tag value and the
limits are all in [Single Tag Projections](/events/projections/single-tag-projections).

### Identity-less Boundary Aggregates

`StudentCourseEnrollment` above carries a single-stream `Id`, so it doubles as an ordinary aggregate. A **pure boundary aggregate** has no single-stream identity at all — it exists only as the projection of the events selected by a tag query, spanning many streams. Mark such a type with `[BoundaryAggregate]` so the source generator still emits a dispatcher for it even though it has no `Id` property and no `[AggregateIdentity]`, or let the generator infer it from how you use it (see [Inferred Boundary Aggregates](#inferred-boundary-aggregates) below):

<!-- snippet: sample_marten_dcb_boundary_aggregate -->
<a id='snippet-sample_marten_dcb_boundary_aggregate'></a>
```cs
// A *pure* DCB boundary aggregate: Apply methods, but no single-stream identity
// (no Id property, no [AggregateIdentity]). It spans multiple streams by tag, so
// the only thing that makes the source generator emit an evolver for it is the
// [BoundaryAggregate] marker. See marten#4510 / jasperfx#324.
[BoundaryAggregate]
public class SubscriptionState
{
    public int EnrollmentCount { get; set; }
    public int ProgressCount { get; set; }

    public void Apply(Enrolled _) => EnrollmentCount++;
    public void Apply(ProgressRecorded _) => ProgressCount++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_boundary_aggregate_fetch_for_writing_tests.cs#L22-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_boundary_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register its tag types with `RegisterTagType<...>()`, and do **not** add a `LiveStreamAggregation<T>()` / `Snapshot<T>()` registration, since those require a stream identity. `AggregateByTagsAsync<T>` and `FetchForWritingByTags<T>` take the aggregate type as their type argument, so they work against the boundary aggregate whether or not any tag type names it.

`ForAggregate<T>()` isn't required to read or decide by tags. What it decides is which stream an event appended through the boundary lands on: the stream named by the first `ForAggregate` tag, or a new stream for every event when no tag has one. See [Tag Routing](#tag-routing).

### Inferred Boundary Aggregates <Badge type="tip" text="10.5.1" /> {#inferred-boundary-aggregates}

The `[BoundaryAggregate]` marker isn't needed when the aggregate's own assembly uses the type as a boundary. The
JasperFx source generator (JasperFx 3.34) treats an identity-less aggregate as a boundary aggregate when that assembly
calls `FetchForWritingByTags<T>()` or `AggregateByTagsAsync<T>()` with it, takes an `IEventBoundary<T>` parameter, or
uses it as a Wolverine `[DcbModel]`, `[BoundaryModel]` or `[ReadDcbModel]`:

<!-- snippet: sample_marten_dcb_inferred_boundary_aggregate -->
<a id='snippet-sample_marten_dcb_inferred_boundary_aggregate'></a>
```cs
// A boundary aggregate with no [BoundaryAggregate] marker and no identity. The
// FetchForWritingByTags<SeatCount>() and AggregateByTagsAsync<SeatCount>() calls
// below, in this same assembly, are what make the source generator treat it as one
// (jasperfx#1454, marten#6362).
public class SeatCount
{
    public int Reserved { get; set; }

    public void Apply(SeatReserved _) => Reserved++;
    public void Apply(SeatReleased _) => Reserved--;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_inferred_boundary_aggregate_tests.cs#L20-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_inferred_boundary_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Marten asks JasperFx's `BoundaryAggregates.IsBoundaryAggregate(type)` which types those are, so an inferred boundary
aggregate is fetched exactly like one marked `[BoundaryAggregate]`. Before 10.5.1 Marten looked for the attribute
alone, and an inferred one failed with `InvalidProjectionException` ("No source-generated dispatcher found ... keyed
on the identity type string") ([#6362](https://github.com/JasperFx/marten/issues/6362)).

::: warning
Without the marker or a use the generator can see, an identity-less aggregate gets no source-generated dispatcher and `FetchForWritingByTags<T>` throws `InvalidProjectionException` ("No source-generated dispatcher found"). This is deliberate: a no-`Id` aggregate is far more often a forgotten identity than an intended boundary aggregate. The generator only sees uses in the aggregate's **own** assembly, so a boundary aggregate used only from another assembly still needs `[BoundaryAggregate]` (the generator's JFXEVT022 warning points this out). The aggregate's assembly must reference the `JasperFx.Events.SourceGenerator` analyzer.
:::

## Fetch for Writing (Consistency Boundary)

`FetchForWritingByTags` loads the aggregate and establishes a consistency boundary. At `SaveChangesAsync` time, Marten checks whether any new events matching the query have been appended since the read, throwing `DcbConcurrencyException` if so:

<!-- snippet: sample_marten_dcb_fetch_for_writing_by_tags -->
<a id='snippet-sample_marten_dcb_fetch_for_writing_by_tags'></a>
```cs
// Fetch for writing
await using var session2 = theStore.LightweightSession();
var query = new EventTagQuery().Or<StudentId>(studentId);
var boundary = await session2.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

// Read current state
var aggregate = boundary.Aggregate; // may be null if no events yet
var lastSequence = boundary.LastSeenSequence;

// Append via boundary
var assignment = session2.Events.BuildEvent(new AssignmentSubmitted("HW1", 95));
assignment.WithTag(studentId, courseId);
boundary.AppendOne(assignment);

// Save -- will throw DcbConcurrencyException if another session
// appended matching events after our read
await session2.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L226-L244' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_fetch_for_writing_by_tags' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The appended event goes to a stream that Marten picks from its tags. Here that is the student's stream, because
`StudentId` was registered with `ForAggregate`. See [Tag Routing](#tag-routing).

### Handling Concurrency Violations

<!-- snippet: sample_marten_dcb_handling_concurrency -->
<a id='snippet-sample_marten_dcb_handling_concurrency'></a>
```cs
try
{
    await session1.SaveChangesAsync();
}
catch (DcbConcurrencyException ex)
{
    // Reload and retry -- the boundary's tag query had new matching events
    // ex.Query -- the original tag query
    // ex.LastSeenSequence -- the sequence at time of read
    // ex.ConflictingTags -- the tag values of the query that moved
    // ex.ConflictingSequence, ex.ConflictingEventType -- the first event that moved them
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L281-L294' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_handling_concurrency' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Since Marten 10, the exception says where the boundary moved, not only that it did
([#6209](https://github.com/JasperFx/marten/issues/6209)). A boundary is usually the OR of several tag values, a course
and a student say, and the question on a failed command is which of them moved:

- `ConflictingTags` lists the tag values of your query that a later append carried, so "the course moved, the student
  didn't" reads as a single `CourseId` here. Marten knows this from the side-table rows that failed the check, so it
  costs nothing.
- `ConflictingSequence` is the lowest sequence after `LastSeenSequence` of an event carrying one of those tag values, and
  `ConflictingEventType` is that event's type name.
- `Message` carries all three, for example
  `DCB consistency violation: an event matching CourseId { Value = 7f3c... } (course_capacity_changed, sequence 48211) was appended after sequence 48190`,
  because a dead letter or a log line keeps only the exception's type and message.

Only a save that lost pays for this. Marten looks the event up after the save's transaction has rolled back, on a
connection of its own, and a successful save runs exactly the statements it did before. If the lookup fails, you get
the exception without the details rather than a different error.

::: tip
The consistency check only detects events appended **after the read that carry a tag value the query reads**. Events appended to unrelated tags or streams never cause a violation, and neither does another boundary's save that appends nothing carrying one of those tag values. Since Marten 10 the check also honours the event types a condition names with `AndEventsOfType`: an event of a type the query does not select does not conflict. See [scoping conflicts by event type](#scoping-conflicts-by-event-type).
:::

### How the boundary check serializes <Badge type="tip" text="9.4" /> {#how-the-boundary-check-serializes}

::: warning Upgrading from 9.3 or earlier
Marten 9.4 added a new schema object — `mt_dcb_tag_version` — to fix [#4591](https://github.com/JasperFx/marten/issues/4591). Deployments with `AutoCreate.None` must run `db-patch` / `db-apply` before deploying 9.4. See [Migration Guide → 9.4 schema migration](/migration-guide#required-schema-migration-dcb-tag-version-side-table).
:::

Internally, `FetchForWritingByTags` records the captured version of every tag value referenced by the query in a side table (`mt_dcb_tag_version`, one row per `(tag_table, tag_value, tenant_id)`). A version moves when an event carrying that tag value is appended, or deleted by `TombstoneStream`: every save that appends a tagged event — boundary or otherwise — moves the row of each tag value its events carry, and a tombstone moves the rows of the tag values its deleted events carried, so a boundary that read them conflicts. Archiving or un-archiving a stream moves the rows of its tag values too, because a tag read leaves archived events out, and so does `AssignTagWhere` for the tag it assigns. Those three create a row for a tag that has none. `DeleteSingleEventStreamAsync` does what a tombstone does. That's what keeps a plain `session.Events.Append(streamId, taggedEvent)` from silently committing past an in-flight boundary fetch held by another session.

An event that an asynchronous projection raises through [side effects](/events/projections/side-effects) moves the rows of
its tag values too, in the transaction of the projection's batch. Before Marten 10.8 it didn't, so a boundary that had
read those tag values could still save.

Under conjoined tenancy, a row belongs to the tenant of the events. An append made through `session.ForTenant("red")`
moves `red`'s rows, the same rows a session opened for `red` moves. A boundary fetched through
`session.ForTenant("red").Events.FetchForWritingByTags(...)` reads `red`'s rows, and they are checked when the parent
session saves. Before the fix for #6484, both used the tenant of the session that saved, so a conflicting append made or
fetched through `ForTenant` could commit. The tags themselves had the same problem (#6486): they were written under the
saving session's tenant, and an event's second tag of one type could be lost.

When the events are not conjoined, every row belongs to `*DEFAULT*`, whatever tenant id the session was opened with. A
tag read returns the same events for every tenant id then, so the rows have to be shared too. Before the fix for #6485
they were keyed by the session's tenant id, and two sessions opened for different tenant ids could read the same events
through a boundary, both append, and both commit. A store written before that fix keeps its rows under those tenant ids,
and they are no longer read. A boundary that finds no row for a tag still conflicts with an append made since the read,
because that append creates the row. During a rolling deployment, though, a node still running the previous release
moves only the row of its own session's tenant id, so a boundary read on an upgraded node does not see its appends,
and the other way round. If your sessions use more than one tenant id with single tenanted events and you rely on DCB
boundaries, upgrade every node before relying on them again.

Every new version comes from one sequence per schema, `mt_dcb_tag_version_sequence`, so a value never repeats, even on a row that was deleted and created again. That is what lets a tombstone delete rows (see [what a tombstone erases](#what-a-tombstone-erases)). The version is not a count of commits. The sequence starts above anything a Marten 9 row could have counted up to, and rows written before keep their values until the next append moves them.

At `SaveChangesAsync` time a boundary save emits one statement per captured row that locks the row and checks it still holds the captured version (`… WHERE version = $captured RETURNING 1`). A boundary that saw no row may create it; one that saw a row and finds it gone has lost. For a row the save's own events do not carry, the update leaves the version as it is: the statement exists to **lock** the row and **compare** it. The row-level lock plus the captured-version predicate is the serialization point. Two concurrent boundary saves over the same tag value take turns; the second waits for the first to commit and then compares against the committed row, so it fails with `DcbConcurrencyException` only if the first appended an event carrying that tag value. This works at PostgreSQL's default `READ COMMITTED` isolation; no `SERIALIZABLE`, no advisory locks.

The rows a save checks and the rows its events bump are locked together, in one sorted order, so two saves that each check a tag value the other one appends to cannot deadlock: one of them commits, and the other fails with `DcbConcurrencyException`.

::: tip Changed in 9.60
Before 9.60 the check also bumped every row it read. Two boundaries reading the same tag value therefore always conflicted, even when neither appended anything the other reads, and two saves that each read a tag the other appended to could deadlock instead of failing cleanly ([#5887](https://github.com/JasperFx/marten/issues/5887)). If you relied on a boundary save invalidating every concurrent boundary over the same tag value, append an event carrying that tag value.
:::

A save asserts each row once, however many boundaries named it. Fetching one query twice on a session, or fetching two queries that overlap on a tag value, is not a conflict with itself as long as both reads saw the same version. If the row moved between the two reads, the older read is already stale, and the save throws `DcbConcurrencyException`.

A boundary that decides there is **nothing to append** is not a save at all as far as the side table is concerned. The check guards an append, so a session that fetches a boundary and then calls `SaveChangesAsync()` without appending anything leaves `mt_dcb_tag_version` exactly as it found it, and never throws `DcbConcurrencyException` — even if another session moved the boundary in the meantime. Two sessions can reach the same "nothing to do" conclusion about one boundary and both commit, and a no-op decision never invalidates a concurrent session that does have events to append. The boundary is released by that commit: to act on it afterwards, fetch it again.

The side table grows with **distinct boundary-tag values**, not with event volume — the same `StudentId` or `CourseId` reuses its row across every save. Only `TombstoneStream` and `DeleteSingleEventStreamAsync` delete rows, as described below. Avoid using ephemeral or one-shot values as DCB tags if you want to keep the table compact.

### What a tombstone erases

A tag can be personal data, and `mt_dcb_tag_version` holds the value as text. So `TombstoneStream` deletes the row of every tag on the stream that no other stream in the tenant carries, in the same transaction as the events. Once a tombstone commits, nothing in `mt_event_tag_*` or `mt_dcb_tag_version` holds a value only that stream carried.

- **A tag another stream carries keeps its row.** Its version moves instead. An archived stream counts as carrying its tags, because its events are still stored.
- **The per-event-type versions go by the same rule**, whatever `DcbConflictScope` is set to.
- **A tombstone never creates a row.** A tag can have events and no row, for example events written before Marten 9.4, or tags added with `AssignTagWhere` before Marten 10.
- **A boundary still can't save through it.** A boundary that captured a version finds the row moved or gone. A boundary that read events under a tag with no row has nothing to lose against, so its save counts the events it read again, and throws `DcbConcurrencyException` if some are gone. That costs one more statement, only on such a save.
- **A concurrent append isn't lost.** The tombstone takes the rows in a statement of its own before it checks for other streams, so it sees an append that held the row, or the append creates the row again with a new version.

What it doesn't do:

- **Compaction doesn't erase.** It deletes events without touching `mt_dcb_tag_version`, so a tag that only compacted events carried keeps its row, and a later tombstone can't find it.
- **Archiving isn't erasure.** The events stay, and so do the rows. Their versions move.
- **It doesn't look outside the tag tables.** A value copied into a projected document is yours to remove.
- **Rows left by older versions stay.** Marten 9 and the 10.0 alphas never deleted rows. To find the rows of a tag type `x` that no event carries:

```sql
-- DcbStorageMode.TagTables (under conjoined tenancy add: and t.tenant_id = v.tenant_id)
select v.* from my_schema.mt_dcb_tag_version v
where split_part(v.tag_table, ':', 1) = 'x'
  and not exists (select 1 from my_schema.mt_event_tag_x t where t.value::text = v.tag_value);

-- DcbStorageMode.HStore (under conjoined tenancy add: and e.tenant_id = v.tenant_id)
select v.* from my_schema.mt_dcb_tag_version v
where not exists (select 1 from my_schema.mt_events e
                  where e.tags @> hstore(split_part(v.tag_table, ':', 1), v.tag_value));
```

Deleting those rows is safe once every node runs Marten 10: a boundary that captured one of them gets a `DcbConcurrencyException` and retries. During a rolling upgrade, a node still on an older version counts up from the current value and can create a row at 1, so finish the rollout first.

### Scoping conflicts by event type

A query condition can name event types with `AndEventsOfType`, and the [DCB specification](https://dcb.events/specification/) only fails an append when a later event matches the query — event type included. Marten 10 does the same by default: alongside its version per tag value it keeps one per (tag value, event type), and a condition naming event types checks those. Marten 9 kept versions per tag value only, so an event of a type the condition does not name still conflicted when it carried the same tag value — never wrong, but it reports conflicts the specification would not, and under load those cost retries. `opts.Events.DcbConflictScope` chooses between the two:

<!-- snippet: sample_marten_dcb_conflict_scope -->
<a id='snippet-sample_marten_dcb_conflict_scope'></a>
```cs
var store = StoreOptions(opts =>
{
    opts.Events.RegisterTagType<LibraryLoanId>("library_loan");

    // Honour AndEventsOfType in the DCB conflict check, as the DCB specification does.
    // On a running system, deploy TagValueRecordingEventTypes to every node first.
    opts.Events.DcbConflictScope = DcbConflictScope.TagValueAndEventType;
});

await using var session = store.LightweightSession();

// The decision only folds returns...
var query = new EventTagQuery()
    .Or(new LibraryLoanId(loanId))
    .AndEventsOfType<LibraryBookReturned>();

var boundary = await session.Events.FetchForWritingByTags<LibraryLoanState>(query);

// ...so a reminder for the same loan appended in the meantime by another session
// no longer fails this save with a DcbConcurrencyException
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_conflict_scope_by_event_type.cs#L88-L109' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_conflict_scope' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`DcbConflictScope` has three settings:

| Setting | A condition naming event types conflicts with… | Extra version rows written |
| --- | --- | --- |
| `TagValue` (Marten 9 default) | any later event carrying the tag value | none |
| `TagValueRecordingEventTypes` | any later event carrying the tag value | one per (tag value, event type) appended |
| `TagValueAndEventType` (default) | later events of those types carrying the tag value | one per (tag value, event type) appended |

A condition without event types conflicts with any event carrying its tag value under every setting.

`TagValueAndEventType` checks a version per (tag value, event type), which is only maintained by nodes running `TagValueRecordingEventTypes` or `TagValueAndEventType`. No schema change is involved — the extra versions are rows in the same `mt_dcb_tag_version` table — but **switching a running system takes two deployments**, and that includes [upgrading from Marten 9](/migration-guide#dcb-conflicts-are-scoped-by-event-type-by-default):

1. Deploy `TagValueRecordingEventTypes` to every node. Conflicts are still detected per tag value, and every append now also maintains the per-type versions.
2. Once no node is left on `TagValue`, deploy `TagValueAndEventType`.

::: warning
Switching straight from `TagValue` to `TagValueAndEventType` with a rolling deployment can **miss conflicts**. While any node still runs `TagValue`, its appends do not move the per-type versions, so a node already checking them does not see those appends as conflicts. A deployment that stops every node before starting the new version does not need the intermediate step.
:::

Each appended event carrying a tag writes one extra `mt_dcb_tag_version` row per (tag value, event type), so the side table holds roughly one row per tag value per event type that has been appended with it.

### Tuning the side table for a large tag set <Badge type="tip" text="9.47" />

`mt_dcb_tag_version` takes an `UPDATE` on every boundary save, so it is built for PostgreSQL's
[HOT](https://www.postgresql.org/docs/current/storage-hot.html) (Heap-Only Tuple) path: the only column that
changes, `version`, is deliberately left unindexed, so a bump rewrites no index entry. HOT also needs free
space in the same heap page, and that is what a lower `fillfactor` reserves:

```cs
// Opt-in. Null (the default) leaves PostgreSQL's default of 100.
opts.Events.DcbTagVersionFillFactor = 70;
```

**Most stores should leave this alone.** Measured on PostgreSQL 17 over 50,000 bumps, one statement per
transaction:

| tag set | default (fillfactor 100) | `fillfactor = 70` |
| --- | --- | --- |
| 50 distinct values (one heap page) | **100% HOT**, no growth | 100% HOT — no change at all |
| 200,000 distinct values (packed pages) | 92.9% HOT, heap grows | **100% HOT**, no growth |
| disk for 200,000 rows | 13 MB | **19 MB (+45%)** |

So it buys nothing until the table is large enough for its pages to be genuinely packed, and it costs 45%
more disk permanently. Marten cannot know your tag cardinality, which is why there is no default.

::: warning
Two things to know before setting it. Declaring a storage parameter is **visible to the schema diff**, so
an existing deployment will report a pending `ALTER TABLE … SET (fillfactor = N)`. And that `ALTER` does
**not** rewrite existing pages — the benefit arrives gradually as pages are rewritten, and fully only after
a `VACUUM FULL` or `CLUSTER` that you run yourself.
:::

## Listing a Tag's Values <Badge type="tip" text="10.0" /> {#listing-a-tags-values}

A tag query answers "the events for this course". To answer "which courses are there", list the tag's values from the
event database, a page at a time, each with how many events carry it and the first and last of their sequences
([jasperfx#1317](https://github.com/JasperFx/jasperfx/issues/1317)):

```cs
var database = (IEventDatabase)store.Storage.Database;

TagValuePage page = await database.FetchTagValuesAsync(new TagValueQuery("course") { PageSize = 100 });
foreach (var value in page.Values)
{
    // value.Value, value.EventCount, value.FirstSequence, value.LastSequence
}

// The next page starts after this one's last value
page = await database.FetchTagValuesAsync(new TagValueQuery("course") { After = page.NextAfter });
```

- The tag is named by its CLR type name (`"CourseId"`) or its registered table suffix (`"course"`), in any case. An
  unknown name throws `ArgumentException`.
- Pages are keyset pages by value, never offsets. `NextAfter` is null when no value follows. `Prefix` narrows the listing
  to values whose text starts with it, ignoring case.
- Values are in the store's native order: in `TagTables` mode the tag table's primary key order (a `uuid`, a number or
  text), so a page is one index range scan; in `HStore` mode the text order of the value, and a page reads every event
  carrying the tag.
- Archived events don't count. Under conjoined tenancy and per-tenant partitioning, `TenantId` lists one tenant's values
  and counts; a null `TenantId` counts every tenant's events together.

## Checking Event Existence

If you only need to know whether any events matching a tag query exist -- without loading or deserializing them -- use `EventsExistAsync`. This is a lightweight `SELECT EXISTS(...)` query that avoids the overhead of fetching and materializing event data:

<!-- snippet: sample_marten_dcb_events_exist_async -->
<a id='snippet-sample_marten_dcb_events_exist_async'></a>
```cs
[Fact]
public async Task events_exist_returns_true_when_matching_events_found()
{
    var studentId = new StudentId(Guid.NewGuid());
    var courseId = new CourseId(Guid.NewGuid());
    var streamId = Guid.NewGuid();

    var enrolled = theSession.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
    enrolled.WithTag(studentId, courseId);
    theSession.Events.Append(streamId, enrolled);
    await theSession.SaveChangesAsync();

    // Check existence -- lightweight, no event loading
    var query = new EventTagQuery().Or<StudentId>(studentId);
    var exists = await theSession.Events.EventsExistAsync(query);
    exists.ShouldBeTrue();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_documentation_samples.cs#L297-L315' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_dcb_events_exist_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is useful for guard clauses and validation logic in DCB workflows where you need to check preconditions before appending new events.

`EventsExistAsync` is also available in batch queries via `batch.Events.EventsExist(query)`.

`EventsExistAsync` matches the same events as `QueryByTagsAsync` for the same query. The conditions are combined with
`Or`, so an event that matches any one condition counts, whichever tag types the query names. Before the fix for #6487, a
query naming two tag types in `TagTables` mode only found events that carried a tag of both types.

## How It Works

### Storage Modes {#storage-modes}

DCB tags can be stored two different ways, controlled by `opts.Events.DcbStorageMode`. The default is `DcbStorageMode.TagTables` — the behavior shipped in Marten 8. Marten 9.0 adds `DcbStorageMode.HStore` as an opt-in alternative that stores all tags inline on the event row using PostgreSQL's [hstore](https://www.postgresql.org/docs/current/hstore.html) key-value type.

The mode is chosen **per database at creation time**. There is no in-place migration between modes — pick one before populating an event store and stick with it.

#### `DcbStorageMode.TagTables` (default)

Each registered tag type creates its own PostgreSQL table:

```sql
CREATE TABLE IF NOT EXISTS mt_event_tag_student (
    value uuid NOT NULL,
    seq_id bigint NOT NULL,
    CONSTRAINT pk_mt_event_tag_student PRIMARY KEY (value, seq_id),
    CONSTRAINT fkey_mt_event_tag_student_seq_id
        FOREIGN KEY (seq_id) REFERENCES mt_events(seq_id)
);

CREATE INDEX idx_mt_event_tag_student_seq_id ON mt_event_tag_student USING btree (seq_id);
```

DCB queries probe each referenced tag table through its primary key, one probe per query condition, and combine the matches on `seq_id`. Strengths: native column types preserve `Guid`/`int`/`string`/`long`/`short` semantics, and single-tag `EventsExistAsync` checks hit a small dedicated table via its primary-key index. Trade-offs: every distinct tag type adds a table, two indexes, and a foreign key.

The foreign key does not cascade. Whenever Marten deletes events — stream compaction, `TombstoneStream`, archiving under `UseArchivedStreamPartitioning`, `DeleteSingleEventStreamAsync`, `DeleteAllTenantDataAsync`, and removing a tenant under `UseTenantPartitionedEvents` with `RemoveMartenManagedTenantsAsync` or `RemoveTenantFromShardAsync` — it deletes their tag rows first. The index on `seq_id` keeps the deletes that go by event, and the foreign key's own check on every deleted event, from scanning the whole tag table. The tenant-scoped deletes, `DeleteAllTenantDataAsync` and the two tenant removals, go by `tenant_id` instead. Neither the primary key nor the `seq_id` index leads with `tenant_id`, so each of them scans the tag table.

A store whose tag tables predate the index gets it from its next schema migration, as a plain `CREATE INDEX`. That build holds a `SHARE` lock on the tag table, so tagged appends wait until it finishes, while reads carry on. To avoid the wait on a large tag table, build the index yourself first with `CREATE INDEX CONCURRENTLY` and the same name and column. Marten then finds it in place and leaves it alone. Under `UseArchivedStreamPartitioning` the tag table is partitioned, so use the three-step sequence shown for the HStore index below.

Because the primary key is `(value, seq_id)`, **one event may carry several values of the same tag type** — a `HomeworkCopied` event naming the student copied from and the student who copied is two `student` tags on one event, and either one finds it. This is the mode to pick when your events tag that way; `HStore` cannot represent it.

#### `DcbStorageMode.HStore` (opt-in)

Tags are stored inline on a new `mt_events.tags hstore` column, covered by a single GIN index that handles every registered tag type. The `hstore` extension is registered automatically as part of schema creation:

```csharp
opts.Events.DcbStorageMode = DcbStorageMode.HStore;
```

The resulting schema adds one column and one index instead of N per-type tables:

```sql
-- Single column on mt_events; tag-type suffix is the hstore key, value is text
ALTER TABLE mt_events ADD COLUMN tags hstore;
CREATE INDEX idx_mt_events_tags ON mt_events USING gin (tags) WITH (fastupdate = off);

-- Auto-registered as part of schema-create:
-- CREATE EXTENSION IF NOT EXISTS hstore;
```

DCB queries become single-table containment lookups using Postgres' `@>` operator — no JOINs. The same GIN index serves every tag type and every query shape (1 tag, N tags OR'd, with or without an event-type filter).

```sql
-- Single tag: e.tags @> hstore('student', 'STU-001')
-- Two tags OR: e.tags @> hstore('student', 'STU-001') OR e.tags @> hstore('course', 'CS-101')
```

Trade-offs:

- All tag values are stored as text — Npgsql automatically converts `Dictionary<string, string>` to `hstore` via `NpgsqlDbType.Hstore`, and `Guid`/`int`/`long`/`short` are stringified at the database boundary. Tag-type **registration** (`RegisterTagType<StudentId>("student")`) and **usage** (`event.WithTag(new StudentId(...))`) are unchanged — only the on-disk representation is different.
- The `hstore` extension must be installable on the target database. Most managed Postgres providers ship it; bare-metal installations may need `CREATE EXTENSION` privileges on first run.
- The `mt_quick_append_events` Postgres function takes the tags as one `hstore[]` parallel to the events and writes `mt_events.tags` in its own insert, rather than per-tag-type arrays. Before 10.0 (#5896) Marten wrote them with a follow-up `UPDATE` per tagged event that found the row by its unindexed `id`, which made every tagged append scan `mt_events`.
- **Each tag type is single-valued per event.** An hstore is a map with unique keys, and Marten uses the registered tag's table-suffix as the key, so there is nowhere to put a second value of one tag type. Appending an event that carries two different values of the same tag type throws `MartenNotSupportedException` rather than silently keeping one of them — a dropped tag is not an error to a DCB query, it is simply absent from the answer, and that is the one failure a consistency boundary must not have. TagTables has no such restriction (see below). Cross-type merging (e.g. adding a `StudentId` tag to an event that already has a `RegionId` tag) works correctly in both modes — HStore uses Postgres' `hstore || hstore` concatenation to preserve the existing keys.

### Enabling HStore on an existing store <Badge type="tip" text="9.29" />

Switching an existing store to `DcbStorageMode.HStore` adds two things to `mt_events`. The `tags hstore`
column is free — a nullable add is metadata-only. The GIN index over it is not: Marten emits a plain
`CREATE INDEX`, which holds `ACCESS EXCLUSIVE` for the whole build. On a large event table that is a
write outage rather than a migration.

Marten can build it for you without blocking writes (9.30+):

<!-- snippet: sample_dcb_build_hstore_index_concurrently -->
<a id='snippet-sample_dcb_build_hstore_index_concurrently'></a>
```cs
opts.Events.DcbStorageMode = DcbStorageMode.HStore;

// Non-blocking, whichever shape mt_events has
opts.Events.BuildHStoreTagIndexConcurrently = true;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L80-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_build_hstore_index_concurrently' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

On an ordinary event table that is `CREATE INDEX CONCURRENTLY`. Under `UseTenantPartitionedEvents`,
`mt_events` is a partitioned table and PostgreSQL refuses `CONCURRENTLY` on a partitioned parent
outright (`cannot create index on partitioned table ... concurrently`), so Marten emits the three-step
sequence it does accept instead: the index created on only the parent, one concurrent index per tenant
partition, and each attached. The parent index is invalid until the last child is attached, so a run
that dies halfway leaves a visible state rather than a silent one, and the next apply repairs it.

The trade-off is that a concurrent build cannot run inside a transaction, so what `db-patch` and
`db-dump` write out is no longer runnable as a single transactional script. It is still correct applied
against a live database — which is what `ApplyAllConfiguredChangesToDatabaseAsync` and the schema
management on startup do.

If you would rather own the index yourself, hand it to the operator instead. Ignore it, and Marten
leaves it out of the schema diff in **both** directions — it will neither create it nor treat one you
built yourself as drift:

<!-- snippet: sample_dcb_ignore_the_hstore_index -->
<a id='snippet-sample_dcb_ignore_the_hstore_index'></a>
```cs
opts.Events.DcbStorageMode = DcbStorageMode.HStore;

// Marten adds the tags column, but leaves this index alone
opts.Events.IgnoreIndex(EventGraph.HStoreTagIndexName);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/dcb_configuration_documentation_samples.cs#L92-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_ignore_the_hstore_index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Apply the schema as usual to get the column, then build the index out of band. On an unpartitioned
event table:

```sql
CREATE INDEX CONCURRENTLY idx_mt_events_tags ON mt_events USING gin (tags) WITH (fastupdate = off);
```

On a tenant-partitioned one, PostgreSQL's supported sequence is three steps — the parent index is
created invalid and flips to valid once every child is attached:

```sql
-- 1. metadata only; the parent index is left invalid
CREATE INDEX idx_mt_events_tags ON ONLY mt_events USING gin (tags) WITH (fastupdate = off);

-- 2. per partition, without blocking writes
CREATE INDEX CONCURRENTLY idx_mt_events_tags_<partition> ON mt_events_<partition> USING gin (tags) WITH (fastupdate = off);

-- 3. per partition; after the last one the parent is valid
ALTER INDEX idx_mt_events_tags ATTACH PARTITION idx_mt_events_tags_<partition>;
```

::: warning
Tag queries are correct without the index — they just fall back to a sequential scan, which on a large
event table is slow enough to matter. Build it before you rely on DCB queries in production, not after.
:::

### Why the tag index has `fastupdate` off <Badge type="tip" text="10.8" /> {#hstore-index-fastupdate}

By default PostgreSQL does not add new entries to a GIN index right away. It collects them in an unsorted pending list of
up to 4 MB, which every read of the index has to scan from start to end, and moves them into the index during a vacuum or
when the list is full. That suits a table that is written far more than it is searched. A DCB command searches the tags
every time it appends, so Marten creates the index with `fastupdate = off` since 10.8.

We measured both on 1.3 million events with two tags each. The runs with the default started with a half full pending list:

| | default | `fastupdate = off` |
| --- | --- | --- |
| DCB commands, 1 writer | 101/s | 138/s |
| DCB commands, 16 writers | 445/s | 1,016/s |
| appends without a tag query, 1 writer | 668/s | 639/s |
| appends without a tag query, 16 writers | 5,946/s | 5,925/s |
| slowest append, 16 writers | 279 ms | 34 ms |
| bulk import, 500 events per transaction | 39,000 events/s | 32,400 events/s |

An existing index is changed, not rebuilt, the next time the schema is applied. Marten runs an `ALTER INDEX` for the
setting and `gin_clean_pending_list()` for the entries that are still pending. The `ALTER INDEX` needs an exclusive lock
on the index, but only for a moment. As with any other schema change, a store on `AutoCreate.None` or
`AutoCreate.CreateOnly` needs it applied during deployment, with `db-apply` or `db-patch`.

On a partitioned `mt_events`, PostgreSQL does not allow the setting to be changed on the parent index, so Marten changes
the index of each partition. A partition added to such a store afterwards starts with the PostgreSQL default, until the
next time the schema is applied. A store created with 10.8 or later is not affected.

If you left the index out with `IgnoreIndex()`, Marten does not touch it. Change it yourself:

```sql
ALTER INDEX idx_mt_events_tags SET (fastupdate = off);
SELECT gin_clean_pending_list('idx_mt_events_tags');
```

### Choosing a Storage Mode

Choose on the shape of your data, not on speed: since 10.0 the two modes perform comparably. The differences that matter:

- **Pick TagTables when one event carries two values of the same tag type**, such as a `HomeworkCopied` naming both students. HStore refuses such an event rather than dropping a tag.
- **Pick HStore** if you would rather keep one GIN index on `mt_events` than a table per tag type. It is a little faster for tagged appends.
- **Stay where you are** on an existing store. Neither mode is a reason to migrate.

The harness at `src/DcbLoadTest` measures both, and `src/DcbLoadTest/RESULTS-10.0.md` has a fuller 10.0 run, measured before the HStore and two-tag-type query fixes ([#5896](https://github.com/JasperFx/marten/issues/5896), [#5897](https://github.com/JasperFx/marten/issues/5897)); its HStore numbers are out of date. The numbers below were measured against PostgreSQL 17 with the default `QuickWithServerTimestamps` append mode; reads use a store of **1,000,000** tagged events.

| Scenario | TagTables | HStore |
| -------- | --------: | -----: |
| append, 10 events × 2 tags per save, sequential (saves/s) | 1,135 | 1,449 |
| same, 16 concurrent writers (saves/s) | 5,319 | 5,758 |
| `FetchForWritingByTags`, 1 tag, ~10 events (p50 ms) | 0.30 | 0.24 |
| `FetchForWritingByTags`, 2 tag types OR'd, ~1,010 events (p50 ms) | 3.93 | 4.98 |
| decision: fetch + append + save, 1 tag (p50 ms) | 0.89 | 0.80 |

::: warning Before 10.0
Two bugs made one or the other mode far slower on a large store. Benchmarks on a small store hide both.

- **HStore** wrote each tagged event's tags with a follow-up `UPDATE` that found the row by `mt_events.id`. That column has no index unless `EnableUniqueIndexOnEventId` is on, so every tagged append scanned the events table: a 42–60 ms decision at 1M events ([#5896](https://github.com/JasperFx/marten/issues/5896)). On an earlier version, turn on `opts.Events.EnableUniqueIndexOnEventId = true`.
- **TagTables** answered a query spanning two or more tag types with `LEFT JOIN`s under an `OR`, which reads the whole store: 301 ms at 1M events ([#5897](https://github.com/JasperFx/marten/issues/5897)). The same query also returned, and folded, an event twice when two values of one tag type both matched it.
:::

### Consistency Check <Badge type="tip" text="9.4" />

At `SaveChangesAsync` time, Marten emits one statement checking `version = $captured` per distinct `(tag_table, tag_value)` row the boundary read against the `mt_dcb_tag_version` side table, together with the bumps of the tag values the save's own events carry, all in one deterministic sort order. The row-level write lock plus the version predicate is the serialization point: concurrent saves over the same row take turns, and a save fails with `DcbConcurrencyException` when an event carrying one of its tag values was committed after its read. This works at PostgreSQL's default `READ COMMITTED` isolation — no advisory locks, no `SERIALIZABLE` transactions. See [how the boundary check serializes](#how-the-boundary-check-serializes) for the detail.

The check shape no longer depends on `DcbStorageMode`. Both `TagTables` and `HStore` share the same side-table mechanism for the consistency check; the storage mode only affects how tags are physically read at fetch time and written at append time.

### Tag Routing {#tag-routing}

An event appended through `IEventBoundary.AppendOne()` or `AppendMany()` belongs to exactly one stream, although all of
its tags are written. Marten picks that stream from the event's tags, in the order they were added:

- **A [stream-identity tag](#stream-identity-tags) routes first** <Badge type="tip" text="10.2" />. When the event
  carries a tag whose type was registered with `AsStreamIdentity()`, its value names the stream, wherever the tag sits
  among the event's tags. The rest of this list applies to events without one.
- **The first tag whose tag type was registered with `ForAggregate<T>()` names the stream.** The tag's value is the
  stream identity, and the event is appended to that stream, which is created if it doesn't exist yet with `T` as its
  aggregate type. Every event carrying the same value of that tag ends up in the same stream. In the
  [Fetch for Writing](#fetch-for-writing-consistency-boundary) sample, `StudentId` is registered with `ForAggregate`,
  so the assignment lands on the student's stream.
- **A tag value has to fit the store's stream identity.** With `StreamIdentity.AsString`, any value can name a stream.
  With the default Guid identity, only a `Guid` value can, so a `ForAggregate` tag type that wraps a `string`, `int` or
  `long` is passed over.
- **When no tag names a stream, the event starts a new stream of its own**, with a new id, every time it is appended.

Without `ForAggregate`, the tag reads behave exactly the same: `QueryByTagsAsync`, `AggregateByTagsAsync` and
`FetchForWritingByTags` find the events by their tags, and the consistency check covers them. What changes is the
stream view. Nothing gathers those events into one stream, so `FetchStreamAsync`, `AggregateStreamAsync` and
single-stream projections see one event per stream. Register `ForAggregate<T>()` when you want the boundary's appends
to build up a stream per tag value, such as a stream per student, and leave it off when the events only need to be
found by their tags.

A tag type that Marten [registers automatically](#automatic-tag-type-registration) from a projection's strong-typed
identity gets `ForAggregate()` pointing at the projected document type, so it names streams too. The tag of a
[`SingleTagProjection`](#single-tag-projection) is the exception <Badge type="tip" text="10.2" />: it is registered
without `ForAggregate()`, because a room number or other value spread over many streams is not a stream identity.

An event appended to a boundary with no tags of its own gets them by inference. Marten looks for public properties whose type is exactly a registered tag type, and tags the event with each value it finds. Inference only runs on the `IEventBoundary` path. An event with no tags that infers none is refused, because a boundary has no stream to put it in. For ordinary appends, use `WithTag` or a [tag rule](#tag-rules).

### A Tag Type That Is a Stream Identity <Badge type="tip" text="10.2" /> {#stream-identity-tags}

When a tag's value **is** the identity of a stream, say so when you register it, and every event a boundary appends with
that tag goes to the stream its value keys:

<!-- snippet: sample_marten_stream_identity_tag_types -->
<a id='snippet-sample_marten_stream_identity_tag_types'></a>
```cs
// A folio's tag: its value IS the identity of the folio's stream
public record FolioId(Guid Value);

// A guest's tag, a second stream identity, for the ambiguity rule
public record GuestId(Guid Value);

// A room's tag: an int can't key a stream, so it stays a plain tag
public record RoomNumber(int Value);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/stream_identity_tags.cs#L18-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_stream_identity_tag_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_marten_registering_a_stream_identity_tag -->
<a id='snippet-sample_marten_registering_a_stream_identity_tag'></a>
```cs
// Events a DCB boundary appends with a FolioId tag go to the folio's stream
opts.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity();
opts.Events.RegisterTagType<GuestId>("guest").AsStreamIdentity();

// A plain tag, as before
opts.Events.RegisterTagType<RoomNumber>("room");

// So Folio can be an ordinary snapshot of that stream
opts.Projections.Snapshot<Folio>(SnapshotLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/stream_identity_tags.cs#L73-L85' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_registering_a_stream_identity_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The decision is still a DCB decision over the folio's tag, and the events land in the folio's stream, where an ordinary
`Snapshot<Folio>()` sees them:

<!-- snippet: sample_marten_appending_through_a_stream_identity_tag -->
<a id='snippet-sample_marten_appending_through_a_stream_identity_tag'></a>
```cs
await using var session = theStore.LightweightSession();

var boundary = await session.Events.FetchForWritingByTags<FolioBalance>(new EventTagQuery().Or<FolioId>(folio));

// Tagged with the folio and with a plain room tag: the folio's tag picks the stream
boundary.AppendOne(session.Events.BuildEvent(new FolioCharged(25m)).WithTag(folio, new RoomNumber(101)));
boundary.AppendOne(session.Events.BuildEvent(new FolioSettled(125m)).WithTag(folio));

await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/stream_identity_tags.cs#L107-L119' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_appending_through_a_stream_identity_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The rules come from JasperFx's shared `EventBoundary<T>`, which is what Marten's boundary is:

- Only a tag whose value can key a stream can be a stream identity: one wrapping a `Guid`, or a `string` on a store with
  `StreamIdentity.AsString`. `AsStreamIdentity()` on a tag wrapping an `int` throws, so keep such a tag plain and project it
  with a [`SingleTagProjection`](#single-tag-projection). A string tag on a `Guid` store is refused when the
  `DocumentStore` is built.
- An event with several distinct stream-identity values is refused with `AmbiguousTagStreamException`, unless exactly one
  of their tag types is marked `AsStreamIdentity(primary: true)`. The same value tagged twice is fine.
- A stream-identity tag routes before any `ForAggregate()` tag. Events without one route exactly as before.
- The append to the tag's stream carries no expected version, and creates the stream if it doesn't exist. What guards the
  decision is the boundary's own check at `SaveChangesAsync()`: a second decision over the same tag fails with
  `DcbConcurrencyException`. The stream's version goes up by one per event, so a writer holding the stream through
  `FetchForWriting()` still fails its own version check.

The store's usage description (what CritterWatch shows) marks each stream-identity tag type with `IsStreamIdentity` and
`IsPrimaryStreamIdentity`.
