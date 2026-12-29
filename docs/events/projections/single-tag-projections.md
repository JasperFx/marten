# Single Tag Projections <Badge type="tip" text="10.2" />

`SingleTagProjection<TDoc, TTag>` and `SingleTagProjection<TDoc, TTag, TId>` keep one document per value of a
[DCB tag](/events/dcb) type, whichever stream each event was appended to. A hotel room's bookings, cleanings and repairs
might each live in streams of their own, but if every one of those events is tagged with a `RoomNumber`, a single-tag
projection folds them into one `Room` document per room number.

A single-tag projection is a [multi-stream projection](/events/projections/multi-stream-projections) whose constructor
declares [`IdentityFromTag<TTag>()`](/events/projections/grouping-by-tags) for you, and no other grouping. So it does
everything a tag-grouped multi-stream projection does: it runs inline or async, and the async daemon can park, replay and
rebuild one document at a time. On top of that, `Advanced.RebuildSingleTagAsync<T>()` rebuilds one tag value's document
from your own code.

## When to Use It

Pick by what the tag value is, and by how much grouping the projection needs:

| The document is one per... | Use |
| --- | --- |
| Value of a tag that **is** a stream's identity (it wraps a `Guid`, or a `string` on a store with `StreamIdentity.AsString`) | Register the tag with [`AsStreamIdentity()`](/events/dcb#stream-identity-tags) and project the stream with an ordinary [single-stream projection or snapshot](/events/projections/single-stream-projections) |
| Value of a tag whose events are spread over many streams | `SingleTagProjection`, or an [`[AggregateByTag]` document](#aggregate-by-tag) |
| Value of a tag, plus other grouping rules | A `MultiStreamProjection` with [`IdentityFromTag<TTag>()`](/events/projections/grouping-by-tags) next to its other rules |
| Value found in the event body, on events that aren't tagged | A `MultiStreamProjection` with `Identity<TEvent>()` delegates |

A few more words on each:

- **A stream-identity tag** is the simpler fit when it applies. Events a DCB boundary appends with that tag land in the
  stream its value keys, so they are the stream's events, and `FetchForWriting()`, `AggregateStreamAsync()` and
  single-stream snapshots all see them. Only a tag wrapping a `Guid`, or a `string` on a string-identity store, can be a
  stream identity. `AsStreamIdentity()` on a tag wrapping an `int`, like `RoomNumber` below, throws, and the message
  points you here.
- **`SingleTagProjection`** is `IdentityFromTag<TTag>()` with the constructor boilerplate gone, and it says what the
  projection is. That matters in two places: `RebuildSingleTagAsync<T>()` only works for a single-tag projection, and
  when Marten [registers a tag type from a projection's identity](/events/dcb#automatic-tag-type-registration), it
  doesn't give a single-tag projection's tag `ForAggregate()`. A room number spread over many streams doesn't name a
  stream.
- **`IdentityFromTag<TTag>()` on a `MultiStreamProjection`** is what to reach for when the projection needs more than the
  one tag, such as `IdentityFromStream<TEvent>()` rules for events that aren't tagged.
- **`Identity<TEvent>()` delegates** build the same documents, but Marten can't run a delegate backwards to find one
  document's events, so such a projection can't park, replay or rebuild one identity. See
  [Why Not an `Identity()` Delegate?](/events/projections/grouping-by-tags#why-not-an-identity-delegate)

## Defining a Single Tag Projection

Key the document by the value the tag wraps with `SingleTagProjection<TDoc, TTag, TId>`. The projection's `Create()`,
`Apply()` and `ShouldDelete()` methods follow the same [conventions](/events/projections/conventions) as any other
aggregation:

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

`RoomNumber` is a plain tag type wrapping an `int`, the same one the
[stream-identity tag sample](/events/dcb#stream-identity-tags) keeps as a plain tag. Register it, and the projection:

<!-- snippet: sample_marten_registering_a_single_tag_projection -->
<a id='snippet-sample_marten_registering_a_single_tag_projection'></a>
```cs
opts.Events.RegisterTagType<RoomNumber>("room");
opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L155-L160' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_registering_a_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or key the document by the tag itself with `SingleTagProjection<TDoc, TTag>`. A Marten document identity has to be an
`int`, `long`, `Guid`, `string` or a [strong-typed identifier](/documents/identity#strong-typed-identifiers), which is a
`struct`, so this form needs a struct tag type:

<!-- snippet: sample_marten_single_tag_projection_keyed_by_the_tag -->
<a id='snippet-sample_marten_single_tag_projection_keyed_by_the_tag'></a>
```cs
// A tag that is a strong-typed identifier struct can be the document's identity itself
public record struct SuiteNumber(int Value);

public class SuiteCard
{
    public SuiteNumber Id { get; set; }
    public int Nights { get; set; }
}

public partial class SuiteCardProjection: SingleTagProjection<SuiteCard, SuiteNumber>
{
    public SuiteCard Create(RoomBooked e) => new() { Nights = e.Nights };

    public void Apply(RoomBooked e, SuiteCard card) => card.Nights += e.Nights;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L46-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_single_tag_projection_keyed_by_the_tag' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The document's identity has to be the tag type or the value it wraps. Anything else is refused with an
`InvalidProjectionException` when the projection is built.

## Tagging the Events

The stored tags are the grouping, not the event bodies. An event reaches a room's document because it carries that
room's `RoomNumber` tag, and an event tagged with two room numbers folds into both rooms' documents:

<!-- snippet: sample_marten_tagging_events_for_a_single_tag_projection -->
<a id='snippet-sample_marten_tagging_events_for_a_single_tag_projection'></a>
```cs
await using var session = theStore.LightweightSession();

// Each event is in a stream of its own; the RoomNumber tag says which room it is about
var booking = session.Events.BuildEvent(new RoomBooked(3));
booking.WithTag(new RoomNumber(101));
session.Events.StartStream(Guid.NewGuid(), booking);

// One cleaning round covers two rooms, so it folds into both rooms' documents
var cleaning = session.Events.BuildEvent(new RoomCleaned());
cleaning.WithTag(new RoomNumber(101), new RoomNumber(102));
session.Events.StartStream(Guid.NewGuid(), cleaning);

await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L245-L261' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_tagging_events_for_a_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Tagging at each call site is easy to forget, and an event with no tag of the projection's type reaches no document, even
when the projection has an `Apply()` method for it. Prefer [tag rules](/events/dcb#tag-rules) or
[`[DcbTag]` members](/events/dcb#dcb-tag-attribute), which tag every append of an event type in one place.

## Inline or Async

A single-tag projection runs with either lifecycle:

- **Inline**, it folds the events in the same transaction as the append, reading the tags the events carry in memory.
- **Async**, the daemon reads each event's stored tags back from the tag tables (or the `tags` column in
  [`HStore` mode](/events/dcb#storage-modes)), so it groups the events exactly the way the inline projection would have:

<!-- snippet: sample_marten_registering_an_async_single_tag_projection -->
<a id='snippet-sample_marten_registering_an_async_single_tag_projection'></a>
```cs
// The async daemon reads each event's stored RoomNumber tags back to group it
opts.Projections.Add<RoomProjection>(ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L312-L317' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_registering_an_async_single_tag_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Because the grouping is a tag, the async projection shows up as `Tag` in `describe` and in the daemon's startup log, and
when your code throws on one room's event, the daemon
[parks that one room](/events/async-daemon/errors#parking-a-failing-identity) and keeps building the others.
A full `RebuildProjectionAsync()` works as it does for any projection. It can also go through the tag values one by one,
see [Rebuilding by Identity](/events/projections/rebuilding-by-identity).

## `[AggregateByTag]` Documents {#aggregate-by-tag}

A self-aggregating document can carry the grouping itself, with no projection class at all. Mark it
`[AggregateByTag(typeof(TTag))]`:

<!-- snippet: sample_marten_aggregate_by_tag_document -->
<a id='snippet-sample_marten_aggregate_by_tag_document'></a>
```cs
// No projection class at all: the document says which tag groups its events
[AggregateByTag(typeof(RoomNumber))]
public class Housekeeping
{
    // Marten needs an identity member: the value the tag wraps, or the tag itself
    public int Id { get; set; }
    public int Cleanings { get; set; }

    public static Housekeeping Create(RoomBooked e) => new();

    public void Apply(RoomCleaned e) => Cleanings++;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L66-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_aggregate_by_tag_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and register it with `Snapshot<T>()`, inline or async:

<!-- snippet: sample_marten_registering_an_aggregate_by_tag_document -->
<a id='snippet-sample_marten_registering_an_aggregate_by_tag_document'></a>
```cs
opts.Events.RegisterTagType<RoomNumber>("room");
opts.Projections.Snapshot<Housekeeping>(SnapshotLifecycle.Inline);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L200-L205' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_registering_an_aggregate_by_tag_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Marten builds a closed `SingleTagProjection` over the document's identity member, so the identity member has to be the
tag type or the value it wraps. Every Marten document needs one, so an `[AggregateByTag]` document without an `Id` is
refused with an `InvalidProjectionException` when it is registered. Other JasperFx event stores can key such a document
by the tag alone.

## In a Composite Projection

`SingleTagProjection` classes and `[AggregateByTag]` documents work as members of a
[composite projection](/events/projections/composite), which always runs async. The composite reads the stored tags
back whenever any of its members groups by them:

<!-- snippet: sample_marten_single_tag_projection_in_a_composite -->
<a id='snippet-sample_marten_single_tag_projection_in_a_composite'></a>
```cs
opts.Events.RegisterTagType<RoomNumber>("room");

// The composite reads the stored tags back for its tag-grouped members
opts.Projections.CompositeProjectionFor("rooms", composite =>
{
    composite.Add<RoomProjection>();
    composite.Snapshot<Housekeeping>();
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L231-L242' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_single_tag_projection_in_a_composite' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning Before 10.2
A composite never read the stored tags back before Marten 10.2, so an `IdentityFromTag()` member inside a composite
silently received no events. Upgrade before you put a tag-grouped projection in a composite.
:::

## Rebuilding One Tag Value's Document {#rebuilding-one-tag-value}

`Advanced.RebuildSingleTagAsync<T>()` folds one tag value's document again from nothing, over every event in the tenant
that carries the tag value, and commits it. It is the tag-keyed sibling of
[`RebuildSingleStreamAsync<T>()`](/events/projections/rebuilding#rebuilding-a-single-stream). Pass the tag or the value
it wraps, and a tenant id when the store is multi-tenanted:

<!-- snippet: sample_marten_rebuilding_one_tag_value -->
<a id='snippet-sample_marten_rebuilding_one_tag_value'></a>
```cs
// The tag, or the int it wraps
await theStore.Advanced.RebuildSingleTagAsync<Room>(new RoomNumber(101));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Dcb/single_tag_projections.cs#L287-L292' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_rebuilding_one_tag_value' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For an inline projection, the document is folded right there over every committed event. For an async projection,
Marten takes one of three paths, the same ones as the single-stream rebuild:

1. **A daemon of this store in this process runs the projection's shard.** The rebuild goes through that daemon and is
   bound to the shard's next batch, which reads the tag value's events back from the tag tables and commits the document
   with the shard's progression, so it can't race the shard.
2. **The shard is running on another node.** When the shard's progression row was written in the last 30 seconds by a
   running agent, the call throws `IdentityRebuildRefusedException`. Rebuild on the node that runs the projection, or
   through its daemon with `RebuildIdentityAsync()`.
3. **Otherwise** the document is folded and stored right here. The fold only reads events up to the shard's committed
   position, so the daemon doesn't apply the later ones a second time when it next runs. Like the single-stream rebuild,
   this is only safe when no daemon is running the projection: without extended progression tracking, a shard on another
   node that has been idle for 30 seconds looks stopped.

A tag value whose events fold to nothing, or to a delete, leaves no document. A document type that no single-tag projection
produces, or that two of them produce, is an `ArgumentException`. A value that is neither the tag, the value it wraps nor
the document's identity is an `ArgumentOutOfRangeException`.

`IEventStore.RebuildSingleTagAsync(Type, object, string?, CancellationToken)` is the store-agnostic entry point, and
`IEventStore.SupportsSingleTagRebuild` is `true` on Marten.

## Things to Know

- **Register the tag type** with `RegisterTagType<TTag>()`. Marten only stores tags of a registered type, and the async
  daemon and rebuilds can only group by what was stored.
- **The tag type isn't a stream.** `FetchStreamAsync()`, `AggregateStreamAsync()` and `FetchForWriting()` never see a
  room's events as one stream. To decide something against one room's events, read them through a
  [DCB boundary](/events/dcb#fetch-for-writing-consistency-boundary) with `FetchForWritingByTags()`.
- **Two values of one tag type on one event** need the default `DcbStorageMode.TagTables` storage. `HStore` mode refuses
  such an event rather than dropping a tag.
- **Tags belong to the event's tenant.** Under conjoined tenancy the same room number in two tenants is two documents. See
  [multi-tenancy for tag-grouped projections](/events/projections/grouping-by-tags#multi-tenancy).
- **One document type, one single-tag projection.** `RebuildSingleTagAsync<T>()` finds the projection by its document
  type, and refuses to guess between two.

## See Also

- [Dynamic Consistency Boundary](/events/dcb), for registering tag types, tag rules and reading by tags
- [A projected document per tag value](/events/dcb#projecting-by-tag), the `IdentityFromTag()` example in the DCB docs
- [Grouping Multi-Stream Projections by Tags](/events/projections/grouping-by-tags), for what grouping by a tag buys the
  async daemon
- [A tag type that is a stream identity](/events/dcb#stream-identity-tags), the contrast case
