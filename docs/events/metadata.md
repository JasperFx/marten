# Event Metadata

See [Marten Metadata](/documents/metadata) for more information and examples
about capturing metadata as part of `IDocumentSession` unit of work operations.

Marten can track causation, correlation, user names, and key/value headers on events. Each one is off by default, and
you turn on the ones you want. The columns are always created, so turning one on later needs no new column, though
under the `Quick` append modes it does replace the `mt_quick_append_events` function.

::: warning Stores that share an event schema <Badge type="tip" text="10.8" />
`mt_quick_append_events` is built from these settings and from `Events.AppendMode` (and the stream identity, tenancy and
DCB tag types). Two stores that share an event schema with different settings replace each other's form of the function
on every migration, and the store whose form was replaced fails every append until it migrates again. Stores that share
an event schema must use the same metadata settings and append mode. Since 10.8 a store logs a warning when it is built
if another store in the same process already uses its database and event schema with settings that build a different
function, and an append that finds the function in another form fails with a message that says so. Give each store its
own schema if they need different settings.
:::

::: tip Why turn them on
The correlation and causation ids are what tie an event back to the message or request that caused it. With them on,
[CritterWatch](https://critterwatch.jasperfx.net) can filter events by correlation id, causation id and user name in its
event query, and its conversation view follows a Wolverine message to the events its handler appended. OpenTelemetry
traces and your own diagnostics can do the same. Turn on the user name if you want `LastModifiedBy` recorded on every
event, and headers only if you read them yourself.

What they cost: each one adds a value to every appended event. With all four on, Marten 10 allocated about 11 KB more per
append and ran about 5% slower on daemon appends on the CritterStackScalability RC rig, which is why they're opt-in
([#6144](https://github.com/JasperFx/marten/issues/6144)).
:::

These are the settings:

<!-- snippet: sample_configureeventmetadata -->
<a id='snippet-sample_configureeventmetadata'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("connection string");

    // This adds additional metadata tracking to the
    // event store tables
    opts.Events.MetadataConfig.HeadersEnabled = true;
    opts.Events.MetadataConfig.CausationIdEnabled = true;
    opts.Events.MetadataConfig.CorrelationIdEnabled = true;
    opts.Events.MetadataConfig.UserNameEnabled = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MetadataUsage.cs#L120-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configureeventmetadata' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Set any of them to `false` to stop writing and reading that field. The `mt_events` columns behind them are always
created in Marten 10, whatever these settings are.

When appending events, Marten will automatically tag events with the data from these properties
on the `IDocumentSession` when capturing the new events:

<!-- snippet: sample_query_session_metadata_tracking -->
<a id='snippet-sample_query_session_metadata_tracking'></a>
```cs
public string? CausationId { get; set; }
public string? CorrelationId { get; set; }

public string TenantId { get; protected set; }
public string CurrentUserName { get; set; }

public string? LastModifiedBy
{
    get => CurrentUserName;
    set => CurrentUserName = value;
}

/// <summary>
///     This is meant to be lazy created, and can be null
/// </summary>
public Dictionary<string, object>? Headers { get; protected set; }
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten/Internal/Sessions/QuerySession.Metadata.cs#L15-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_session_metadata_tracking' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `CorrelationId` and `CausationId` is taken automatically from any active OpenTelemetry span,
so these values should just flow from ASP.NET Core requests or typical message bus handlers (like Wolverine!) when OpenTelemetry
spans are enabled and being emitted.

Values for `IDocumentSession.LastModifiedBy` and `IDocumentSession.Headers` will need to be set manually, but once they
are, those values will flow through to new events captured by a session when `SaveChangesAsync()` is called.

The actual metadata is accessible from the [IEvent](https://github.com/JasperFx/jasperfx/blob/main/src/JasperFx.Events/Event.cs#L34-L176) interface wrapper as shown (which is implemented by `Event<T>`).

<!-- snippet: sample_query_event_metadata -->
<a id='snippet-sample_query_event_metadata'></a>
```cs
// Apply metadata to the IDocumentSession
theSession.CorrelationId = "The Correlation";
theSession.CausationId = "The Cause";
theSession.LastModifiedBy = "Last Person";
theSession.SetHeader("HeaderKey", "HeaderValue");

var streamId = theSession.Events
    .StartStream<QuestParty>(started, joined, slayed1, slayed2, joined2).Id;
await theSession.SaveChangesAsync();

var events = await theSession.Events.FetchStreamAsync(streamId);
events.Count.ShouldBe(5);
// Inspect metadata
events.ShouldAllBe(e =>
    e.Headers != null && e.Headers.ContainsKey("HeaderKey") && "HeaderValue".Equals(e.Headers["HeaderKey"]));
events.ShouldAllBe(e => e.CorrelationId == "The Correlation");
events.ShouldAllBe(e => e.CausationId == "The Cause");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/fetch_a_single_event_with_metadata.cs#L38-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_event_metadata' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
 To utilize metadata within Projections, see [Using Event Metadata in Aggregates](/events/projections/aggregate-projections#using-event-metadata).
:::

To follow the same correlation, causation and user metadata from a Wolverine message through to the events it writes, see [Metadata All the Way Down: Correlation, Causation, and Headers Across Wolverine, Marten, and Polecat](https://jasperfx.net/news/event-and-message-metadata-in-the-critter-stack).

## Overriding Metadata <Badge type="tip" text="8.4" />

It's now possible to override some of the metadata on individual events at the point
where you append new events. At this point you can override:

1. `Timestamp` - the time at which the event was appended according to metadata. Many people have requested this over time for both 
   testing scenarios and for importing data from external systems into Marten
2. `Id` - a `Guid` value that isn't used by Marten itself, but might be helpful for being a reference to external commands or in imports
   from non-Marten databases
3. `CorrelationId` & `CausationId`. By default these values are taken from the `IDocumentSession` itself which in turn is trying
   to pull them from any active Open Telemetry span.
4. Header data, but any header value set on the session with the same key overwrites the individual header (for now)

Overwriting the timestamp of events works with the default append mode, `QuickWithServerTimestamps`, and with `Rich`. It
does not work with plain `Quick`. If your store sets `Quick`, change it to:

<!-- snippet: sample_setting_quick_with_server_timestamps -->
<a id='snippet-sample_setting_quick_with_server_timestamps'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));

    // This is important!
    opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/MetadataExamples.cs#L79-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setting_quick_with_server_timestamps' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The setting above is important because plain `Quick` takes the timestamp from the
database server time at the point of inserting database rows. The `QuickWithServerTimestamps` option changes Marten's
event appending process to take the timestamp data from the application server's `TimeProvider` registered with Marten
by default, or explicitly overridden data on `IEvent` wrappers.

Now, on to event appending. The first way is
to pull out the `IEvent` wrapper and directly setting metadata like this:

<!-- snippet: sample_overriding_event_metadata_by_position -->
<a id='snippet-sample_overriding_event_metadata_by_position'></a>
```cs
public static async Task override_metadata(IDocumentSession session)
{
    var started = new QuestStarted { Name = "Find the Orb" };

    var joined = new MembersJoined
    {
        Day = 2, Location = "Faldor's Farm", Members = new string[] { "Garion", "Polgara", "Belgarath" }
    };

    var slayed1 = new MonsterSlayed { Name = "Troll" };
    var slayed2 = new MonsterSlayed { Name = "Dragon" };

    var joined2 = new MembersJoined { Day = 5, Location = "Sendaria", Members = new string[] { "Silk", "Barak" } };

    var action = session.Events
        .StartStream<QuestParty>(started, joined, slayed1, slayed2, joined2);

    // I'm grabbing the IEvent wrapper for the first event in the action
    var wrapper = action.Events[0];
    wrapper.Timestamp = DateTimeOffset.UtcNow.Subtract(1.Hours());
    wrapper.SetHeader("category", "important");
    wrapper.Id = Guid.NewGuid(); // Just showing that you *can* override this value
    wrapper.CausationId = wrapper.CorrelationId = Activity.Current?.Id;

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/MetadataExamples.cs#L15-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_overriding_event_metadata_by_position' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The second option is to directly append the `IEvent` wrappers where you've already
set metadata like this:

<!-- snippet: sample_override_by_appending_the_event_wrapper -->
<a id='snippet-sample_override_by_appending_the_event_wrapper'></a>
```cs
public static async Task override_metadata2(IDocumentSession session)
{
    var started = new QuestStarted { Name = "Find the Orb" };

    var joined = new MembersJoined
    {
        Day = 2, Location = "Faldor's Farm", Members = new string[] { "Garion", "Polgara", "Belgarath" }
    };

    var slayed1 = new MonsterSlayed { Name = "Troll" };
    var slayed2 = new MonsterSlayed { Name = "Dragon" };

    var joined2 = new MembersJoined { Day = 5, Location = "Sendaria", Members = new string[] { "Silk", "Barak" } };

    // The result of this is an IEvent wrapper around the
    // started data with an overridden timestamp
    // and a value for the "color" header
    var wrapper = started.AsEvent()
        .AtTimestamp(DateTimeOffset.UtcNow.Subtract(1.Hours()))
        .WithHeader("color", "blue");

    session.Events
        .StartStream<QuestParty>(wrapper, joined, slayed1, slayed2, joined2);

    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/MetadataExamples.cs#L46-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_override_by_appending_the_event_wrapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
You can also create event wrappers by calling either:

1. `new Event<T>(T data){ Timestamp = *** }`
2. `var wrapper = Event.For(data);`
:::
