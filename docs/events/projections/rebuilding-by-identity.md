# Rebuilding by Identity <Badge type="tip" text="10.8" />

A [projection rebuild](/events/projections/rebuilding) normally replays every event in the order it was appended. For
an aggregate that means the same document is loaded and written again for every page of events that touches it. On a
large event store, most of a rebuild is spent writing documents that a later event changes again.

A rebuild *by identity* works the other way round. Marten lists the streams the projection reads, loads all events of
one stream, applies them from nothing and writes the document once. The streams that changed last come first, so the
documents people are looking at are back early. The list is stored, so a rebuild that was interrupted carries on where
it stopped.

## Turning it on

It is opt-in. Ask for it on a projection:

<!-- snippet: sample_rebuild_strategy_by_identity_on_a_projection -->
<a id='snippet-sample_rebuild_strategy_by_identity_on_a_projection'></a>
```cs
public partial class LedgerProjection: SingleStreamProjection<GuidLedger, Guid>
{
    public LedgerProjection()
    {
        // Rebuild this projection one stream at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // How many streams are loaded, folded and committed together. 100 is the default.
        Options.RebuildByIdentityPageSize = 200;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity.cs#L27-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild_strategy_by_identity_on_a_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or make it the default for every projection that doesn't say otherwise:

<!-- snippet: sample_default_rebuild_strategy_by_identity -->
<a id='snippet-sample_default_rebuild_strategy_by_identity'></a>
```cs
// Every projection that can be rebuilt by identity is, unless it says otherwise
opts.Projections.DefaultRebuildStrategy = RebuildStrategy.ByIdentity;
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity.cs#L55-L58' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_default_rebuild_strategy_by_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The default is `RebuildStrategy.BySequence`, the ordinary rebuild. Nothing changes for a store that doesn't set either.

You start the rebuild the same way as any other, with `RebuildProjectionAsync()` on the daemon or with the
[command line](/configuration/cli).

## Which projections

A projection is rebuilt by identity when all of this is true:

- Every identity is a stream: a single stream projection or snapshot, or a multi stream projection that groups only
  with `IdentityFromStream<T>()`.
- It isn't a [composite projection](/events/projections/composite), or a member of one.
- It starts at the first event, without `SubscribeFromSequence()` or a similar setting.
- It is registered directly, not resolved from your application's container for each batch.
- It runs asynchronously. An inline projection is rebuilt by sequence.

Any other projection is rebuilt by sequence, even when you asked for `ByIdentity`. The daemon logs why, and publishes
the reason on `ShardState.RebuildStrategy`.

## What happens

1. The shard stops, and the projection's documents and progress are removed, as in any rebuild.
2. The current high water mark becomes the rebuild's *ceiling*. Marten stores it in `mt_rebuild_plan` and fills
   `mt_rebuild_queue` with every stream that has at least one event the projection reads at or below the ceiling.
   Archived events are left out, as they are for the running projection.
3. The queue is worked through in pages. A page's documents and its rows of the queue are committed in one
   transaction, so a page is either done or still queued. Side effects don't run.
4. After the last page, the projection's progress is set to the ceiling. When the shard starts again it continues from
   there, and applies whatever was appended in the meantime.

The streams are found in `mt_events`, by the event types of the projection. The aggregate type of a stream plays no
part in it, so several projections over the same streams each find them.

Like every rebuild, this one doesn't start the shard again when it is done. Under a hosted daemon the coordinator does
that.

All events of a page are in memory at once. If your streams are very long, set a smaller
`RebuildByIdentityPageSize`.

Filling the queue reads every event of the projection's types once. On a large store that is the slow part before
the first document comes back.

## Watching it

The plan row says how far a rebuild is. It is read from the database, so it works from any process, also when the
node that ran the rebuild is gone:

<!-- snippet: sample_read_rebuild_by_identity_status -->
<a id='snippet-sample_read_rebuild_by_identity_status'></a>
```cs
var database = (MartenDatabase)theStore.Storage.Database;
var stored = await database.ReadRebuildByIdentityStatusAsync(new ShardName("GuidLedger"));

// stored.State is Seeding, Rebuilding, Completed or Abandoned
// stored.Total, stored.Completed and stored.Failed count identities
// stored.Ceiling is the event sequence the rebuild goes up to
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity.cs#L192-L199' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_rebuild_by_identity_status' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

While a rebuild runs, the daemon also publishes the same numbers on `ShardState.RebuildProgress` after every page.

`EventsApplied` is always null on Marten, because `mt_rebuild_plan` has no column for it.

## When it is interrupted

A crash, a timeout or a failing event loses at most the page that was in flight. Then you choose:

<!-- snippet: sample_resume_rebuild_by_identity -->
<a id='snippet-sample_resume_rebuild_by_identity'></a>
```cs
// Do the rest of an interrupted rebuild, up to the ceiling it started with
await daemon.ResumeRebuildAsync("GuidLedger", tenantId: null, TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity.cs#L215-L218' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resume_rebuild_by_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ResumeRebuildAsync()` does the rest of the queue, up to the ceiling the rebuild started with. `RebuildProjectionAsync()`
starts over, with a new ceiling and a new queue. Or you give it up:

<!-- snippet: sample_abandon_rebuild_by_identity -->
<a id='snippet-sample_abandon_rebuild_by_identity'></a>
```cs
// Give up an interrupted rebuild. The projection is left empty and stopped, until it is rebuilt.
await daemon.AbandonRebuildAsync("GuidLedger", tenantId: null, TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity.cs#L263-L266' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_abandon_rebuild_by_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Until the rebuild is finished, the shard doesn't start. `StartAllAsync()` passes over it with a warning, and starting
it by name throws a `ShardStartException` whose `Reason` is `RebuildIncomplete`. Some of the documents already hold
every event up to the ceiling while the projection's progress is still 0, so a running shard would apply those events
a second time.

`AbandonRebuildAsync()` removes what the rebuild wrote and its queue, and leaves the projection empty. The shard stays
stopped after that too: started over an empty projection it would read every event as if it were new and run every
side effect again. The plan row stays in `mt_rebuild_plan` as `Abandoned` until you rebuild the projection, which is
the only way on.

The timeout of a rebuild by identity is an idle timeout: it runs out when no page was committed for that long, five
minutes by default, and filling the queue isn't counted. A rebuild that runs into it throws a `TimeoutException`,
keeps its queue, and can be resumed.

## When an event fails

- If the rebuild error options skip failing events (`RebuildErrors.SkipApplyErrors`), the event is left out and
  recorded as a dead letter.
- If the projection [parks a failing identity](/events/async-daemon/errors#parking-a-failing-identity), which is the default in Marten 10, that
  stream is parked and the rebuild goes on. The stream has no document until you replay it. Check
  `RebuildByIdentityStatus.Failed` after a rebuild.
- Otherwise the rebuild stops with the error and keeps its queue. Fix the projection, then resume.

An event that can't be read at all, because its data doesn't deserialize or its type is unknown, stops the rebuild
unless `RebuildErrors.SkipSerializationErrors` or `RebuildErrors.SkipUnknownEvents` says to skip it. A skipped event is
left out of its document and recorded as a dead letter once its page is committed.

## Multi-tenancy

- **Conjoined tenancy:** every tenant that has a stream to rebuild has its own plan and its own queue, all with the
  same ceiling. They are worked through one tenant after the other, newest stream first within each, and the
  projection's progress moves once, when the last tenant is done. `ReadRebuildByIdentityStatusAsync()` adds the
  tenants' plans up, and `ReadRebuildByIdentityPlansAsync()` returns each tenant's.
- **Tenant-partitioned events:** every tenant's shard has its own plan, queue and ceiling. Pass a tenant id to
  `RebuildProjectionAsync()`, `ResumeRebuildAsync()` or `AbandonRebuildAsync()` to work on one tenant. An unfinished
  rebuild of one tenant doesn't hold back the others.
- **A database per tenant:** every database has its own plan and queue, and you rebuild with the daemon of that
  database.

Each running rebuild counts against [`MaxConcurrentRebuildsPerDatabase`](/events/projections/rebuilding#capping-rebuild-concurrency).

## The old `UseOptimizedProjectionRebuilds` flag

`opts.Events.UseOptimizedProjectionRebuilds` is still obsolete and still does nothing. It does *not* turn this on, so
a store that kept the flag from Marten 7 rebuilds exactly as before. Use `RebuildStrategy` instead.

Marten 7's rebuild of that name found its streams through the aggregate type of the stream, which is often missing and
is wrong as soon as two projections read the same stream. This one reads the events.
