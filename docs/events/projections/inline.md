# Inline Projections

An "inline" projection just means that Marten will process the projection against new events being appended
to the event store at the time that `IDocumentSession.SaveChangesAsync()` is called to commit a unit of work. Here's a small example projection:

<!-- snippet: sample_monsterdefeatedtransform -->
<a id='snippet-sample_monsterdefeatedtransform'></a>
```cs
public partial class MonsterDefeatedTransform: EventProjection
{
    public MonsterDefeated Create(IEvent<MonsterSlayed> input)
    {
        return new MonsterDefeated { Id = input.Id, Monster = input.Data.Name };
    }
}

public class MonsterDefeated
{
    public Guid Id { get; set; }
    public string Monster { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/inline_transformation_of_events.cs#L160-L176' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_monsterdefeatedtransform' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that the inline projection is able to use the [event metadata](/events/metadata) at the time the inline projection
is executed, with one exception: under the "Quick" [append modes](/events/appending), including the default `QuickWithServerTimestamps`, `IEvent.Version` and
`IEvent.Sequence` are not assigned yet while an inline projection runs. Use the "Rich" append mode, or an asynchronous or
live projection, if an inline projection needs them.

An inline single stream snapshot's own version member (an `int` or `long` `Version`, or a member marked as the version)
is the one exception to that exception. Marten stores the snapshot with its stream's version in the `mt_version` column,
copies that onto the member when it loads the document, and also writes it into the stored JSON after the upsert, so a
LINQ query on the member or raw JSON read through `AsJson()` sees the stream's version too. Earlier versions left 0 in the
JSON after a plain `Append()` in the "Quick" modes.

<!-- snippet: sample_usage_of_inline_projection -->
<a id='snippet-sample_usage_of_inline_projection'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    opts.Projections.Add(new MonsterDefeatedTransform(),
        ProjectionLifecycle.Inline);
});

await using var session = store.LightweightSession();

var streamId = session.Events
    .StartStream<QuestParty>(started, joined, slayed1, slayed2, joined2).Id;

// The projection is going to be applied right here during
// the call to SaveChangesAsync() and the resulting document update
// of the new MonsterDefeated document will happen in the same database
// transaction
await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/inline_transformation_of_events.cs#L36-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_usage_of_inline_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Inline Projections Cannot Append Events <Badge type="tip" text="10.8" /> <Badge type="warning" text="behavior change" />

`SaveChangesAsync()` prepares and queues a unit of work's events before it applies the `Inline` projections, so an
event an inline projection appends or a stream it starts (through `IDocumentOperations.Events`) is never written. Before
10.8 that event was lost with no error. Now an inline projection that appends events or starts a stream makes
`SaveChangesAsync()` throw an `InvalidOperationException` that names the projection, and nothing of that save is
written.

To append events in response to other events, either append them in the code that calls `SaveChangesAsync()`, or run
the projection `Async` and append them from `RaiseSideEffects()` (see [side effects](./side-effects.md)).
