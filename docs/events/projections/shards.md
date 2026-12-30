---
description: "Split one async projection into several shards that share the streams between them, so that it can run on more than one node and one slow stream doesn't hold up the rest."
---

# Running a Projection in Several Shards <Badge type="tip" text="10.8" />

An async projection runs as one shard: one agent on one node reads its events in order, applies them, and records how
far it is. However many nodes you have, a single busy projection stays on one of them, and one failing or slow page of
events holds up all of its documents.

Give the projection a shard count, and it is split into that many shards. Each one has a part of the streams:

<!-- snippet: sample_projection_shard_count -->
<a id='snippet-sample_projection_shard_count'></a>
```cs
// Four shards, each with a quarter of the streams
opts.Projections.Add(new ParcelProjection(), ProjectionLifecycle.Async,
    asyncConfiguration: options => options.ShardCount = 4);

// The same for a snapshot
opts.Projections.Snapshot<ParcelTotal>(SnapshotLifecycle.Async, options => options.ShardCount = 4);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/ShardCounts/one_projection_in_several_shards.cs#L105-L114' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_projection_shard_count' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each shard has its own agent, its own loader and write batches, and its own row in `mt_event_progression`. An event is
applied by exactly one of them, the one that has the event's stream.

The number is a power of two from 1 to 1,024. The default is 1. Nothing changes for a projection that doesn't set it.

## When it helps

- **The projection keeps one node busy.** With
  [Wolverine-managed distribution](/events/async-daemon/#distributing-work-with-wolverine) and one database, each shard
  is one more agent for the leader to place, and the shards are spread over the nodes.
- **The time goes into applying events and writing documents.** Enrichment that reads other documents, or large
  documents, are typical. The shards do that work at the same time, also on one node.
- **Rebuilds take too long.** A rebuild replays all shards at the same time.
- **One bad stream must not stop the others.** A shard that is paused holds up its own streams, and the other shards go
  on. If a failing stream is the only problem, [parking it](/events/async-daemon/errors#parking-a-failing-identity) is
  the better answer.

## When it doesn't

- **Reading the events is the slow part.** Every shard reads the whole sequence range and leaves out the streams of the
  others, so four shards read it four times. PostgreSQL computes a hash for every event it looks at.
- **The projection keeps up already.** More shards mean more queries, more connections and more rows to watch, and the
  documents are no newer for it.
- **You run several nodes on `HotCold`.** The shards *can* run on different nodes, because each has its own lock. But
  [HotCold gives no node a fair share](/events/async-daemon/#projection-distribution): the first node to start usually
  takes every lock.
- **You have a database per tenant.** The daemon and Wolverine keep all shards of one database on one node, to hold down
  the number of connections.

Start with a small number, such as 2 or 4, and measure. The number of shards that work at the same time on one node is
also bounded by the [connection governors](/events/async-daemon/tuning#daemon-connection-governors), which allow four
loads and four writes per database by default.

### What we measured

One million small events in 100,000 streams, and a single stream projection that adds up a few numbers. PostgreSQL 17 in
Docker and one node of the application on the same machine, with 18 cores and the default daemon settings. Each number is
the median of three runs:

| | 1 shard | 4 shards | 16 shards |
| --- | --- | --- | --- |
| Rebuild | 37.1 s | 10.8 s | 10.1 s |
| Catching up from the first event in continuous mode | 37.3 s | 10.9 s | |
| Rebuild, with 25 ms of waiting for each page, as for a call to another service | 98.2 s | 26.1 s | |
| Only reading the events, all shards added up | 2.6 s | 4.5 s | 10.0 s |

- Reading is a small part of the work here, and four shards are more than three times as fast. That is the good case: the
  database had cores to spare, and the shards don't write the same documents.
- Sixteen shards are hardly faster than four on one node, because four loads and four writes run at a time. They cost the
  database more than twice as much reading.
- The database pays for the hash. A page of 500 events took 1.3 ms with one shard. With four it took 1.6 ms, because
  PostgreSQL looked at about 2,000 events to find 500, and all four shards do that. A database that is short of CPU can
  end up slower with more shards than with one.

Your numbers will be different, so try it with your own events.

## Which projections

A projection can have several shards when its identity is the stream:

- a [single stream projection](/events/projections/single-stream-projections) or an async snapshot
- a [multi stream projection](/events/projections/multi-stream-projections) that groups only with
  `IdentityFromStream<T>()`, and has no slice index

It has to be registered on its own, with `ProjectionLifecycle.Async`. These are refused when the store is built, with
an `InvalidProjectionException` that says why:

- event projections, flat table projections and subscriptions
- multi stream projections that group in any other way, by tags included
- [composite projections](/events/projections/composite) and their members
- projections resolved from your application's container
- every projection of a store with
  [per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning). There every tenant
  has a shard of its own already, and the numbers would multiply.

Events are applied in order within a stream, as always. There is no order between streams of different shards, so a
projection whose code reads the documents of *other* streams can see them earlier or later than before.

## Changing the number of shards {#changing-the-number-of-shards}

The number isn't changed in place once a projection has data. The old shards and the new ones have the same streams
between them, so events would be applied a second time. There are two ways to change it:

1. **Give the projection a new version**, as for any
   [blue/green deployment](/events/projections/rebuilding#blue-green-deployments-with-projection-versioning). Version 2
   with four shards builds its own table while version 1 keeps running on the nodes that still have it. This is the way
   in a rolling deployment.
2. **Rebuild the projection.** Deploy the new number to every node first, then
   [rebuild](/events/projections/rebuilding) it. The rebuild removes the progress of the old shards, and all new shards
   replay at the same time.

Until one of these has happened the new shards don't start. The daemon logs a warning once, and starting one by name
throws a `ShardStartException` with the reason `ShardStartFailureReason.ShardCountChanged`:

```text
Projection 'Parcels' (version 1) is registered with ShardCount = 4, but its documents were built with ShardCount = 1,
and shard 'Parcels:All' has progress in this database. The number of shards of a projection that has data isn't changed
in place, because events would be applied a second time. Give the projection a new version, rebuild it with this
configuration on every node, or set ShardCount back.
```

The same holds in the other direction. A node that still has the old number after a rebuild doesn't start its shards
beside the new ones.

::: warning
When you go back to a Marten before 10.8, give the projection a new version, or rebuild it there. An older Marten knows
nothing about ranges. It finds the position `9223372036854775807` for the projection's one shard, which Marten 10.8 writes
to keep such a node from applying every event again. The shard then runs and does nothing.
:::

If you [track projection definitions](/events/projections/definitions), a changed number is a change to the definition
that needs a rebuild. It can't be accepted with `AcceptProjectionDefinitionAsync()`: the shards don't start all the same.

## Rebuilding on one of several nodes {#rebuilding-on-one-of-several-nodes}

A [rebuild](/events/projections/rebuilding) runs on the node you start it on, and replays every shard of the projection
there, also the ones that normally run on other nodes.

While it runs, no shard of the projection starts on any other node. A start is refused with the reason
`ShardStartFailureReason.RebuildIncomplete`, and the shards start again when the rebuild is done. If the rebuild was
cancelled or its node went away, start it again: until one has finished, the documents are only partly built, and the
shards stay stopped.

A shard that was *already* running on another node isn't told. It stops at its next commit, because its progress was
removed. [Wolverine](/events/async-daemon/#distributing-work-with-wolverine) starts such a shard again after the rebuild.
`HotCold` [doesn't](/events/async-daemon/#a-shard-stopped-out-of-order), so stop the daemon on the other nodes before you
rebuild, or use a new version of the projection.

## Shard names

A stream belongs to one of 1,024 *slices*, for good. A shard has a range of slices, and the range is its shard key:

| `ShardCount` | Shards |
| --- | --- |
| 1 | `Parcels:All` |
| 2 | `Parcels:0000-0511`, `Parcels:0512-1023` |
| 4 | `Parcels:0000-0255`, `Parcels:0256-0511`, `Parcels:0512-0767`, `Parcels:0768-1023` |

You see these names wherever Marten names a shard: in `mt_event_progression`, in logs and metrics
(`marten.parcels.0000-0255.gap`), in parked identities and dead letters, and in the output of the `projections` command.
Each shard has its own position, lag and status. `WaitForNonStaleProjectionDataAsync()` waits for all of them.

There is one more row in `mt_event_progression`, `Parcels:All` with the position `9223372036854775807`, or one less while
the projection is rebuilt. It is no progress, and Marten doesn't report it as any. It is what keeps a node with another
configuration, or an older version of Marten, from running the projection as one shard beside the ranges.

### How a stream gets its slice {#how-a-stream-gets-its-slice}

The slice is the first ten bits of the SHA-256 of the stream's id. It is computed in the query that loads the events, so
there is no extra column, and nothing is written when events are appended. In SQL, for a store with Guid streams:

```sql
(get_byte(sha256(uuid_send(stream_id)), 0) << 2) | (get_byte(sha256(uuid_send(stream_id)), 1) >> 6)
```

And with string streams:

```sql
(get_byte(sha256(convert_to(stream_id, 'UTF8')), 0) << 2) | (get_byte(sha256(convert_to(stream_id, 'UTF8')), 1) >> 6)
```

`StreamSlices.For()` gives the same number in .NET. **This definition is permanent**: it never changes in a later
version of Marten. The exact bytes are:

- **Guid ids:** the 16 bytes in the order they are written as text, which is network byte order (RFC 9562). This is not
  the order of `Guid.ToByteArray()`.
- **String ids:** the UTF-8 bytes of the id as it is stored, with no normalization and no change of case.

The tenant isn't part of it, so the streams with one id in several tenants are in the same shard.

| Stream | SHA-256 starts with | Slice |
| --- | --- | --- |
| `00000000-0000-0000-0000-000000000000` | `3747` | 221 |
| `01234567-89ab-cdef-0123-456789abcdef` | `223e` | 136 |
| `6f9619ff-8b86-d011-b42d-00c04fc964ff` | `f23b` | 968 |
| `order-1` | `0baf` | 46 |
| `back\slash` | `1498` | 82 |
| `東京` | `1300` | 76 |

## What to know when it runs

- **Settings hold for each shard.** `BatchSize`, `MaximumHopperSize` and `MaxParkedIdentitiesPerShard` apply to every
  shard, so four shards hold up to four times as many events in memory.
- **Work on one stream goes to its shard.** Replaying or discarding a parked identity, `RebuildIdentityAsync()` and
  `RebuildSingleStreamAsync()` run in the shard that has the stream. On a node that runs other shards of the projection
  but not that one, they are refused with the reason `ShardNotRunningHere`.
- **Rebuilds go by sequence.** [Rebuilding by identity](/events/projections/rebuilding-by-identity) isn't available
  together with a shard count. A projection that asks for it is rebuilt by sequence, and the daemon logs why.
- **Side effects of a new version** start where the prior version was, also when it had another number of shards. When
  the prior shards were not equally far, the lowest position counts. Some side effects can then run twice, and none are
  left out.
