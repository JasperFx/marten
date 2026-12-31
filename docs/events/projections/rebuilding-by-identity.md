# Rebuilding by Identity <Badge type="tip" text="10.8" />

A [projection rebuild](/events/projections/rebuilding) normally replays every event in the order it was appended. For
an aggregate that means the same document is loaded and written again for every page of events that touches it. On a
large event store, most of a rebuild is spent writing documents that a later event changes again.

A rebuild *by identity* works the other way round. Marten lists the projection's identities, which are the streams or
the [tag values](/events/projections/grouping-by-tags) it reads, loads all events of one identity, applies them from
nothing and writes the document once. The identities that changed last come first, so the documents people are looking
at are back early. The list is stored, so a rebuild that was interrupted carries on where it stopped.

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

It is the same for a projection that is grouped by a tag:

<!-- snippet: sample_rebuild_strategy_by_identity_on_a_tag_projection -->
<a id='snippet-sample_rebuild_strategy_by_identity_on_a_tag_projection'></a>
```cs
public class AccountStatementProjection: MultiStreamProjection<AccountStatement, Guid>
{
    public AccountStatementProjection()
    {
        // Every identity is the value of a tag, so Marten can list them...
        IdentityFromTag<BillingAccountId>();

        // ...and rebuild this projection one account at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
    }

    public void Apply(ChargePosted e, AccountStatement statement) => statement.Balance -= e.Amount;

    public void Apply(PaymentReceived e, AccountStatement statement) => statement.Balance += e.Amount;

    public void Apply(FeeCharged e, AccountStatement statement) => statement.Balance -= e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity_from_tags.cs#L22-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild_strategy_by_identity_on_a_tag_projection' title='Start of snippet'>anchor</a></sup>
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

The new tables of a [projection switchover](/events/projections/switchover#building-a-copy-by-identity) are filled by identity
as well, while the running projection goes on.

## Which projections

A projection is rebuilt by identity when all of this is true:

- Marten can list its identities. There are three ways:
  - Every identity is a stream: a single stream projection or snapshot, or a multi stream projection that groups only
    with `IdentityFromStream<T>()`.
  - Every identity is the value of a [DCB tag](/events/dcb): a
    [multi stream projection grouped by a tag](/events/projections/grouping-by-tags) that groups only with
    `IdentityFromTag<TTag>()`, or a [single-tag projection](/events/projections/single-tag-projections). Both tag
    storages can do it, the tag tables and `DcbStorageMode.HStore`.
  - The projection keeps a complete [slice index](#from-a-slice-index), for any other multi stream projection.
- A [composite projection](#composite-projections) is rebuilt as a whole, and all of its members have to meet these
  conditions.
- It starts at the first event, without `SubscribeFromSequence()` or a similar setting.
- It is registered directly, not resolved from your application's container for each batch.
- It runs asynchronously. An inline projection is rebuilt by sequence.
- It runs in one shard. A projection with a [shard count](/events/projections/shards) is rebuilt by sequence, with all
  of its shards at the same time.

Any other projection is rebuilt by sequence, even when you asked for `ByIdentity`. The daemon logs why, and publishes
the reason on `ShardState.RebuildStrategy`. These multi stream projections always fall back:

| The projection groups with | Why it is rebuilt by sequence |
| --- | --- |
| `Identity<T>()` or `Identities<T>()`, without a slice index | Marten can't run the delegate backwards to find the events of one identity |
| a custom grouper or slicer, without a slice index | the same |
| `TenancyGrouping.AcrossTenants`, without a slice index | one document takes events from every tenant |
| `RollUpByTenant()` | the events of a tenant can only be found by reading them all |
| `IdentityFromTag<TTag>()` together with `IdentityFromStream<T>()` | not supported yet |

### Tags or a slice index?

If you are on the first line, there are two ways out of it:

| | [Event tags](/events/projections/grouping-by-tags) | Slice index |
| --- | --- | --- |
| Use it for | A new projection, or an identity that is worth tagging anyway, for example because a [consistency boundary](/events/dcb) uses it | A projection that already exists |
| What changes | The projection groups with `IdentityFromTag<TTag>()`, and the events are tagged when they are appended | One line, `Options.UseSliceIndex(SliceIndexRetention.Full)`. The grouping stays as it is |
| What it costs | A tag for each event, which every projection over the same tag shares | A row in `mt_slice_index_*` for each event and document, for each projection |
| Events you already have | Need their tags added first. An event without a tag belongs to no document | Are recorded by the first rebuild, which goes by sequence |

With neither of them the projection is rebuilt by sequence. That always works, and for a small projection it is good
enough.

### From a slice index

A [slice index](/events/projections/multi-stream-projections#grouping-that-can-park-a-failing-identity) records for every
event which identities it went to, whatever the grouping rules are. A rebuild needs all of it, so ask for the whole
history:

<!-- snippet: sample_rebuild_strategy_by_identity_from_a_slice_index -->
<a id='snippet-sample_rebuild_strategy_by_identity_from_a_slice_index'></a>
```cs
public partial class InvoiceTotalProjection: MultiStreamProjection<InvoiceTotal, Guid>
{
    public InvoiceTotalProjection()
    {
        // Marten can't turn this around and ask for the events of one invoice...
        Identity<InvoiceLineBooked>(x => x.InvoiceId);

        // ...so record which invoices every event went to, and keep all of it...
        Options.UseSliceIndex(SliceIndexRetention.Full);

        // ...and rebuild this projection one invoice at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
    }

    public void Apply(InvoiceLineBooked e, InvoiceTotal invoice) => invoice.Amount += e.Amount;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/rebuilding_by_identity_from_a_slice_index.cs#L26-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild_strategy_by_identity_from_a_slice_index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The rebuild goes by sequence, and writes the index again on the way, when the index can't be trusted to be complete:

- Its retention is anything but `SliceIndexRetention.Full`. The plain `UseSliceIndex()` keeps only what parking needs.
- It was turned on when the projection already had events, or the projection ran without it for a while.
- The grouping code changed since the index was written, or can't be compared because the grouping is outside the
  projection's own class.
- It was asked to run a custom grouping again, with `RerunCustomGroupingOnReplay()`.
- The projection groups across tenants and only one tenant's shard is rebuilt.

So the first rebuild after you turn the index on goes by sequence, and the next one by identity.

#### Taking the index along to a new version

Every version of a projection has a slice index table of its own, so the first rebuild of a new version goes by sequence
and writes the index again. A new version that changes what is in the documents, and not who gets which event, can take
the old version's index along:

<!-- snippet: sample_taking_the_slice_index_along -->
<!-- endSnippet -->

It's off by default. Marten copies the rows from the old table when the first rebuild by identity of the new version
starts, and not when the application starts, so nobody waits for a copy at startup. The old version may go on running,
and an interrupted copy carries on where it stopped. Keep the old version's table until that rebuild is done.

The rebuild goes by sequence instead, and says why in the log, when the old index isn't complete, when anything that
decides who gets an event is different, or when the projection class reads its own `Version`. That rebuild writes the new
index, so the next one can go by identity.

Don't turn it on for a version that changes a grouping helper in another class. Marten can't see that change, and the
rows would still be the old helper's answers.

#### What Marten can't see

Marten can't see events that were rewritten in place, changed upcasters, or changed code of a grouping helper in another
class. Rebuild by sequence after such a change.

## Composite projections

<Badge type="tip" text="10.8" />

A [composite projection](/events/projections/composite) is rebuilt one stage after the other: every document of the
first stage, then every document of the second, and so on. Set the strategy on the composite, and let the members of the
later stages say what they read:

<!-- snippet: sample_declaring_reads_of_a_composite_member -->
<a id='snippet-sample_declaring_reads_of_a_composite_member'></a>
```cs
opts.Projections.CompositeProjectionFor("Orders", composite =>
{
    composite.Add<StageOrderProjection>();

    // Where the projection is registered, so its class stays as it is
    composite.Add<StageOrderLineProjection>(o =>
    {
        o.ReadsDocumentsOf<StageOrder>();
        o.UpstreamStateIsEnough = true;
    }, stageNumber: 2);

    composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Daemon/composites_rebuilt_by_identity.cs#L121-L137' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_reads_of_a_composite_member' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a running composite a later stage sees every state an earlier document goes through. In a rebuild by identity it sees
each document once, finished, and for a document that no longer exists only that it was deleted. Marten can't tell
whether that is enough for a member, so the member has to declare it:

| Declaration | Says | Needed for |
| ----------- | ---- | ---------- |
| `ReadsDocumentsOf<T>()` | It loads or queries documents of `T`, which another member writes. | A member that is given a session, for each such type |
| `ReadsNoOtherMember()` | Whatever it loads, no member of this composite writes it, itself included. | A member that is given a session and reads none of the others |
| `UpstreamStateIsEnough = true` | Seeing each document of an earlier stage once, in its final state, is enough. For a deleted document it is enough to know that it was deleted. | A member that takes or reads documents of an earlier stage |

Declare it where the projection is registered, as above. The [definition](/events/projections/definitions) of a
projection includes a hash of its class, so a new line in the constructor is a change to the projection's code, and a
line in the registration isn't. Without `RebuildStrategy.ByIdentity` on the composite none of the three does anything.

::: warning
Marten can't check the promise of `UpstreamStateIsEnough`. If it is wrong, the rebuild finishes and the documents are
wrong. A `Customer` document that keeps an order's total after the order was deleted must not set it: rebuilt by
identity, the deleted order is only known as deleted, so its total was never there. A document that removes its own data
when the order goes away may set it. The default is `false`, and then the composite is rebuilt by sequence, which is
always right.
:::

Both cases are shown with their code in the
[JasperFx documentation](https://shared-libs.jasperfx.net/events/rebuilding-by-identity#when-finished-documents-are-enough),
together with every reason a composite goes by sequence.

What the members hand to later stages is kept in two tables, `mt_rebuild_output` and `mt_rebuild_input`. Marten creates
them only for a store that has a composite projection with this strategy. Under `AutoCreate.None`, apply the migration
before you deploy the first one.

A document that was deleted and created again is handed to later stages as deleted and then in its final state. Only its
last deletion is kept. A projection that counts deletions, or that keeps something across one, must not set
`UpstreamStateIsEnough`.

A rebuild by identity also tells a member of the deletion of a document that was created and deleted within one page. A
running composite [never makes a document from such a deletion alone](/events/projections/composite#documents-that-came-and-went-within-one-page),
but a rebuild can't tell where the pages ended. Take a status document per order that says "there" or "gone": an order
that was placed and cancelled within one page has no status while the composite runs. After a rebuild by identity it is
"gone", as every other cancelled order is.

A document that is only made from documents of earlier stages has a revision that counts how often it was stored, so after
a rebuild it starts again at 1. A client that still holds an older, higher revision of such a document passes the revision
check with it. Have clients load it again after a rebuild.

Members of a composite don't park. A failing event stops the rebuild, or is skipped if the rebuild error options say so.

## What happens

1. The shard stops, and the projection's documents and progress are removed, as in any rebuild.
2. The current high water mark becomes the rebuild's *ceiling*. Marten stores it in `mt_rebuild_plan` and fills
   `mt_rebuild_queue` with every identity that has at least one event the projection reads at or below the ceiling.
   Archived events are left out, as they are for the running projection.
3. The queue is worked through in pages. A page's documents and its rows of the queue are committed in one
   transaction, so a page is either done or still queued. Side effects don't run.
4. After the last page, the projection's progress is set to the ceiling. When the shard starts again it continues from
   there, and applies whatever was appended in the meantime.

The streams are found in `mt_events`, by the event types of the projection. The aggregate type of a stream plays no
part in it, so several projections over the same streams each find them. Tag values are found the same way, through the
`mt_event_tag_*` table of the tag type or the `tags` column of `mt_events`. An event that carries several values is
applied to the document of each of them, and an event without a tag of that type is nobody's, exactly as in the running
projection.

The `stream_id` column of `mt_rebuild_queue` holds the identity, a stream's id or the text of a tag value.

Like every rebuild, this one doesn't start the shard again when it is done. Under a hosted daemon the coordinator does
that.

All events of a page are in memory at once. If your streams are very long, or one tag value is on very many events, set
a smaller `RebuildByIdentityPageSize`.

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
  identity is parked and the rebuild goes on. It has no document until you replay it. Check
  `RebuildByIdentityStatus.Failed` after a rebuild.
- Otherwise the rebuild stops with the error and keeps its queue. Fix the projection, then resume.

An event that can't be read at all, because its data doesn't deserialize or its type is unknown, stops the rebuild
unless `RebuildErrors.SkipSerializationErrors` or `RebuildErrors.SkipUnknownEvents` says to skip it. A skipped event is
left out of its document and recorded as a dead letter once its page is committed.

## Multi-tenancy

- **Conjoined tenancy:** every tenant that has an identity to rebuild has its own plan and its own queue, all with the
  same ceiling. One tag value in two tenants is two identities. The tenants are worked through one after the other,
  newest identity first within each, and the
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
