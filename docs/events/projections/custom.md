# Custom Projections

To build your own Marten projection, you just need a class that implements the `Marten.Events.Projections.IProjection`
interface. It has one method to implement, which it gets from `JasperFx.Events.Projections.IJasperFxProjection<IDocumentOperations>`:

```cs
Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation);
```

`events` is the page of new events to apply: the events being committed for an `Inline` projection, or the next batch the
async daemon read for an `Async` one. The `IDocumentOperations` interface will give you access to a large subset of the
`IDocumentSession` API to make document changes or deletions. Here's a sample custom projection from our tests:

<!-- snippet: sample_questpatchtestprojection -->
<a id='snippet-sample_questpatchtestprojection'></a>
```cs
public class QuestPatchTestProjection: IProjection
{
    public Guid Id { get; set; }

    public string Name { get; set; }

    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        var questEvents = events.Select(s => s.Data);

        foreach (var @event in questEvents)
        {
            if (@event is Quest quest)
            {
                operations.Store(new QuestPatchTestProjection { Id = quest.Id });
            }
            else if (@event is QuestStarted started)
            {
                operations.Patch<QuestPatchTestProjection>(started.Id).Set(x => x.Name, "New Name");
            }
        }
        return Task.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L1437-L1464' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_questpatchtestprojection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the custom projection can be registered in your Marten `DocumentStore` like this:

<!-- snippet: sample_registering_custom_projection -->
<a id='snippet-sample_registering_custom_projection'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    // Use inline lifecycle
    opts.Projections.Add(new QuestPatchTestProjection(), ProjectionLifecycle.Inline);

    // Or use this as an asychronous projection
    opts.Projections.Add(new QuestPatchTestProjection(), ProjectionLifecycle.Async);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L1389-L1402' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_custom_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Naming the documents a custom projection writes

A custom projection writes its documents in its own code, so nothing in its registration says what they are. That
matters twice:

* **Rebuilds.** A rebuild deletes the documents a projection is known to write before it replays the events. For a
  custom projection that is none, so a rebuild replays onto the documents the last run left behind.
* **The Event Model.** The store derives one View slice per document a projection writes, which is how
  `describe-event-model` and Wolverine's `scaffold` know a declared view is built. A custom projection that names nothing
  gets no slice.

Name the documents at registration, as teardown targets:

```cs
opts.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async, "CleaningSchedule",
    asyncConfiguration: x => x.DeleteViewTypeOnTeardown<CleaningSchedule>());
```

The projection can also name them itself, by implementing `IPublishesTypes` from `JasperFx.Events.Projections`. Marten
reads it wherever the projection is registered, including as a member of a
[composite projection](/events/projections/composite):

```cs
public class CleaningScheduleProjection : IProjection, IPublishesTypes
{
    public IEnumerable<Type> PublishedTypes() => [typeof(CleaningSchedule)];

    // ApplyAsync() as before
}
```

A rebuild of the projection now deletes every `CleaningSchedule` first, and the store derives a `CleaningSchedule` View
slice handled by `CleaningScheduleProjection`. That slice merges with a declared `model.View<CleaningSchedule>()`. See
[JasperFx/wolverine#6713](https://github.com/JasperFx/wolverine/issues/6713).
