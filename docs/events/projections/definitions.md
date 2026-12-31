---
description: "Record each projection's definition, find out in a pull request what kind of rebuild a change needs, and notice at startup when a projection changed without a version bump."
---

# Tracking Projection Definitions <Badge type="tip" text="10.8" />

Whether a change to a projection needs a rebuild is decided by a person who remembers to bump the projection's
`Version`. That goes wrong in two ways:

- **The bump is forgotten.** The documents written before the change stay as they were, and nothing says so. The
  read model is a mix of two definitions.
- **The bump was not needed.** A new version means a new table and a replay of every event the projection reads.

Marten can describe each projection as a *definition*, compare two definitions, and say what the difference needs.
There are two places to use that:

1. [In a pull request](#the-check-in-a-pull-request), with no database: a lock file that is checked in, and a check
   that fails when a projection changed.
2. [At runtime](#tracking-definitions-in-the-database), as an opt-in: the store records the definition each
   projection's documents were built under, and reports a change that came without a version bump.

## What a definition is

A definition is a set of readable components for one projection name and version. It is not one hash.

| Part | Where it comes from | What it holds |
| --- | --- | --- |
| Structure | Read at runtime from types and member signatures | The kind of projection and its lifecycle, the document type and its members, the identity type, the handled event types with their kinds of handler (`Create`, `Apply`, `ShouldDelete`), the kinds of identity rule of a multi-stream projection, the stream type filter |
| Code | Hashed at compile time by the JasperFx source generator, which ships inside the Marten package | One hash for each conventional handler, one for the rest of the projection class, one for the options that only decide how the projection runs, and one for the class of the document |

The name and the version are the key. A version bump is a new definition, not a changed one.

Nothing reads a method body at runtime. The code hashes exist only for classes the source generator saw when the
application was compiled. See [the limits](#limits) for what it does not see.

## What a change needs

Comparing two definitions of the same projection gives one of five answers and the list of components that differ:

| Answer | When | How far to trust it |
| --- | --- | --- |
| Nothing | Every component is the same, or only event types were added and the store holds no events of those types | Reliable for what a definition holds. See [the limits](#limits) for what it does not hold |
| Unknown | Nothing that could be compared needs a rebuild, and something could not be compared: a projection class was renamed, or the earlier definition holds nothing about the projection. Also when a projection went from inline to async | You decide. If only a name changed, nothing is needed |
| Backfill a member | Members were added to the document, handlers changed with them, and nothing was removed | Advice. The check cannot tell whether the changed handlers only set the new member. Until a member can be backfilled without a version bump, the printed advice is to re-fold or to bump the version |
| Re-fold | A handler's code changed, a document member was removed or renamed, or event types were added that the store already holds | For a changed handler: low. A refactoring and a change in behavior look the same, and renaming a local variable trips it |
| New version | A document member changed its type, the identity or the document type changed, a handler or an event type was removed, an identity rule changed | Exact that every stored document is affected. Whether that becomes a new version or a rebuild in place is your choice |

The answer is a worst case: the least that is certain to be enough for what was compared.

## The check in a pull request

The `projections` command has a `definitions` action. It builds the application's host, never starts it, and opens
no database. Its earlier name, `projections fingerprint`, still works.

```bash
# Print the definition of every projection
dotnet run -- projections definitions

# Write the definitions to a lock file, and check that file in
dotnet run -- projections definitions --write projections.lock.json

# Compare the build with the lock file. Fails when they differ
dotnet run -- projections definitions --check projections.lock.json
```

`--check` prints, for each projection that differs, the components that changed and the answer, and exits with a
non-zero code. `--fail-on Refold` only fails for a change that needs a re-fold or a new version, and
`--fail-on NewVersion` only for one that needs a new version.

The way to use it: a pull request that changes a projection without touching the lock file fails the build. The
author bumps the version where the answer asks for it, then writes the lock file again. The diff of the lock file
shows a reviewer what kind of change it is.

A line that begins with `Recommendation:` says it in plain words, for example `3 of 13 members changed, 10 are rebuilt
without a change, as far as the definition shows`. After a version bump everything else is still compared, for each
member of a composite too, so you can see whether the bump was needed.

::: tip
Let CI publish the report where a reviewer reads it, and don't make it fail the build. A refactoring trips the code hash
as well, and a team that has to write the lock file again for every one of them soon does it without reading. At
runtime, start with [`ProjectionDefinitionTracking.Warn`](#tracking-definitions-in-the-database).
:::

The same check runs from a test:

<!-- snippet: sample_projection_definitions_lock_file_test -->
<a id='snippet-sample_projection_definitions_lock_file_test'></a>
```cs
// In a test project of the application. The lock file sits beside this test
// and is checked in. Run the test once with the environment variable
// JASPERFX_UPDATE_PROJECTION_LOCK=true to write it
public static void projections_match_the_lock_file(IHost host)
{
    // The host is built and never started, so no database is needed
    host.Services.AssertProjectionDefinitionsMatch("projections.lock.json");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ProjectionDefinitions/ProjectionDefinitionSamples.cs#L41-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_projection_definitions_lock_file_test' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The check has no database, so for added event types it cannot say whether the store holds events of those types.
It prints "Nothing or Re-fold" for that case.

## Tracking definitions in the database

Tracking is off by default. A store that does not turn it on gets no table, runs no extra query and writes no extra
log line.

<!-- snippet: sample_track_projection_definitions -->
<a id='snippet-sample_track_projection_definitions'></a>
```cs
services.AddMarten(opts =>
{
    opts.Connection(connectionString);

    opts.Projections.Add(new DefTripProjectionA(), ProjectionLifecycle.Async);

    // Record each projection's definition in mt_projection_definitions, and
    // log a warning when one changes without a version bump.
    // Record logs the change at information level instead, and
    // Throw refuses to run the projection until the change is cleared
    opts.Projections.TrackDefinitions(ProjectionDefinitionTracking.Warn);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ProjectionDefinitions/ProjectionDefinitionSamples.cs#L23-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_track_projection_definitions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With tracking on, the event store schema has one more table, `mt_projection_definitions`. It holds one row per
projection name and version, with three definitions as JSON:

- `clean`: the definition the stored documents were last fully built under
- `current`: the definition that ran last
- `history`: the definitions that were current before, up to 20

When `clean` and `current` differ, the documents are **mixed**: some were written under one definition and some
under another.

### When a definition is compared

| Lifecycle | When |
| --- | --- |
| Async | Each time one of the projection's shards starts on a database |
| Inline | The first time a session of the store saves events to a database, once per database for the life of the store |
| Live | Never. A live aggregation stores no documents |

### What happens

| Finding | What the store does |
| --- | --- |
| No row yet | Stores this build's definition as `clean` and `current` |
| The same as `current`, and not mixed | Nothing |
| Different from `current`, same version | Compares with `clean`, stores the new definition as `current`, and reports the change according to the mode. If the answer is *Nothing*, the new definition becomes `clean` as well and nothing is reported as mixed. If it is *Unknown*, the same, and it is reported once, in every mode without stopping the projection |
| The same as `current`, and mixed | Reports it again. A mixed state is reported at every start until it is cleared |
| The same as an entry in `history` | This node runs older code than another node has already run. See [rolling deployments](#rolling-deployments) |

The three modes differ in how a change is reported:

| Mode | A changed or mixed definition |
| --- | --- |
| `Record` | Logged at information level |
| `Warn` | Logged as a warning, with the changed components, the answer and how to clear it |
| `Throw` | The projection does not run, so no document is written under the changed definition. See below. When the answer is *Unknown*, it does run: Marten logs that once and records the new definition |

Under `Throw`:

- **An async shard is not started.** The daemon logs the refusal as a warning, once, and starts its other shards
  as usual. `IProjectionDaemon.StartAgentAsync()` for that shard throws a `ShardStartException` with the reason
  `ShardStartFailureReason.DefinitionChanged` and a `ProjectionDefinitionChangedException` as its inner
  exception. It is a refusal and not a fault, and it is not transient: every later start is refused the same way
  until the change is cleared.
- **No other node takes the shard over.** With the `HotCold` daemon, the node that refuses the shard keeps the lock
  for it. So in a rolling deployment a node that still runs the previous definition does not continue the
  projection, and the two definitions never take turns writing its documents. The projection is stopped for the
  whole cluster until you clear the change.
- **A session that would run an inline projection does not save.** `SaveChangesAsync()` throws a
  `ProjectionDefinitionChangedException` and nothing of the save is stored. The projection is compared again on
  the next save, so clearing the change lets the sessions through without a restart.

The exception names the database, and lists the changed components, the answer, and how to clear it.

`Throw` does not stop a projection when Marten can't tell whether it changed, for example after its class was renamed. A
harmless rename would stop it as well. So a real change that is made together with the rename is only one warning in the
log, which names the projection and the reason. Two things help against that:

- Rename a projection class in a change of its own, and change what it does in another one.
- Compare the lock file in CI. `projections definitions --check projections.lock.json` fails for *Unknown* too, unless
  you pass `--fail-on`.

An async projection that has no progress yet starts at the first event. So when a projection goes from inline to async
and nothing else changed, call `SubscribeAsInlineToAsync()` on its options, or it applies every event again to the
documents that are there. The comparison answers *Unknown* for that change and names the method, because a definition
does not hold where a projection starts. See
[migrating a projection from inline to async](/events/async-daemon/operations#migrating-a-projection-from-inline-to-async).

For added event types the store asks the database whether it holds any event of those types. With
`opts.Events.EnableEventTypeIndex` that is answered from an index. Without it the question is a scan of the events
table, so Marten gives it five seconds and otherwise takes it that such events exist.

### When Marten itself is upgraded

A new version of Marten can hash code in another way. The definitions recorded before can then not be compared with the
ones of today, and that is not a change to your projections. When a projection starts, Marten records its definition
anew, logs that once at information level, and does not take its documents for a mix. No projection is stopped for it,
under `Throw` either. A change to the structure is still found, and documents that were a mix before the upgrade stay
one.

A lock file from before the upgrade makes `--check` fail once, with one paragraph for all projections. Upgrade Marten
and write the file again in a change of its own, before you change a projection.

## Clearing a changed definition

A mixed state never clears by itself. There are three ways out:

- **Rebuild the projection.** When a rebuild of the whole projection finishes on a database, `current` becomes
  `clean`. See [Rebuilding Projections](/events/projections/rebuilding).
- **Accept the change.** Use this when the change did not alter what the projection writes, such as a
  refactoring. Nothing is rebuilt.
- **Bump the version.** The new version builds its own documents from the start and gets its own row.

<!-- snippet: sample_accept_projection_definition -->
<a id='snippet-sample_accept_projection_definition'></a>
```cs
// In every database of the store
await store.Advanced.AcceptProjectionDefinitionAsync("DefTrip", token);

// Or in the database of one tenant
await store.Advanced.AcceptProjectionDefinitionAsync("DefTrip", "tenant3", token);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ProjectionDefinitions/ProjectionDefinitionSamples.cs#L56-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_accept_projection_definition' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From the command line:

```bash
# In every database of the store. Asks for confirmation; --yes skips the question
dotnet run -- projections definitions --accept DefTrip

# In one database
dotnet run -- projections definitions --accept DefTrip --database tenant3
```

Accepting takes the definition the projection has in the build that runs the command. It can run before any node
has started the new build, as a step of a deployment, and the nodes then start with nothing to report.

A rebuild clears the state when it has replayed the whole projection to the end. A rebuild that failed, timed
out or was cancelled clears nothing.

## Reading the stored definitions

<!-- snippet: sample_fetch_projection_definitions -->
<a id='snippet-sample_fetch_projection_definitions'></a>
```cs
var definitions = await store.Advanced.FetchProjectionDefinitionsAsync(token);

foreach (var definition in definitions.Where(x => x.IsMixed))
{
    // The current definition compared with the one the documents were last built under
    var change = definition.Change!;

    Console.WriteLine(
        $"{definition.Name} v{definition.Version} in {definition.DatabaseIdentifier}: mixed since {definition.ChangedAt:u}");
    Console.WriteLine(change.Describe());
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ProjectionDefinitions/ProjectionDefinitionSamples.cs#L69-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_projection_definitions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### From a tool that doesn't know Marten <Badge type="tip" text="10.8" />

A monitoring tool such as CritterWatch reads the same rows through `IEventStore`, which every store of the Critter
Stack implements. Ask `TracksProjectionDefinitions` first: it is true when `TrackDefinitions()` is on, and touches no
database. Then `FetchRecordedProjectionDefinitionsAsync(databaseIdentifier, token)` returns, for each database, the
recorded definitions, what changed in a mixed one as values (the components, the answer and its caveat), and the
projections that database has no definition of yet. For a composite, each member says whether its documents were
kept or rebuilt with the composite's version. In 10.8 Marten rebuilds every member with its composite, so every member
says `Rebuilt`.

`SupportsRebuildByIdentity` and `FetchUnfinishedRebuildsByIdentityAsync(databaseIdentifier, token)` list every rebuild
by identity that started and didn't finish, abandoned ones included, with how it finds identities and how far it is.
It is one query over `mt_rebuild_plan` for each database. Neither call creates or migrates anything. Both are described
in [JasperFx's documentation](https://shared-libs.jasperfx.net/events/projection-definitions#for-a-monitoring-tool).

## Which members of a composite could keep their documents

A new version of a [composite projection](/events/projections/composite) rebuilds every member, also the ones that did
not change. Marten can report which members could keep the documents they have, and the reason for each one that could
not. You can read it before you deploy the new version:

```bash
# Compare this build with the lock file of the version that is deployed. No database is opened
dotnet run -- projections definitions --keep-report --against projections.lock.json

# Compare this build with what each database has recorded, for a store that tracks definitions
dotnet run -- projections definitions --keep-report

# Also write the report to a file
dotnet run -- projections definitions --keep-report --json report.json
```

::: warning
It is only a report. Marten 10.8 keeps nothing: a new version of a composite still rebuilds every member.
:::

From code:

<!-- snippet: sample_composite_keep_reports -->
<a id='snippet-sample_composite_keep_reports'></a>
```cs
// Compared with a lock file. No database is opened
var recorded = ProjectionDefinitionLock.ReadFrom("projections.lock.json");
var reports = store.Advanced.CompositeKeepReports(recorded.Entries.Select(x => x.Definition));

// Or with what every database has recorded, for a store that tracks definitions
reports = await store.Advanced.FetchCompositeKeepReportsAsync(token);

foreach (var report in reports)
{
    Console.WriteLine($"{report.Name}: {report.CouldKeep} of {report.Members.Count} could keep their documents");

    foreach (var member in report.Members.Where(x => !x.CouldKeep))
    {
        Console.WriteLine($"{member.Name}: {string.Join("; ", member.Reasons.Select(x => x.Text))}");
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ProjectionDefinitions/ProjectionDefinitionSamples.cs#L88-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_composite_keep_reports' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Two rules decide most of it:

- **Members that read each other's documents are kept together or not at all**, in both directions and whatever their
  stages. A member can read what a later stage writes.
- **Most reads can't be seen.** A member that overrides `EnrichEventsAsync()`, or is given a session in any other way,
  could load any document. As long as one such member doesn't say what it reads, a change to any member means that none
  of them could keep its documents. The report names the members that say nothing.

So say what your members read, on their options:

```cs
// It loads documents that another member writes
projection.Options.ReadsDocumentsOf<Customer>();

// Whatever it loads, no member of this composite writes it
projection.Options.ReadsNoOtherMember();
```

Adding these changes no document, and needs no new version and no rebuild. Marten does not check that they are true.

A member can also be ruled out by itself: an event projection, a flat table projection, a projection that implements
`IProjection` directly, one registered with `AddProjectionWithServices()`, and one whose documents are in the tables of
an EF Core `DbContext`.

The report does not look at the progress of a database or at its tables, and it is as blind as the definitions are. See
[the limits](#limits).

With `TrackDefinitions()`, the report from the databases reads `mt_projection_definitions` and changes nothing. It does
not create or migrate the table either, so you can run it against a database that the deployed version is using.

The [JasperFx documentation](https://shared-libs.jasperfx.net/events/projection-definitions) has an example of the
output and every reason.

## Multi-tenancy

The row is per projection and version in each database, not per shard and not per tenant.

- With conjoined tenancy, every tenant of a database runs the same build, so the database has one row for the
  projection.
- With a database per tenant, each tenant database has its own row. One database can be mixed while another has not
  seen the new build yet, and a change is accepted in one database or in all of them.
- A rebuild of one tenant inside a database does not clear the mixed state of that database. A rebuild of the
  whole projection does.

A store with many databases reports each finding once per projection in full. The other databases with the same
finding are logged at debug level, and `FetchProjectionDefinitionsAsync()` lists them all.

## Rolling deployments

During a rolling deployment two builds run at once. When a node starts a shard and finds that its own definition
is in the stored `history`, another node has already run newer code. The node logs that and **starts the shard
anyway**: this is detected and reported, never refused, in every mode. The documents the old node writes in the
meantime are written under the old definition, which is why the state stays mixed until a rebuild or an accept.

## Limits

- **Only what the source generator sees.** It hashes the projection class and the class of its document, with their
  base classes, when they are C# and in the project being compiled. It does not follow calls: a helper method in
  another class, an extension method, a service, or a helper that several groupers share can change behavior without
  changing any hash. The classes of a document's members, base classes in another assembly, lambdas passed at
  registration outside the class, serializer settings and F# code are not seen either. A
  [replay test](https://shared-libs.jasperfx.net/events/projection-definitions#a-replay-test-for-what-no-hash-can-see)
  finds a change there: recorded streams in, whole documents compared.
- **Side effects and runtime options need nothing.** A change to `RaiseSideEffects()`, or to an option such as
  `Options.BatchSize` or `Options.CacheLimitPerTenant` that the constructor sets to a constant, is listed and does not
  ask for a re-fold. Setting only the
  `Version` there is no change to the class, because a definition holds the version by itself. Every other statement of
  the constructor asks for a re-fold.
- **A projection without code hashes** still has its structure. An explicit `IProjection` and a class in an
  assembly built without the generator are compared by structure, and the comparison says "code not compared".
  An explicit projection can add components of its own by implementing `IProjectionDefinitionSource`.
- **EF Core projections.** `EfCoreSingleStreamProjection` and `EfCoreMultiStreamProjection` are described like any
  other aggregation. An `EfCoreEventProjection` is handed every event, so its definition holds the `DbContext`
  type and no handled event types, and its code is not hashed. The entity mappings of the `DbContext` are not
  part of any definition.
- **Flat table projections** are compared by their handled event types only. Their table and column mappings are
  not part of the definition yet.
- **Re-fold cannot tell a refactoring from a change in behavior.** It reports that code changed. Read the list of
  changed components before acting on it.
- **Backfill a member is advice.** Marten cannot backfill a member without a version bump yet.
- **A composite projection** has one version for all of its members, so the answer is the one of the member that
  needs the most. The members are compared one by one, also after
  a new version, and the [report on its members](#which-members-of-a-composite-could-keep-their-documents)
  shows which of them could keep their documents.
- **"The store holds no events of those types"** is cheap only with `opts.Events.EnableEventTypeIndex`.
- The table is created only for a store that tracks definitions. If the store does not create schema objects
  itself and the table is missing, the store logs one warning per database and compares nothing until the
  migration is applied.
