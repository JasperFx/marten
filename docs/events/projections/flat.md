---
description: "Project Marten events to ordinary PostgreSQL tables for reporting."
---

# Flat Table Projections

Marten has yet another projection recipe for writing event data to flat projections.

Let's dive right into a sample usage of this. If you're a software developer long enough and move around just a little bit,
you're going to get sucked into building a workflow for importing flat files of dubious quality from external partners or
customers. I'm going to claim that event sourcing is a good fit for this problem domain (and
also suggesting this pretty strongly at work). That being said, here's what the event types might look like that are
recording the progress of a file import:

<!-- snippet: sample_flat_table_events -->
<a id='snippet-sample_flat_table_events'></a>
```cs
public record ImportStarted(
    DateTimeOffset Started,
    string ActivityType,
    string CustomerId,
    int PlannedSteps);

public record ImportProgress(
    string StepName,
    int Records,
    int Invalids);

public record ImportFinished(DateTimeOffset Finished);

public record ImportFailed;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/FlatTableProjection.cs#L14-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_flat_table_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

At some point, we're going to want to apply some metrics to the execution history to understand the average size of the
incoming files, what times of the day have more or less traffic, and performance information broken down by file size,
file type, and who knows what. This sounds to me like a perfect use case for SQL queries against a flat table.

## Using FlatTableProjection

Marten's `FlatTableProjection` provides a declarative, fluent API for projecting events to a flat table. This approach
handles column mapping, upsert generation, and schema management automatically:

<!-- snippet: sample_flat_import_projection -->
<a id='snippet-sample_flat_import_projection'></a>
```cs
public class FlatImportProjection: FlatTableProjection
{
    // I'm telling Marten to use the same database schema as the events from
    // the Marten configuration in this application
    public FlatImportProjection() : base("import_history", SchemaNameSource.EventSchema)
    {
        // We need to explicitly add a primary key
        Table.AddColumn<Guid>("id").AsPrimaryKey();

        Options.TeardownDataOnRebuild = true;

        // The first event of a stream has to map every column of the table
        // (other than the primary key), because only such an event can create
        // the row. An event that maps fewer columns only updates a row that
        // already exists.
        Project<ImportStarted>(map =>
        {
            // Set values in the table from the event
            map.Map(x => x.ActivityType);
            map.Map(x => x.CustomerId);
            map.Map(x => x.PlannedSteps, "total_steps")
                .DefaultValue(0);

            map.Map(x => x.Started);

            // Initial values
            map.SetValue("status", "started");
            map.SetValue("step_number", 0);
            map.SetValue("records", 0);
        });

        Project<ImportProgress>(map =>
        {
            // Add 1 to this column when this event is encountered
            map.Increment("step_number");

            // Update a running sum of records progressed
            // by the number of records on this event
            map.Increment(x => x.Records);

            map.SetValue("status", "working");
        });

        Project<ImportFinished>(map =>
        {
            // ImportStarted can't set a "finished" column, so a column mapped
            // only here would make every event a partial mapping, and the
            // table would never get a row
            map.SetValue("status", "completed");
        });

        // Just gonna delete the record of any failures
        Delete<ImportFailed>();

    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/FlatTableProjection.cs#L91-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_flat_import_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A couple notes on this version of the code:

* `FlatTableProjection` is adding columns to its table based on the designated column mappings.
  You can happily customize the `FlatTableProjection.Table` object to add indexes, constraints, or defaults.
* Marten is able to apply schema migrations and manage the table from the `FlatTableProjection` as long as it's registered with Marten.
* When you call `Map(x => x.ActivityType)`, Marten is by default mapping that to a snake_cased derivation of the member
  name for the column, so "activity_type". You can explicitly map the column name yourself.
* The call to `Map(expression)` chains a fluent builder for the table column if you want to further customize the table
  column with default values or constraints like the `NotNull()`.
* <Badge type="tip" text="10.8" /> A mapping can also be an expression over the event, such as `map.Map(x => x.Miles * 2, "double_miles")`
  or `map.Map(x => x.Name.Trim())`. The column holds the value of the expression, or a null if something on the way to the
  value is null. Before 10.8, Marten silently stored only the member in the expression (`Miles` and `Name`). If you have such a
  mapping, rebuild the projection after the upgrade so that the older rows are right too. A projection with such a mapping
  can't be [rebuilt in SQL](#rebuilding-in-sql), so a rebuild applies the events.
* In this case, I'm building a database row per event stream. The `FlatTableProjection` can also map to arbitrary
  members of each event type.
* The `Project<T>(lambda)` configuration makes Marten write an upsert statement for each event type, so
  as to not be completely dependent upon events being captured in the exact right order. See
  [how the events are written](#how-the-events-are-written).

The `FlatTableProjection` in its first incarnation is not yet able to use event metadata.

### How the events are written <Badge type="tip" text="10.8" /> {#how-the-events-are-written}

A flat table projection writes with plain SQL statements. An event type that maps every column of the table
other than the primary key creates the row or updates it:

```sql
INSERT INTO import_history (id, activity_type, customer_id, total_steps, started, status, step_number, records)
VALUES ($1, $2, $3, $4, $5, 'started', 0, 0)
ON CONFLICT ON CONSTRAINT pkey_import_history_id
DO UPDATE SET activity_type = $2, customer_id = $3, total_steps = $4, started = $5,
    status = 'started', step_number = 0, records = 0
```

An event type that maps fewer columns only updates a row that exists. See
[partial-mapping events](#partial-mapping-events-update-only).

Before 10.8, Marten created one PL/pgSQL function per table and event type, named `mt_upsert_{table}_{event type}`,
and called it for every event. A change to a mapping was therefore a change to the database schema. Since 10.8
the statement is part of the projection, so a change to a mapping that does not change the table is a code
change only. See [upgrading](#upgrading-from-the-upsert-functions) for what happens to the functions of an
existing database.

#### One statement for many events

Marten does not send one statement per event. It takes the events of a unit of work (for an inline projection)
or of a page of the async daemon, and

1. groups them by the row they write,
2. combines the changes to one row into one change, and
3. writes all rows that change in the same way with one statement that carries one row of values each.

Three `ImportProgress` events for the same import in one page become a single change that adds 3 to `step_number`
and the sum of the three `Records` values to `records`. Two hundred imports that each got an `ImportProgress`
event in the page are written by one `UPDATE`:

```sql
UPDATE import_history
SET step_number = import_history.step_number + mt_v.step_number,
    records = import_history.records + mt_v.records,
    status = 'working'
FROM (VALUES ($1, $2, $3), ($4, $5, $6), ...) AS mt_v (id, step_number, records)
WHERE import_history.id = mt_v.id
```

The table holds what one statement per event, in the order of the events, would have written. Where a combined
statement could not guarantee that, Marten writes the events of that row one by one instead:

* Several values added to a column that is not an integer or a `numeric` without a scale. A sum of
  floating point values depends on the order of the additions, and a `numeric(12,2)` is rounded each time it
  is stored.
* An event that only updates changes a column before the event that creates the row, in the same page.
  What that writes depends on whether the row was already there.
* The key of the row is null.

One difference is by design. The values added to an integer column in one page are summed before they are written.
If the column would go past the limit of its type and come back below it within the page, one statement per
event fails with an overflow, and the combined statement succeeds.

#### Tables with a unique index or a foreign key {#unique-indexes-and-foreign-keys}

A unique index or a foreign key can notice the order in which rows are written. When one row gives a unique
value away and another row takes it in the same page, the statements have to run in that order. For such a table
Marten keeps the events that a constraint can notice in their order:

* events that create or delete a row, and
* events that change a column of the unique index or the foreign key.

None of these is skipped in favor of a later event, so a value that violates a constraint is refused even when a
later event in the same page would have replaced it. All other events are combined by row as described above. In
most projections those are the majority.

Neighbors in that order still share a statement where PostgreSQL gives the same answer: rows that are created
with one `INSERT`, which writes its rows from first to last, and rows that are deleted. These are always written
by a statement of their own:

* An event that maps only some of the columns and changes a column of a unique index.
* Events that create or delete a row in a table with a foreign key to itself.

On a table with a unique index, two kinds of page are slower than they were with the upsert functions before 10.8.
Each number is from pages of 500 events in our own measurements:

* Every event in the page maps only some of the columns and changes a column of the unique index: about 28% slower.
* Two event types that both create rows strictly alternate, so that no neighbors can share an `INSERT`: about 11%
  slower.

Pages that mix these with other events were faster than before.

If a page violates both a unique index and a foreign key, the error can name the other of the two violations than
one statement per event would have named. The page fails either way.

#### When events are written in their order

* The primary key has a type where two different .NET values can be the same row, such as `citext` or
  `timestamp(3)`. Marten then only combines events for the same row that follow each other directly. The types
  that do not have this restriction are `uuid`, `text`, `varchar`, the integer types, `numeric` without a scale,
  `boolean`, `date`, `timestamp` and `timestamptz`.
* You turned the combining off for the projection. Every event is then one statement:

```cs
public class FlatImportProjection: FlatTableProjection
{
    public FlatImportProjection(): base("import_history", SchemaNameSource.EventSchema)
    {
        // One statement per event, in the order of the events
        UseBatchedWrites = false;

        // ...
    }
}
```

Writing one statement per event is the slower choice, because PostgreSQL plans every statement again. In our
measurements a page of 500 events took 40 to 50% longer than with the upsert functions that Marten used before
10.8. Combining the events made the same page faster than before. Set `Max Auto Prepare` in the
[connection string](/configuration/storeoptions#prepared-statements-and-max-auto-prepare) if you need this for a busy projection.

#### Rebuilding in SQL <Badge type="tip" text="10.8" /> {#rebuilding-in-sql}

A rebuild of a flat table projection does not have to read the events into your application. Where the
mappings allow it, the async daemon rebuilds the table with SQL that reads the stored events directly, groups
them by the row they write, and inserts and updates the rows. It works through the event sequence in ranges
of 50,000 sequence numbers. Each range is one transaction that also records the progress, so a rebuild that is
interrupted continues from the last range. A projection that starts for the first time against a store that
already has events catches up the same way.

The result is the table that applying every event in its order produces. Marten falls back to that way of
rebuilding, and logs the reason, when it cannot guarantee that in SQL:

* A mapped member is not a `string`, `Guid`, `int`, `long`, `short`, `bool`, `decimal`, `double`, `float`,
  `DateTimeOffset` or an enum. Other dates and times (`DateTime`, `DateOnly`, `TimeSpan`), registered value
  types and nested members (`x => x.Customer.Id`) are read from the deserialized event only. The same holds
  for the member that the primary key is read from.
* A column that is incremented or decremented is not an integer or a `numeric` without a scale.
* The table has a unique index or a foreign key, because the rebuild writes the rows of a range in another order
  than the events happened in.
* An event type is stored with a binary serializer, is the target of an upcaster, or shares its event type
  name with another event type.
* An enum is stored differently in the event than in the column (`EnumStorage` of the serializer against
  `DuplicatedFieldEnumStorage`).

Before the first range, Marten reads a sample of the events both ways, in SQL and deserialized, and compares
what the projection would write. A serializer that stores a member under another name or in another form shows
there, and the rebuild then applies the events instead. That is logged as a warning.

If a range fails, for example on an event whose stored value cannot be read, the rebuild stops there with the
error, as a rebuild does. The progress stays at the last range that was written. From then on the same
process rebuilds and catches up that projection by applying the events, where the
[error handling](/events/async-daemon/errors#error-handling) of the daemon decides whether such an event is
skipped.

One difference is known. A member that an older event does not have reads as the default of its .NET type
(`null`, `0`, `false`), as it does when the event is deserialized. If an event class initializes such a member to
something else, as in `public string Status { get; init; } = "new";`, the deserialized event has that value and
the SQL rebuild does not see it. Turn the SQL rebuild off for such a projection:

```cs
public class FlatImportProjection: FlatTableProjection
{
    public FlatImportProjection(): base("import_history", SchemaNameSource.EventSchema)
    {
        // Always rebuild by applying the events
        UseSqlRebuild = false;

        // ...
    }
}
```

The SQL rebuild is used for a flat table projection that is registered by itself. A flat table projection
inside a composite projection is rebuilt with the composite.

#### Rebuilding with several tenants <Badge type="tip" text="10.8" /> {#rebuilding-with-several-tenants}

A flat table has no tenant column, so the rows of all tenants of a database are in one table and cannot be told
apart. With conjoined tenancy, and with `UseTenantPartitionedEvents`, a rebuild is therefore for the whole store:

```cs
using var daemon = await store.BuildProjectionDaemonAsync();

// Empties the table, then replays the events of every tenant
await daemon.RebuildProjectionAsync("import_history", cancellationToken);
```

A rebuild of one tenant, `RebuildProjectionAsync("import_history", "tenant1", cancellationToken)`, is refused with a
`NotSupportedException`, and nothing is changed. The same holds for a composite projection with a flat table in it.
Before 10.8, both rebuilds failed under `UseTenantPartitionedEvents` with the error `column "tenant_id" does not
exist`.

#### Upgrading from the upsert functions <Badge type="tip" text="10.8" /> {#upgrading-from-the-upsert-functions}

Nothing has to be done when you upgrade. Marten no longer creates the `mt_upsert_{table}_{event type}`
functions and no longer calls them. The functions that an earlier version created stay in the database. They
are not part of Marten's schema model any more, so `ApplyAllConfiguredChangesToDatabaseAsync()` leaves them
alone and `AssertDatabaseMatchesConfigurationAsync()` does not report them as a difference. A migration never
drops them.

The left-over functions do no harm. To remove them, ask for it once every node that writes to the database runs
10.8 or later, because an older node still calls them:

```cs
// The functions that were dropped, in every database of the store
var dropped = await store.Advanced.DropUnusedFlatTableFunctionsAsync(cancellationToken);
```

This looks for the functions of the flat table projections that are registered now, by their exact names, and drops
the ones that wrote to that projection's table. It never drops the upsert function that Marten 8 and earlier created
for a document, even when that has the same name. You can call it again at any time. Marten never does this by itself.

The function of a projection or an event type that you no longer have is not found that way. Drop it yourself, by
its name. The functions are named after the table and each of its event types, in lower case. Do not drop by the
pattern `mt_upsert_%` in a database that an application on Marten 8 or earlier still uses, because the documents of
those versions have functions named `mt_upsert_{document}`:

```sql
DROP FUNCTION IF EXISTS mt_upsert_import_history_importstarted;
DROP FUNCTION IF EXISTS mt_upsert_import_history_importprogress;
DROP FUNCTION IF EXISTS mt_upsert_import_history_importfinished;
```

::: info Errors in the async daemon
By default in Marten 10, an async aggregation projection [parks a failing identity](/events/async-daemon/errors#parking-a-failing-identity)
and keeps going. A flat table projection has no single identity to park, so when it throws while applying an event, the whole projection
**pauses** instead. See [error handling](/events/async-daemon/errors#error-handling) for the choices you have.
:::

### Decrementing Columns {#decrementing-columns}

`Decrement()` is the opposite of `Increment()`. It subtracts a value from the event, or 1 when you only give it a column name:

<!-- snippet: sample_flat_table_decrement -->
<a id='snippet-sample_flat_table_decrement'></a>
```cs
Project<CrateLoaded>(map =>
{
    map.Increment(x => x.Tonnes);
    map.Increment("crates");
});

Project<CrateRemoved>(map =>
{
    // Subtract a value from the event
    map.Decrement(x => x.Tonnes);

    // Subtract 1
    map.Decrement("crates");
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/projection_option_samples.cs#L63-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_flat_table_decrement' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Watch the starting value when a decrement is the event that creates the row. `Decrement(x => x.Tonnes)` starts the column at
the negative of the event's value, but `Decrement("crates")` starts it at 0, not -1. `Increment("crates")` does count the
event that creates the row and starts at 1.

### Enums, Nullable Values, and Registered Value Types <Badge type="tip" text="8.x" />

`FlatTableProjection.Map(...)` honors three things on top of the property type
itself:

1. **Enum columns** follow `StoreOptions.Advanced.DuplicatedFieldEnumStorage`,
   which defaults to your serializer's `EnumStorage`. Set it explicitly when
   you want to lock the column type:

   ```cs
   var store = DocumentStore.For(opts =>
   {
       opts.Connection(connectionString);
       // Store all duplicated-field-style enums (including FlatTableProjection
       // columns) as text. The matching table column should be `varchar`/`text`.
       opts.Advanced.DuplicatedFieldEnumStorage = EnumStorage.AsString;

       opts.Projections.Add<MyFlatProjection>(ProjectionLifecycle.Inline);
   });
   ```

   With `EnumStorage.AsString`, `Map(x => x.Status)` writes `Status.ToString()`
   into a text column. With `EnumStorage.AsInteger` (the default for the
   built-in JSON serializers), the same call writes the underlying integer
   value into an int column. Make sure the column type you declare on
   `Table.AddColumn<T>(...)` matches your `DuplicatedFieldEnumStorage` setting.

2. **Nullable enums and nullable value-typed properties** are handled
   automatically — when the property value is `null`, Marten writes `DBNull`;
   otherwise the same enum / value-type projection rules apply. The target
   column needs to be marked `AllowNulls()` (or otherwise be nullable).

3. **Registered value types** (e.g. Vogen-style single-value wrappers
   registered through `opts.RegisterValueType<TWrapper>()`) are unwrapped to
   their inner primitive automatically. `Map(x => x.MyValueObject)` projects
   the value type's inner property into the column without any manual
   `cfg.Map(x => x.MyValueObject.Value, "...")` workaround. The column type
   should match the wrapped primitive (e.g. `Table.AddColumn<int>(...)` for a
   `record struct WrapperId(int Value)`).

::: warning
Prior to Marten 8.x, `FlatTableProjection` ignored
`DuplicatedFieldEnumStorage` and could not handle registered value types or
nullable wrappers. Mapping a `string` enum column threw
`Writing values of '<EnumType>' is not supported for parameters having
NpgsqlDbType 'Integer'`, and mapping a registered value-type property threw
`Can't infer NpgsqlDbType for type <Wrapper>`. See
[#4290](https://github.com/JasperFx/marten/issues/4290) and
[#4291](https://github.com/JasperFx/marten/issues/4291).
:::

### Partial-Mapping Events (Update-Only) <Badge type="tip" text="8.x" /> {#partial-mapping-events-update-only}

When an event mapped into a `FlatTableProjection` does not populate every non-primary-key
column on the target table, Marten writes that event with an **UPDATE-only** statement:

```sql
-- For an event that maps only the `field` column:
UPDATE proj SET field = $2 WHERE id = $1
```

Events that map **every** non-PK column still use the original `INSERT … ON CONFLICT DO UPDATE`
form so they can both create and update rows.

This means partial-mapping events are **safe against NOT NULL constraints** on columns they
don't populate — they cannot create a half-populated row. It also means that if a partial
event fires for a stream whose row does not yet exist, the UPDATE matches zero rows and is
a no-op. Streams should therefore start with a full-mapping event that can create the row.

::: warning
Prior to Marten 8.x, all events generated `INSERT … ON CONFLICT DO UPDATE`. If your table
had NOT NULL columns not populated by every event, appending those events would raise
`23502: null value in column "…" violates not-null constraint`. The partial-mapping
UPDATE-only behavior resolves this.
:::

### Two event types with the same name <Badge type="tip" text="10.8" />

Two event types with the same simple name from different namespaces are stored under one event type name. Before
10.8 they also shared one upsert function, and both were written with whichever mapping was created last. A
`FlatTableProjection` that projects two such event types onto one table is refused when it is registered, with an
`InvalidProjectionException` that names both types. Project only one of them, or rename one.

::: tip
Since 10.8 a flat table projection's SQL is compiled when the store is built. Before, it was compiled only when Marten
listed the schema objects, so under `AutoCreate.None` (with the schema applied by a separate migration) every save
through a flat table projection failed. Table names with upper-case letters, a `SetValue()` text containing a quote,
and a primary key read from a nested member of the event (`x => x.Customer.Id`) work as well.
:::

## Using EventProjection for Flat Tables

::: tip
The `EventProjection` approach shown below is more explicit code than `FlatTableProjection`, but it is also
more flexible. Use `EventProjection` when you need full control over the SQL being generated, need to access
event metadata through the `IEvent<T>` envelope, or when the declarative `FlatTableProjection` API does not
support your use case. The tradeoff is that you are writing raw SQL yourself, so you are responsible for
getting the SQL correct and handling upsert logic on your own.
:::

As an alternative to the more rigid `FlatTableProjection` approach, you can use Marten's `EventProjection` as a
base class and write explicit SQL to project events into a flat table. This gives you complete control over the
SQL operations and full access to event metadata:

<!-- snippet: sample_import_sql_event_projection -->
<a id='snippet-sample_import_sql_event_projection'></a>
```cs
public partial class ImportSqlProjection: EventProjection
{
    public ImportSqlProjection()
    {
        // Define the table structure here so that
        // Marten can manage this for us in its schema
        // management
        var table = new Table("import_history");
        table.AddColumn<Guid>("id").AsPrimaryKey();
        table.AddColumn<string>("activity_type").NotNull();
        table.AddColumn<string>("customer_id").NotNull();
        table.AddColumn<DateTimeOffset>("started").NotNull();
        table.AddColumn<DateTimeOffset>("finished");

        SchemaObjects.Add(table);

        // Telling Marten to delete the table data as the
        // first step in rebuilding this projection
        Options.DeleteDataInTableOnTeardown(table.Identifier);
    }

    // Use the IEvent<T> envelope to access event metadata
    // like stream identity and timestamps
    public void Project(IEvent<ImportStarted> e, IDocumentOperations ops)
    {
        ops.QueueSqlCommand(
            "insert into import_history (id, activity_type, customer_id, started) values (?, ?, ?, ?)",
            e.StreamId, e.Data.ActivityType, e.Data.CustomerId, e.Data.Started
        );
    }

    public void Project(IEvent<ImportFinished> e, IDocumentOperations ops)
    {
        ops.QueueSqlCommand(
            "update import_history set finished = ? where id = ?",
            e.Data.Finished, e.StreamId
        );
    }

    // You can use any SQL operation, including deletes
    public void Project(IEvent<ImportFailed> e, IDocumentOperations ops)
    {
        ops.QueueSqlCommand(
            "delete from import_history where id = ?",
            e.StreamId
        );
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/Flattened/using_event_projection_for_flat_tables.cs#L29-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_import_sql_event_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A couple notes about the `EventProjection` approach:

* **Schema management** -- The `Table` model comes from the [Weasel](https://weasel.jasperfx.net/) library. Adding it
  to `SchemaObjects` allows Marten's built-in schema management to create and migrate the table automatically. See the
  [Weasel documentation](https://weasel.jasperfx.net/) for the full schema-object model.
* **Batched execution** -- The `QueueSqlCommand()` method doesn't execute inline. Instead, it adds the SQL to be executed
  in a batch query when you call `IDocumentSession.SaveChangesAsync()`. This batching reduces network round trips to the
  database and is a consistent performance win.
* **Event metadata access** -- The `Project()` methods use `IEvent<T>` envelope types, giving you access to event metadata
  like timestamps, version information, and stream identity. This is something the declarative `FlatTableProjection`
  cannot currently provide.
* **Full SQL control** -- You can write any SQL you need: inserts, updates, deletes, or even complex statements with
  subqueries. This is useful when your projection logic doesn't fit the `Map`/`Increment`/`SetValue` patterns of
  `FlatTableProjection`.
