---
description: "Keep archived Marten events in separate PostgreSQL partitions so the active event tables stay small."
---

# Hot/Cold Storage Partitioning <Badge type="tip" text="7.25" /> {#hot-cold-storage-partitioning}

Marten can use PostgreSQL native table partitioning on the event and event stream data to keep the "hot" (active) and
"cold" (archived) events in separate partition tables. This is off by default. With it on, archiving a stream moves its
rows out of the active `mt_streams` and `mt_events` partitions, so the tables and indexes that your appends, reads and
the async daemon work against only hold the streams still in use.

::: tip Turn it on if your system archives whole streams
We strongly recommend turning this on when your system archives whole streams that are rarely read afterward: closed
accounts, completed orders, finished workflows. The active partitions then stay the size of your live data instead of
growing with your whole history, which is the point of archiving those streams. If your system rarely or never
archives a stream, leave it off. You would pay its cost on every write and get nothing back.
:::

It cannot be combined with [per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning),
which partitions the same tables by tenant instead. To turn it on:

<!-- snippet: sample_turn_on_stream_archival_partitioning -->
<a id='snippet-sample_turn_on_stream_archival_partitioning'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // Turn on the PostgreSQL table partitioning for
    // hot/cold storage on archived events
    opts.Events.UseArchivedStreamPartitioning = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/Optimizations.cs#L14-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_turn_on_stream_archival_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning Turning it on is a schema change
If you are turning this option on (or off) for an existing system, you may want to run the database schema migration
script by hand rather than trying to let Marten do it automatically. PostgreSQL cannot partition a table in place, so
the migration rebuilds `mt_events` and `mt_streams` (and the DCB tag tables, if you have any): it copies the old table
data, drops the old table, creates the new partitioned table, copies all the existing data back from the temporary
table, and finally drops the temporary table. That takes time and locks proportional to the size of your event store,
and will probably require system downtime. Turning it off again rebuilds the same tables the other way.
:::

## What it costs

Partitioning is not free. Every write to `mt_events` and `mt_streams` is routed to a partition, the primary keys
include `is_archived`, and [strict stream identity](#strict-stream-identity-after-archive), which comes on with
partitioning, adds one more insert for every new stream.

These numbers come from the CritterStackScalability RC performance rig: an Apple M5 Max running PostgreSQL, the same
Marten 10 build with partitioning on and off, medians of 3 interleaved rounds. Strict stream identity was on and off
with partitioning, as it now follows it, so the numbers include its insert for each new stream. They are measurements
from that rig, not guarantees, and your own hardware and workload will give different numbers.

| Workload | Partitioning off | Partitioning on | Difference |
| --- | --- | --- | --- |
| `BulkInsertEventsAsync()` (`COPY`), 10M events over 1M streams | 217.5k events/s | 85.7k events/s | about 2.5x slower |
| Plain append (quick append) | 4,707 ops/s | 4,425 ops/s | about 6% slower |
| `FetchForWriting()` and append | 4,542 ops/s | 4,336 ops/s | about 5% slower |
| Start a new stream | 4,957 ops/s | 4,705 ops/s | about 5% slower |
| Appends with the async daemon running | 4,903 ops/s | 4,470 ops/s | about 9% slower |

The bulk loading cost matters most for imports and migrations into a new event store. The 5 to 9% on everyday appends
is what a system pays all the time, in exchange for active tables that stay small as streams are archived.

## Strict Stream Identity After Archive <Badge type="tip" text="8.x" /> {#strict-stream-identity-after-archive}

::: tip
Unless you set it yourself, this setting follows `UseArchivedStreamPartitioning`: it is on when partitioning is on, and
off when partitioning is off or under per-tenant event partitioning. It matters most when stream identity is
generated **outside** of Marten — most commonly when the user is providing string keys themselves (order numbers,
external reference ids, etc.). With Marten-generated `Guid` ids, accidental reuse is vanishingly unlikely, so
turning it off to save the extra insert per new stream is reasonable.
:::

When `UseArchivedStreamPartitioning = true` is enabled, archiving a stream
physically moves its row from the active partition (`mt_streams_default`) to
the archived partition (`mt_streams_archived`). PostgreSQL requires the
partition key (`is_archived`) to be part of the primary key on a partitioned
table, so the effective stream-table PK becomes `(id, is_archived)`. That
means a fresh `StartStream` call with the same id as a previously-archived
stream **does not collide** — you can silently reuse the identity, ending up
with two rows: one active, one archived.

In the "classic" (non-partitioned) mode, archive merely flips
`is_archived = TRUE` on the existing row. The unique constraint on the id
still fires, so reuse throws `ExistingStreamIdCollisionException`. Without
extra configuration, the partitioning mode is therefore **less strict** about
identity reuse than the non-partitioned mode.

The `EnableStrictStreamIdentityEnforcement` flag gives you the strict behavior under both modes. This is what you get
when you turn partitioning on, written out:

<!-- snippet: sample_archiving_strict_stream_identity_with_partitioning -->
<a id='snippet-sample_archiving_strict_stream_identity_with_partitioning'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // Recommended companion when stream ids come from outside Marten
    // (especially string keys) and you also want hot/cold partitioning.
    opts.Events.UseArchivedStreamPartitioning = true;
    opts.Events.EnableStrictStreamIdentityEnforcement = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Archiving/archiving_documentation_samples.cs#L13-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_archiving_strict_stream_identity_with_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Under the hood Marten creates a sibling, **non-partitioned**
`mt_streams_identity` table whose primary key is just the stream identity
(`(id)`, or `(tenant_id, id)` under conjoined tenancy). Each `StartStream` is
rewritten to also INSERT into that table in the same prepared statement (via
a modifying CTE), and so is an append that creates a new stream in the Quick
append modes, so a duplicate identity raises a unique violation that
Marten translates into the same `ExistingStreamIdCollisionException` you'd
expect in non-partitioned mode. Archive does **not** touch
`mt_streams_identity`, so the identity row stays put and the protection
spans the active / archived divide. When the table is first created, Marten
fills it from `mt_streams`, so streams from before the flag was turned on are
covered too.

The flag is cheap — it adds a second tiny INSERT per stream creation — and the
practical reason for it is exactly the combination above. If you turn
partitioning off, the `mt_streams` primary key already enforces this and the
flag is unnecessary.
