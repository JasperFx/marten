---
description: Choose how to archive, compact, delete, skip, correct or mask events that Marten has already stored.
---

# Managing Stored Events

Events are meant to be immutable, and most of the time you leave them alone. This section covers the cases where you can't:
the event tables have grown too large, an event was wrong, or the data has to go.

## Which One Do I Need? {#choosing}

| You want to | Use | What happens to the events | Can it be undone? |
| --- | --- | --- | --- |
| Close a finished stream, but keep its history | [Archive the stream](/events/archiving) | Kept, and left out of normal reads | Yes, with `UnArchiveStream()` |
| Keep archived events out of the active tables | [Partition the event tables](/events/archive-partitioning) | Moved to separate partitions | Yes, but it rebuilds the tables again |
| Shorten a long stream that is still in use | [Compact the stream](/events/compacting) | Replaced by one snapshot event | No, unless your archiver kept a copy |
| Remove a stream for good | [Delete the stream](/events/deleting-streams) | Deleted | No |
| Ignore an event that was a mistake | [Mark the event as skipped](/events/skipping) | Kept, and no longer applied | Only with SQL |
| Store old events the way Marten would store them today | [Rewrite stored events](/events/rewriting) | Overwritten in place | No |
| Correct a few events | [Change single events in a session](/events/rewriting#changing-single-events-in-a-session) | Overwritten in place | No |
| Restructure a stream without changing its history | [Copy and transform the stream](/events/copy-and-transform-stream) | Kept, with a changed copy in a new stream | The original is still there |
| Mask sensitive values | [Remove protected information](/events/protection) | Overwritten in place | No |
| Forget one person's data on request | [Tayra](/events/protection#personal-data-and-crypto-shredding-with-tayra) | Unreadable once that person's key is deleted | No |

If a stream is finished and also long, or you can't decide between archiving and compacting, see
[Shrinking mt_events](/events/shrinking) for a side by side comparison.

::: warning
Take a backup before you use anything in this table that can't be undone, and try it on a copy of the database first.
:::

## What About My Projections?

None of these change a document that a projection has already built. If the document should reflect the change,
[rebuild the projection](/events/projections/rebuilding), or delete the document yourself.

A rebuild only sees the events that are left. Archived events are left out too, unless the projection sets
`IncludeArchivedEvents = true`. After you compact a stream, a projection other than the one you compacted to
can't replay the events that were removed.

If an event's shape changed and you only need to read the old version, you may not have to touch the stored events at all. See
[Event Versioning](/events/versioning).
