---
description: "Delete a Marten event stream and all of its events for good with TombstoneStream()."
---

# Deleting a Stream Permanently

[Archiving](/events/archiving) is a soft delete: the stream and its events stay in the database, just out of the way.
When the data really has to go, for example to purge a customer's records or to clean up after a
plan or workflow that should leave nothing behind, use `TombstoneStream()` instead. It is a **hard
delete** of the stream and every event in it:

<!-- snippet: sample_tombstone_stream -->
<a id='snippet-sample_tombstone_stream'></a>
```cs
await using var session = theStore.LightweightSession();

// Queue a hard delete of the stream, its events and their tag rows.
// Nothing touches the database until SaveChangesAsync.
session.Events.TombstoneStream(streamId);

// The string-keyed overload is used when StreamIdentity is AsString:
// session.Events.TombstoneStream("customer-123");

await session.SaveChangesAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Archiving/tombstoning_streams.cs#L270-L283' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tombstone_stream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`TombstoneStream()` has a `Guid` overload and a `string` overload, matching your
`StreamIdentity`. Calling the overload that does not match the store's configured identity throws
an `InvalidOperationException` right away, the same guard the other stream operations use. The
method is part of the shared `JasperFx.Events.IEventStoreOperations` contract, so code written
against that abstraction works the same way on Marten, Polecat and Fisher.

What `TombstoneStream()` does, compared with `ArchiveStream()`:

| | `ArchiveStream()` | `TombstoneStream()` |
| --- | --- | --- |
| Stream row in `mt_streams` | kept, marked archived (or moved to the archived partition) | deleted |
| Event rows in `mt_events` | kept, marked archived (or moved to the archived partition) | deleted |
| DCB tag rows (`mt_event_tag_*`) | kept | deleted |
| DCB tag versions (`mt_dcb_tag_version`) | kept; versions moved, and a row created for a tag that has none | deleted when no other stream carries the tag |
| Can be undone | yes, with `UnArchiveStream()` | no |
| Stream id can start a new stream | depends on partitioning and strict identity settings | yes |
| Projected documents | left alone | left alone |

Some details worth knowing:

* **It is queued.** Like every other `IDocumentSession` operation, nothing happens until you call
  `SaveChangesAsync()`, and the delete commits or rolls back with the rest of the unit of work.
* **It runs after the session's appends.** <Badge type="tip" text="10.6" /> Every event appended in the same
  `SaveChangesAsync()` is written first, whether you called `Append()` before or after `TombstoneStream()`, so an
  append to the stream you tombstone in the same save is deleted with it, DCB tags and all. Before 10.6 the delete
  ran first and such an append put the stream's events and tags back
  ([#6393](https://github.com/JasperFx/marten/issues/6393)). Polecat orders them the same way.
* **Tag rows go too.** For every registered DCB tag type, the stream's rows in that type's
  `mt_event_tag_*` table are deleted along with the events, so tag queries and
  `EventsExistAsync()` no longer find them. In `DcbStorageMode.HStore` the tags live on the event
  rows and leave with them. The tag's `mt_dcb_tag_version` row goes too once no other stream carries
  the tag, and a DCB boundary that read the stream's events can't save through the delete. See
  [what a tombstone erases](/events/dcb#what-a-tombstone-erases).
* **It is tenant scoped.** Under conjoined event tenancy the delete only reaches the session's
  tenant. Another tenant's stream with the same id is untouched.
* **A missing stream is a no-op.** Deleting a stream that does not exist, or that was already
  deleted, is not an error.
* **Every storage layout is covered.** The delete reaches the archived partition when
  `UseArchivedStreamPartitioning` is on, so archived streams can be deleted too, and the tenant's
  partition under `UseTenantPartitionedEvents`. Natural key rows are removed with the stream. With
  `EnableStrictStreamIdentityEnforcement`, the identity is released as well, so the same id can start
  a new stream afterwards.
* **Sequence numbers are not reused.** The event sequence is left alone. The deleted events'
  sequence numbers stay spent, so an async projection or subscription whose high water mark has
  already moved past them can never miss an event that later takes one of those numbers. Expect a
  gap in the sequence where the deleted events were.
* **Projected documents are left alone.** Nothing is "un-applied". Snapshots, single or multi
  stream projection documents and flat table rows built from the deleted events stay where they
  are. If they should go too, delete them in the same session with `session.Delete<T>(id)` or
  `session.DeleteWhere<T>()`.

::: warning
There is no way to recover a deleted stream. If you need to keep the data for audit or historical
queries, archive the stream instead.
:::

::: tip
In Marten's internals, "tombstone" also names the bookkeeping stream Marten uses to fill gaps in the
event sequence after a failed append. That has nothing to do with `TombstoneStream()`, which takes
its name from the shared `IEventStoreOperations` contract.
:::
