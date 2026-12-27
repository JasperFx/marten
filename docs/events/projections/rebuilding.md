---
description: "Rebuild Marten projections after a change, and deploy new projection versions without downtime."
---

# Rebuilding Projections

Projections can be completely rebuilt with the [async daemon](/events/async-daemon/) subsystem. Both inline
and asynchronous projections can be rebuilt with the async daemon.

Rebuilds can be performed via the [command line](/configuration/cli) or in code as below.

For example, if we have this projection:

<!-- snippet: sample_rebuild-shop_projection -->
<a id='snippet-sample_rebuild-shop_projection'></a>
```cs
public partial class ShopProjection: SingleStreamProjection<Shop, Guid>
{
    public ShopProjection()
    {
        Name = "Shop";
    }

    // Create a new Shop document based on a CreateShop event
    public Shop Create(ShopCreated @event)
    {
        return new Shop(@event.Id, @event.Items);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RebuildRunner.cs#L12-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild-shop_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

We can rebuild it by calling `RebuildProjectionAsync` against an async daemon:

<!-- snippet: sample_rebuild-single-projection -->
<a id='snippet-sample_rebuild-single-projection'></a>
```cs
private IDocumentStore _store;

public RebuildRunner(IDocumentStore store)
{
    _store = store;
}

public async Task RunRebuildAsync()
{
    using var daemon = await _store.BuildProjectionDaemonAsync();

    await daemon.RebuildProjectionAsync("Shop", CancellationToken.None);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/RebuildRunner.cs#L30-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild-single-projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If a rebuild has to happen while the system stays up, see [Rebuilding Projections Without Downtime](https://jasperfx.net/news/rebuilding-projections-without-downtime), and [Tenants Taking Turns](https://jasperfx.net/news/tenants-taking-turns) for limiting the work in flight when there are many tenants.

## Capping Rebuild Concurrency <Badge type="tip" text="9.13" /> {#capping-rebuild-concurrency}

Rebuilding fans out one rebuild "cell" per (projection × tenant/shard). On a wide store — many projections, or
`UseTenantPartitionedEvents` with many tenants — an unbounded fan-out can exhaust the database connection pool and
thrash the buffer cache. Marten caps the number of cells that run concurrently against one database:

```cs
// Explicit cap
opts.Projections.MaxConcurrentRebuildsPerDatabase = 6;
```

If you don't set it, Marten derives a conservative default from the Npgsql connection pool size:
`max(1, MaxPoolSize / 8)` — e.g. a 100-connection pool (the Npgsql default) allows 12 concurrent rebuild cells, a
20-connection pool allows 2. The fraction leaves headroom for application traffic during rebuild windows. Setting
the knob to zero or a negative number opts back into the historical unbounded fan-out.

Three things to know about the shape of the throttle:

- **It caps rebuild only.** Continuous catch-up is governed separately by
  `opts.Projections.MaxConcurrentEventLoadsPerDatabase` and `opts.Projections.MaxConcurrentBatchWritesPerDatabase`
  (both default 4) — see [Daemon Connection Governors](/events/async-daemon/tuning#daemon-connection-governors).
- **It's a two-layer model.** The cap bounds how many cells run at once; each cell still uses its own internal
  slice workers while it runs. A cap of 4 therefore means "4 rebuilding projections/tenants at a time," not 4
  concurrent database operations.
- **It does not bound memory.** Each rebuilding cell loads its own pages and builds its own batch. If a rebuild
  across many tenants runs a node short of memory, set `opts.Projections.TenantLoadBudget`. See
  [Bounding Daemon Memory with Per-Tenant Agents](/events/async-daemon/tuning#bounding-daemon-memory-with-per-tenant-agents).

For one-off operational rebuilds, the `--max-concurrent` flag on the [command line](/configuration/cli) overrides
the configured value for that run:

```bash
dotnet run -- projections rebuild --max-concurrent 2
```

The effective cap is surfaced to monitoring tools through the store's usage descriptor
(`EventStoreUsage.MaxConcurrentRebuildsPerDatabase`), so tools like CritterWatch can size their own rebuild
orchestration to match.

### Load-test evidence for the defaults

The `max(1, MaxPoolSize / 8)` cap and the load/write governor default of 4 are confirmed by the
`rebuildload` scenario in the `Marten.ScaleTesting` harness (marten#4884), which sweeps the three knobs
against many partitioned tenants rebuilding concurrently and samples `pg_stat_activity` +
`mt_event_progression` contention per configuration. The governing observation is that peak database
connections track the outer cap directly — **peak connections ≈ min(cap, projections) + 1** — so the cap,
not the inner slice workers, is the dominant connection driver, and the `MaxPoolSize / 8` fraction keeps peak
usage comfortably inside pool headroom (e.g. peak 9 against a 100-connection pool at cap 12). Wall-clock gains
flatten past a handful of concurrent cells (diminishing returns), and no `mt_event_progression` waiters appear
across the swept caps, so raising the cap trades pool headroom for little rebuild speedup once past ~4.
`EnableExtendedProgressionTracking` adds no measurable rebuild overhead at the scales tested. The
`rebuildload --databases N` sharded sweep confirms the cap is a **per-database** governor: when N
pooled shard databases rebuild concurrently, each shard's peak tracks the cap independently, so the
cluster footprint stays O(databases × per-database cap) rather than a shared blowup, with no
`mt_event_progression` contention across shards. Re-run `rebuildload` at your production pool size and
event volume before deviating from the defaults.

## Cancelling a Rebuild <Badge type="tip" text="9.13" />

`RebuildProjectionAsync` overloads accept a `CancellationToken`, including the per-tenant overload
(`RebuildProjectionAsync(name, tenantId, token)`) used with per-tenant event partitioning. Cancellation honors
this contract:

- Cancelling an in-flight rebuild leaves the cell's `mt_event_progression` row in a consistent state — either
  unchanged from before the rebuild or at the actual partial position the rebuild reached. Never a torn,
  in-between state.
- A subsequent `RebuildProjectionAsync` on the same (projection, tenant) cell completes successfully with no
  manual intervention — a rebuild always starts by resetting the cell, so a cancelled rebuild can simply be
  retried.

This is what makes it safe for operational tooling to expose a "cancel" affordance on long-running rebuilds.

## Bulk Copy Rebuild Writes <Badge type="tip" text="experimental" /> {#bulk-copy-rebuild-writes}

A projection rebuild has a property that continuous catch-up does not: after the projection's
existing rows are torn down, the entire rebuild write path is **insert-only** — the rebuild is
authoritative by definition, so there is no need for the `UPSERT` / `ON CONFLICT` machinery the
continuous path uses. PostgreSQL's binary `COPY` protocol is typically several times faster than
per-row `INSERT` for bulk loads, and Marten already uses it for `IDocumentStore.BulkInsertAsync`.

Opt in with:

<!-- snippet: sample_rebuilding_with_bulk_copy -->
<a id='snippet-sample_rebuilding_with_bulk_copy'></a>
```cs
builder.Services.AddMarten(opts =>
{
    opts.Connection("some connection string");

    // When a rebuild batch's document writes are pure inserts, flush them
    // through PostgreSQL binary COPY instead of the per-row INSERT path.
    opts.Projections.RebuildWithBulkCopy = true;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/rebuilding_documentation_samples.cs#L57-L68' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_with_bulk_copy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When enabled, a **rebuild** batch buffers document inserts and flushes them through the same
`COPY` (BulkWriter) machinery `BulkInsertAsync` uses — id assignment, `tenant_id`, the `data`
column, and every metadata column (version, last-modified, .NET type, soft-delete flags,
duplicated fields) are written exactly as the per-row path writes them, and the `COPY` runs
inside the batch's existing transaction so a failed rebuild cannot leak partially-copied rows.

This targets **event-to-document (`EventProjection`) rebuilds** — a projection whose handlers call
`IDocumentOperations.Insert(...)`, producing one new document per event. That shape is genuinely
insert-only across event pages, so it is safe today.

The dispatch degrades gracefully and is safe to leave on:

- Only **rebuild** batches are affected. Continuous (catch-up) projection execution always keeps
  the per-row `UPSERT` path — there is no behavior change there.
- If any non-insert document operation (update, upsert, patch, delete, ad-hoc SQL) shows up in the
  same batch, the buffered inserts drain back onto the ordinary per-row command path in their
  original order and the batch executes exactly as it would without the flag. A mixed batch simply
  doesn't get the `COPY` win.
- Aggregation / single-stream-snapshot projections re-store the same aggregate id across event
  pages during a rebuild; that is an `UPSERT`, not a pure insert, so those rebuilds continue to use
  the per-row path even with the flag on.

The flag defaults to `false`.

## Optimized Projection Rebuilds {#optimized-projection-rebuilds}

::: warning
`opts.Events.UseOptimizedProjectionRebuilds` is obsolete and does nothing
([#6211](https://github.com/JasperFx/marten/issues/6211)). It hasn't done anything since Marten 8.0. You can delete it
from your configuration.
:::

Marten 7.30 added an opt-in rebuild that rebuilt a single stream projection one stream at a time, newest stream first.
Marten 8.0 removed it. It was only correct when exactly one single stream projection read any given stream, and it
found its streams through `mt_streams.type`, which is often null. Setting `UseOptimizedProjectionRebuilds` has changed
nothing since then, and in Marten 10 the flag is marked `[Obsolete]`.

Every rebuild in Marten 10 is the full rebuild described at the top of this page: the projection's data is cleared and
its events are replayed from the start. To make a rebuild cheaper today:

- [Cap rebuild concurrency](#capping-rebuild-concurrency) so a rebuild doesn't starve the rest of the daemon.
- Turn on [bulk copy rebuild writes](#bulk-copy-rebuild-writes) for event-to-document projections.
- Use [projection versioning](#blue-green-deployments-with-projection-versioning) to build a new version beside the old
  one, so nothing waits for the rebuild.
- Rebuild [one stream](#rebuilding-a-single-stream) or one identity when only a few documents are wrong.

A rebuild that works through a projection one identity at a time, can resume, and reports its progress in identities is
planned for a later release under a new opt-in ([jasperfx#1321](https://github.com/JasperFx/jasperfx/issues/1321)). It
will not be switched on by the old flag, so a store that still sets it gets no silent change in behavior.

## Blue/Green Deployments with Projection Versioning {#blue-green-deployments-with-projection-versioning}

When deploying projection changes to production without downtime, you can use projection
versioning to run old and new projection versions in parallel:

1. **Increment `Version`** (or `[ProjectionVersion]`) on your projection class to create a new version that
   writes to separate database tables from the previous version
2. **Use Async lifecycle** for the new version so it can "catch up" to the current event
   sequence while the old version continues serving requests
3. **Deploy new nodes** ("green") running the updated code alongside existing nodes ("blue").
   The green nodes build the new projection version while blue nodes continue serving traffic
4. **Switch traffic** to the green nodes once the new projection has caught up

The `FetchForWriting()` API handles this transparently -- it provides strong consistency
regardless of the underlying projection lifecycle, so command handlers work correctly during
the transition period without code changes.

When using Wolverine's managed event subscription distribution
(`UseWolverineManagedEventSubscriptionDistribution = true`), projection shards are
automatically distributed across all nodes in the cluster, enabling parallel execution
of old and new projection versions.

For a deeper discussion of this deployment strategy, see
[Projections, Consistency Models, and Zero Downtime Deployments](https://jeremydmiller.com/2025/03/26/projections-consistency-models-and-zero-downtime-deployments-with-the-critter-stack/).

### Suppressing Side Effects During the Blue/Green Warm-up {#suppressing-side-effects-during-the-blue-green-warm-up}

A projection that raises [side effects](/events/projections/side-effects) (appended events or
published messages via `RaiseSideEffects()`) presents a problem for blue/green versioning: when the
new version (`V{n+1}`) starts as `Async` it catches up over the **entire** event history — including
the events the previous version already processed and already fired side effects for. Without a
guard, deploying a new version re-emits every one of those side effects.

Marten guards against that by default: `GateSideEffectsBehindPriorVersion` is **on** unless a projection
turns it off. You only need to set it to turn the gate off (`false`), for example when re-emitting
every side effect on a new version is what you want:

<!-- snippet: sample_rebuilding_gate_side_effects_behind_prior_version -->
<a id='snippet-sample_rebuilding_gate_side_effects_behind_prior_version'></a>
```cs
public class TripProjection : SingleStreamProjection<Trip, Guid>
{
    public TripProjection()
    {
        Version = 3;

        // On by default: side effects only fire for events the prior version (V2) never processed.
        // Set to false to opt out and let the new version re-emit them all
        GateSideEffectsBehindPriorVersion = false;
    }

    // Apply(...) methods and RaiseSideEffects(...) as usual
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/rebuilding_documentation_samples.cs#L12-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_gate_side_effects_behind_prior_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When the gate is on and a new version starts behind the highest prior version's persisted
progression mark `N`, the shard catches up in two phases, both inside its ordinary running agent:

1. **Warm-up** — the agent runs from its own progress up to `N` with side effects suppressed, so
   `RaiseSideEffects()` does not fire while the new version's documents are brought up to the point
   the prior version reached.
2. **Past the mark** — the same agent carries on past `N`, and side effects fire only for
   events past `N` — the ones the prior version never saw.

The warm-up no longer runs inside the agent's start path (jasperfx#598/#610), so a gated shard
starts as quickly as any other and reports its warm-up through its shard state
(`SideEffectsSuppressed` and `SideEffectGateMark`). To pace how many shards warm up at once, set
`opts.Projections.MaxConcurrentSideEffectGateWarmupsPerDatabase`. The old
`SideEffectGateTimeout` setting is obsolete and ignored.

Behavioral notes:

- **Resume after interruption** — the trigger is *own progress `< N`*, not *own progress `== 0`*. If
  the warm-up is interrupted (a crash or restart at `M < N`), the next start resumes the suppressed
  replay over `(M, N]` rather than re-emitting side effects from the beginning.
- **Failed warm-up leaves the shard paused** — if the warm-up throws, the shard is left
  `Paused` with the exception attached and no side effects fire over history the prior version
  already covered. Restarting the shard resumes the suppressed warm-up from its persisted progress.
- **Incompatible with `SubscribeFromPresent`** — subscribing from "present" deliberately ignores
  persisted progression, so there is no prior mark to gate against. The gate is skipped (logged at information level, since nobody chose that combination — the gate is on by default).
- **No-ops when not needed** — the gate never adds a warm-up phase for `Version == 1`, when the gate
  is turned off, or when the new version's own progress is already at/past the prior mark (a plain resume).
- **Accepted overlap window** — `N` is snapshotted when the new version starts. If an old version is
  still running and advances past `N` afterward, the new version can re-emit side effects for that
  `(N, old_final]` overlap. Stop the old version before (or as) the new one starts to avoid the
  window; fully coordinated drain-and-handoff is a separate concern.

### Keeping the Prior Version in the Same Deployment {#keep-prior-version}

With a separate green deployment, two builds have to run next to each other for as long as the new version catches up.
`KeepPriorVersion()` needs only one: the application you deploy runs both versions of the projection. Everybody keeps
reading the prior version while the new one is built, so raising `Version` can be an ordinary release:

<!-- snippet: sample_keep_prior_version -->
<a id='snippet-sample_keep_prior_version'></a>
```cs
public partial class InvoiceSummaryProjection: SingleStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceSummaryProjection()
    {
        Name = "InvoiceSummary";

        // This release adds Customer to the document, so the documents have to be built again
        Version = 3;

        // Everybody keeps reading version 2 until a later release removes this line
        KeepPriorVersion(2);
    }

    public override InvoiceSummary Evolve(InvoiceSummary snapshot, Guid id, IEvent e)
    {
        snapshot ??= new InvoiceSummary { Id = id };
        switch (e.Data)
        {
            case InvoiceSent sent:
                snapshot.Open += sent.Amount;
                snapshot.Customer = sent.Customer;
                break;
            case InvoicePaid paid:
                snapshot.Open -= paid.Amount;
                break;
        }

        return snapshot;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_samples.cs#L23-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

1. **Raise `Version` and add `KeepPriorVersion()`** with the version that is being served. Deploy as usual. The new version
   is built in a table of its own, and nothing changes for readers.
2. **Wait until the new version is `Promoted`.** It has caught up in every database then, and performs the
   [side effects](#keep-prior-version-side-effects). `projections rollouts` tells how far it is.
3. **Remove `KeepPriorVersion()`** in a later release. From then on everybody reads the new version.

If step 3 comes before the new version has caught up, the application does not start. It throws a
`ProjectionVersionNotServedException` before it accepts any traffic, because the release would otherwise serve incomplete
data. Going back to the release before step 1 is possible at any time, because its table was kept up to date. See
[going back](#keep-prior-version-going-back).

`KeepPriorVersion()` is available for single-stream and multi-stream projections with the `Async` lifecycle that are
registered on their own, and for a [composite projection](#keep-prior-version-composite) as a whole. It is not supported for
a projection to EF Core or other storage of its own, or for a document in a TimescaleDB hypertable. A projection can keep one
prior version.

::: warning
The code of the release runs **both** versions. Only the new version processes history again. The prior version goes on
where it was, with the new code. So the table of the prior version holds a mix: what was there comes from the old code, and
every document that gets a new event is written by the new code.

That is what you want for a bug fix, a new index, or a new member, which is absent from documents that get no new events. It
is not what you want when an existing member gets another meaning or type, or when events are grouped in another way. Use two
separate deployments for that, or give the prior version of a member of a [composite](#keep-prior-version-composite) its own
code with `Replace`.
:::

#### Which Version Does a Session Read? {#keep-prior-version-reading}

As long as `KeepPriorVersion()` is in the code, everything reads the prior version: `Query()`, `LoadAsync()`, compiled and
batched queries, `FetchForWriting()` and `FetchLatest()`. A read model that is not complete can't be read by accident. A
session can ask for the new version, for instance for a new version of an API that needs the new member:

<!-- snippet: sample_reading_the_new_projection_version -->
<a id='snippet-sample_reading_the_new_projection_version'></a>
```cs
// GET /v1/invoices/{id}: the version that is being served
public static async Task<InvoiceSummary> GetV1(IDocumentStore store, Guid id)
{
    await using var session = store.QuerySession();
    return await session.LoadAsync<InvoiceSummary>(id);
}

// GET /v2/invoices/{id}: needs Customer, so it needs the new version
public static async Task<(int Status, InvoiceSummary Body)> GetV2(IDocumentStore store, Guid id)
{
    await using var session = store.QuerySession(new SessionOptions
    {
        ProjectionVersions = { ProjectionVersionSelector.New("InvoiceSummary") }
    });

    try
    {
        return (200, await session.LoadAsync<InvoiceSummary>(id));
    }
    catch (ProjectionVersionNotReadyException)
    {
        return (503, null);
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_samples.cs#L85-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_the_new_projection_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ProjectionVersionSelector.New()` names a projection and not a version number, so it needs no change when the version is
raised again. The first use of the session throws a `ProjectionVersionNotReadyException` as long as the new version has not
caught up. A serializable session, which opens asynchronously, throws it when it opens.

Code that gives a correct answer from both versions can switch by itself as soon as the new version has caught up:

<!-- snippet: sample_reading_the_newest_ready_projection_version -->
<a id='snippet-sample_reading_the_newest_ready_projection_version'></a>
```cs
await using var session = store.QuerySession(new SessionOptions
{
    ProjectionVersions = { ProjectionVersionSelector.NewestReady("InvoiceSummary") }
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_samples.cs#L116-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_the_newest_ready_projection_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A new version has caught up when it is where the prior version was a moment ago, for every tenant and in every database. A
rebuild of the projection rebuilds the new version, which makes it "not caught up" until the rebuild is done. The choice is
made when the session opens. Nodes find out within a few seconds, so they may switch a few seconds apart.

#### SQL You Write Yourself {#keep-prior-version-sql}

Marten does not rewrite SQL that you write by hand. A table name in it stays that table: `mt_doc_invoicesummary_2` is
version 2 in every session, also after `KeepPriorVersion()` is removed. Ask the session for the name of the table instead:

<!-- snippet: sample_hand_written_sql_for_the_projection_version_of_the_session -->
<a id='snippet-sample_hand_written_sql_for_the_projection_version_of_the_session'></a>
```cs
// The table of the version that this session reads
var table = session.Schema.For<InvoiceSummary>();

var open = await session.QueryAsync<decimal>(
    $"select coalesce(sum((data ->> 'Open')::numeric), 0) from {table}");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_samples.cs#L132-L140' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hand_written_sql_for_the_projection_version_of_the_session' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`IQuerySession.Schema` follows the rules above. It gives the table of the prior version, and that of the new version in a
session that asks for it with `New()`, or with `NewestReady()` once the new version has caught up. After
`KeepPriorVersion()` is removed it gives the table of the new version. The SQL has no version number in it and needs no change.

- **Run the SQL in the session that gave the name**, and ask every session again. A session with `New()` throws the
  `ProjectionVersionNotReadyException` when it runs the SQL, not when it gives the name. A connection that you open yourself
  has no such check.
- **`IDocumentStore.Options.Schema` does not know the session.** It gives the table that is read by default: the one of the
  prior version for as long as `KeepPriorVersion()` is there, and the one of the new version after that.
- **The two tables can have different columns.** A new duplicated field is not in the
  [table of the prior version](#keep-prior-version-table), so read its value from the `data` column until
  `KeepPriorVersion()` is removed.

#### The Table of the Prior Version {#keep-prior-version-table}

The table of the prior version is never altered. That keeps the release that built it working, during the deployment and
after a rollback. So the current code uses the columns that the table has:

- A **new index** is only created for the new version.
- A **new duplicated field**, or one with another type, is only a column of the new version. A query on the prior version
  reads it from the JSON, which gives the same answer without the help of the column.
- A **new optional metadata column**, such as the correlation id, is only stored for the new version.
- Anything else that the table would need, such as soft deletes, is an error when the application starts.

An index that you give a name yourself needs the number of the version in that name, for example `idx_invoice_customer_3`,
because both tables exist at the same time and an index name is unique in a schema. The same name for both is a configuration
error.

Configuration that already does this with a constant, such as `c.Name = $"idx_invoice_{Version}_customer"`, needs no change:
Marten looks for the number of the new version in the name, and uses the number of the prior version there for the table of the
prior version. So the prior version keeps the index that it has. It works for every kind of index, and for `Duplicate()`.

#### Composite Projections {#keep-prior-version-composite}

A [composite projection](/events/projections/composite) keeps its prior version as a whole. The members have no version of
their own:

<!-- snippet: sample_keep_prior_version_composite -->
<a id='snippet-sample_keep_prior_version_composite'></a>
```cs
opts.Projections.CompositeProjectionFor("Orders", projection =>
{
    projection.Version = 53;
    projection.Add(new OrderProjection("53"));
    projection.Add(new OrderDetailProjection("53"), 2);
    projection.Add(new CustomerTotalProjection("53"), 3);

    // Every member runs in both versions, until a later release removes this line
    projection.KeepPriorVersion(52);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_composite_samples.cs#L14-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version_composite' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- Every member runs in both versions, with its own table and its own progression row. A stage reads what the stages before it
  made in the same version: `Updated<T>`, `AllReferenced<T>` and everything that a member loads from the session.
- One agent runs all members of a version. They commit together, so they are always equally far, they become ready together,
  and the side effects of all of them go over together.
- A session selects the version of the composite by its name, `ProjectionVersionSelector.New("Orders")`, and then reads that
  version of all of its documents.

The members can differ between the versions. Say what is different about the prior version:

<!-- snippet: sample_keep_prior_version_composite_members -->
<a id='snippet-sample_keep_prior_version_composite_members'></a>
```cs
opts.Projections.CompositeProjectionFor("Orders", projection =>
{
    projection.Version = 53;
    projection.Add(new OrderProjection("53"));
    projection.Add(new OrderDetailProjection("53"), 2);
    projection.Add(new CustomerTotalProjection("53"), 3);

    projection.KeepPriorVersion(52, prior =>
    {
        // New in version 53
        prior.Without<CustomerTotalProjection>();

        // The code of version 53 does not fit the documents of version 52
        prior.Replace<OrderDetailProjection>(new OrderDetailProjection("52"));

        // Version 53 does not have this member any more
        prior.Add(new OrderCountProjection("52"));
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_composite_samples.cs#L72-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version_composite_members' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| | Use it for |
| --- | --- |
| `Without<T>()` | A member that is new. The prior version does not have it. Reading its document throws a `ProjectionVersionNotReadyException` until the new version is ready |
| `Replace<TNew>(old)`, `Replace<TNew, TOld>()` | A member with code that does not fit the documents of the prior version. The old code can write another .NET type, which then uses the table that was already there |
| `Add(old, stage)` | A member that the new version does not have any more. Everybody keeps reading its document until `KeepPriorVersion()` is removed. Leave the document type in the code until then |

Marten compares the members with the progression table when it starts the daemon for a database. A member that is new and
not mentioned, or that is gone and not mentioned, is a `PriorProjectionMembersException` that says what to add. Without that,
the prior version would stop, or a member that is still being read would silently stay as it was.

There are a few things to know about members:

- `Add<T>()`, `Snapshot<T>()` and `AddProjectionWithServices<T>()` make an object for each version, also when the service is a
  singleton in the container. `Add(new SomeProjection())` gives both versions the same object, which is only a
  problem for a projection that keeps something in its fields. Use `Replace<T>()` with a second object for that.
- Only the documents of aggregates have a table for each version by themselves. For a document that an `EventProjection` writes,
  add `projection.VersionDocument<T>(53)` once, with the first version that gets a table of its own, and leave it there.
- A `FlatTableProjection` needs another table name for the new version, and `Replace<T>()` with the old name.
- `prior.Without("SomeMember")`, with a name, drops a member that the new version does not have either, from that release on.
  Going back is limited then: the release before it can't continue the prior version, because that member missed events.

#### Side Effects {#keep-prior-version-side-effects}

One of the two versions performs the [side effects](/events/projections/side-effects): appending events, publishing messages
and calling the `AsyncListeners`. The other one is silent. For each shard, so for each tenant when tenants have shards of
their own, the progression table says which one it is:

- **While the new version is built, the prior version has them**, with the current code.
- **Once the new version has caught up in every database, they go over to the new version.** That is recorded in one
  transaction, at one position: the prior version has done everything up to there, and the new version does everything after
  it. The new version is `Promoted` when this is done everywhere.
- **The prior version keeps running and is silent from then on**, because it is still the one that is read. It never gets
  past the version that has the side effects, so it is a moment behind it.
- **The prior version takes them back** when the new version does not get any further for longer than
  `opts.Projections.VersionTakeoverTime` (30 seconds), when the new version is rebuilt or given up, and when a release that
  doesn't have the new version comes back.

So removing `KeepPriorVersion()` once the new version is `Promoted` changes nothing about the side effects. A node that
still works with an older answer can't commit its page, whether it was cut off or just slow, because every update of the
progress repeats which hand-over it knows about.

What is stored in the transaction of the page happens once for each event: appended events, and messages that go through a
transactional outbox such as that of Wolverine. A listener that calls something else after the commit has the guarantee it
always had, which is that a node that stops at the wrong moment may skip or repeat it.

::: warning
A node that runs a version of Marten without `KeepPriorVersion()` does not know about any of this. As soon as the side
effects of a shard have gone over, a check on `mt_event_progression` makes the page of such a node fail instead of performing
the side effects again. The projection stands still on that node until it is replaced. This only concerns the first release
that uses `KeepPriorVersion()` together with the upgrade of Marten, see [going back](#keep-prior-version-going-back).

The check only works while it is there. An older version of Marten removes columns that it doesn't know when it migrates the
schema, and the check with them. So upgrade Marten in a release of its own before you use `KeepPriorVersion()`, or run the
nodes with the older version with `AutoCreate.None`.
:::

#### Which Version Is Served in This Environment? {#keep-prior-version-environments}

The same code goes to environments that may be a few releases apart. So `KeepPriorVersion(53)` is what the code expects, and
the store knows from its own history whether that is right. An application finds out when it starts, with a fixed small number
of queries on one database, however many databases there are:

| In this environment | What happens with `Version = 54; KeepPriorVersion(53)` |
| --- | --- |
| Version 53 is served | Version 54 is built next to it. |
| Version 51 is served, and 53 was never built | The application does not start, and says which version to keep. Version 53 is not built from nothing and served half full. |
| Version 53 is itself still being built | The application does not start until version 53 is `Promoted`, or is given up. |
| Version 54 replaced 53 before, for instance after a rollback | Version 54 is served. Version 53 does not run. |
| There are events, but the projection never ran | Version 54 is built, and is the one that is read. |
| The store is empty | Both versions run, and version 53 is read. |

A process decides this once. What it serves does not change until it starts again. If the database with the
[state of the versions](#keep-prior-version-pipeline) can't be reached, an application that keeps a prior version does not
start.

#### One Line That Never Changes {#keep-prior-version-without-number}

Without a number, `KeepPriorVersion()` keeps whichever version is being served. The store knows which one that is, so the line
can stay in the code for good, and a new version of a projection takes nothing but a higher `Version`:

<!-- snippet: sample_keep_prior_version_without_number -->
<a id='snippet-sample_keep_prior_version_without_number'></a>
```cs
public partial class InvoiceTotalProjection: SingleStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceTotalProjection()
    {
        Name = "InvoiceTotal";

        // Raise this whenever the documents have to be built again
        Version = 3;

        // Everybody keeps reading the version that is served now, for as long as that takes
        KeepPriorVersion();
    }

    public override InvoiceSummary Evolve(InvoiceSummary snapshot, Guid id, IEvent e)
    {
        snapshot ??= new InvoiceSummary { Id = id };
        if (e.Data is InvoiceSent sent) snapshot.Open += sent.Amount;
        return snapshot;
    }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_samples.cs#L58-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version_without_number' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **As long as `Version` isn't raised, it does nothing.** The projection has one version and one table.
- **After it is raised**, the version that was served is kept, and everything on this page goes for it.
- **The first release after the new version is `Promoted` serves the new version**, and doesn't run the prior one anymore.
  Any release will do, so there is none in which something has to be removed. What is read changes with a release, as it does
  with a number. A process that restarts goes along with the other processes of its release.
- **Raising `Version` again before that is `Promoted`** makes the application refuse to start, as it does with a number. Wait
  for it, or [give it up](#keep-prior-version-pipeline).

A [composite projection](#keep-prior-version-composite) has the same line, for all of its members at once:

<!-- snippet: sample_keep_prior_version_composite_without_number -->
<a id='snippet-sample_keep_prior_version_composite_without_number'></a>
```cs
opts.Projections.CompositeProjectionFor("Orders", projection =>
{
    // Raise this whenever the documents of a member have to be built again
    projection.Version = 53;
    projection.Add(new OrderProjection("53"));
    projection.Add(new OrderDetailProjection("53"), 2);

    // Never changes
    projection.KeepPriorVersion();
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_composite_samples.cs#L32-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version_composite_without_number' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When a member is new, gone or replaced, say up to which version that was different:

<!-- snippet: sample_keep_prior_version_composite_up_to_version -->
<a id='snippet-sample_keep_prior_version_composite_up_to_version'></a>
```cs
opts.Projections.CompositeProjectionFor("Orders", projection =>
{
    projection.Version = 54;
    projection.Add(new OrderProjection("54"));
    projection.Add(new OrderDetailProjection("54"), 2);
    projection.Add(new CustomerTotalProjection("54"), 3);
    projection.KeepPriorVersion();

    // Version 54 does not have this member any more
    projection.UpToVersion(53, prior => prior.Add(new OrderCountProjection("53")));

    // New in version 53
    projection.UpToVersion(52, prior => prior.Without<CustomerTotalProjection>());
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_composite_samples.cs#L50-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_prior_version_composite_up_to_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **One release fits every environment.** One that serves version 53 uses the first difference, and one that serves version 52
  uses both. Each is about the members of the version right after it. One that serves version 54 uses neither.
- **They can stay for as long as you like.** Remove one when nothing serves that version anymore.
- **A member that is new or gone and not mentioned** is an error that says what to add.
- **What two versions can't have apart is an error from the start**, and not only where there is a version to keep. For the
  document of an `EventProjection`, add `projection.VersionDocument<T>(54)` with the next version: nothing changes until then.
  A `FlatTableProjection` needs another table name in each version, and `Replace<T>()` with the old name.

What it means for how you deploy:

- **The database has to be there when the store is built**, because the number decides which tables there are. An application
  that can't reach it doesn't start. A store only does this if it has a projection with this line: one query, and one for each
  of at most eight databases as long as nothing is stored about the version. The `codegen` command doesn't need a database.
- **Marten has to tell one release from another.** It compares the builds of your application and of the assemblies with the
  projection and its document. Set `opts.Projections.ReleaseName`, for example to the tag of the image, if those can be the same in two
  releases, or if several applications that are released together use the same store.
- **After a stop of all processes** there is nobody left to go along with, so the new version is served from then on. Use the
  number if you want to choose the moment yourself.
- **It doesn't guess.** An application doesn't start when two versions of the projection run next to each other in separate
  deployments and the higher one is behind. Nor does it when nothing is stored about the projection yet and the first eight
  databases have no progress for it, while there are more databases. Give the number in that release. The version that is
  served is known from then on.

#### In a Deployment Pipeline {#keep-prior-version-pipeline}

The state of a version is stored once for the whole store, in `mt_event_projection_rollouts`. That table is in the database
that the tenancy uses for its own administration, or else in the default or the first database. The nodes that run the
projections keep it up to date.

```bash
# How far is every version, how much is it behind, and which databases and tenants does it wait for?
dotnet run -- projections rollouts
dotnet run -- projections rollouts --json

# Can KeepPriorVersion() be removed? The exit code is not 0 until every new version is promoted
dotnet run -- projections rollouts --assert-promoted

# Does this release fit this environment? Run it with the new build, before the deployment
dotnet run -- projections rollouts --assert-deployable

# Give up on version 53, so that another version can take its place
dotnet run -- projections abandon InvoiceSummary --version 53
```

`KeepPriorVersion()` can be combined with
[`StartWhenReleased()`](/events/projections/rebuilding#deploying-a-new-version-without-starting-it): only the
new version waits for `projections release`, and the prior version goes on.

A version that is given up is `Held`. Its agents stop, and the prior version takes the side effects back if they had gone over
already. What was built stays in its table, so `projections release` continues from there.

#### Going Back to an Earlier Release {#keep-prior-version-going-back}

- **To the release before step 1.** The prior version is up to date, and its nodes take the side effects over once the nodes
  with the new version are gone. If that release has a version of Marten without `KeepPriorVersion()`, run
  `projections abandon` with the current release first, and leave it running until `side_effect_epoch` is empty for the prior
  version in `mt_event_progression`. From then on there is nothing left that the older version of Marten doesn't know.
- **From the release of step 3 to the one with `KeepPriorVersion()`.** Nothing kept the prior version up to date in the
  meantime, so the application goes on with the new version and does not run the prior one. Only if the last node that ran the
  prior version was killed less than two minutes ago can it take the prior version for current. It is read then, and
  catches up while it is.

#### Removing a Retired Version {#removing-a-retired-version}

The tables of a version stay in the database when `KeepPriorVersion()` is removed. That is what makes going back possible.
Nothing removes them by itself, and a deployment never does. Remove a version when you are sure that you don't go back to it:

```bash
dotnet run -- projections cleanup Orders --version 52
```

The command shows for each database what it is going to remove, and asks before it does anything: the tables with their
size, the progression, the dead letters and the [parked identities](/events/projections/async-daemon#parking-a-failing-identity)
of that version. For a composite, that is everything of all members, including a member that later releases don't have any more.
Add `--yes` to run it without the question, and `--database` for one database. The same in code:

<!-- snippet: sample_remove_a_retired_projection_version -->
<a id='snippet-sample_remove_a_retired_projection_version'></a>
```cs
var cleanup = store.Advanced.ProjectionCleanup;

// Changes nothing. Says what is there of version 52, and whether anything still needs it
var plan = await cleanup.PlanAsync("Orders", 52, token: token);

foreach (var database in plan.Databases)
{
    foreach (var item in database.Remains.Items) Console.WriteLine($"{item.Kind} {item.Name}: {item.Size}");
}

if (plan.Objections.Count == 0)
{
    await cleanup.ExecuteAsync(plan, token: token);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/KeepPriorVersion/keep_prior_version_composite_samples.cs#L99-L116' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_remove_a_retired_projection_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It refuses when:

- the version is the one that is registered, a newer one, or one that `KeepPriorVersion()` keeps
- the version after it is not `Retired` yet, so it has not taken over in every database, or something still has this version
- an application that runs it was seen in the last five minutes, or its progress still moved in that time

The databases are done one at a time. A database with a problem, such as a view that somebody made on a table, is reported and
does not stop the others. Run the command again to do what is left.

A dead letter that was stored before Marten recorded the version with it is not removed, because it could belong to either
version. The same goes for a table that looks like it is of that version, but that no release recorded: the command names it and
leaves it alone.

### Starting a New Version Where the Prior Version Left Off {#starting-a-new-version-where-the-prior-version-left-off}

By default a new version catches up over the entire event history. `SubscribeFromPriorVersionMark(backfillName)` starts
it where the prior version left off instead:

<!-- snippet: sample_subscribe_from_prior_version_mark -->
<a id='snippet-sample_subscribe_from_prior_version_mark'></a>
```cs
public partial class ApiDocsOrderLineProjection: EventProjection
{
    public ApiDocsOrderLineProjection()
    {
        // Version 1 of this projection has been running in production
        Version = 2;

        // Start version 2 at the sequence version 1 had reached, instead of replaying
        // the whole event store
        Options.SubscribeFromPriorVersionMark("order-lines-v2");
    }

    public void Project(ApiDocsV2.OrderPlaced e, IDocumentOperations ops)
        => ops.Store(new ApiDocsOrderLine { Id = e.OrderId, Total = e.Total, Currency = e.Currency });
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/EventStoreApiDocsSamples.cs#L90-L108' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subscribe_from_prior_version_mark' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The first time the new version starts in a database (and, with
[per-tenant event partitions](/multi-tenancy/events), for a tenant), Marten captures a mark: the persisted progress of
the highest prior version of the same projection, or the new version's own progress when no prior version has any. The
mark is stored in the `mt_event_range_marks` table under the key `backfill:{projection name}:{backfill name}`, with the
projection named without its version. Every later start, on any node, uses the stored mark rather than capturing a new
one, and the version starts at its own progress or the mark, whichever is higher. A rebuild still replays from the
beginning, or from a [stored floor](/events/subscriptions#pinning-the-start-on-the-first-run). Like the
other ways of [choosing where a projection starts](/events/subscriptions#starting-position-of-subscriptions), the method takes an optional database
identifier to apply it to one database only.

The name is the backfill's. In JasperFx.Events the mark is where the new version and a *backfill* of the same name split
history: the backfill applies the events up to and including the mark to the documents the projection already wrote,
as a Wolverine job, while the new version processes everything after it. Marten does not run projection backfills yet
([#5632](https://github.com/JasperFx/marten/issues/5632)), so with Marten the events up to the mark are only ever applied by the prior version.

::: warning
A new `Version` of a single-stream or multi-stream projection writes its documents to a
[new table](#blue-green-deployments-with-projection-versioning), which starts empty. Started from the prior version's
mark, it would never apply the events before the mark, and its documents would be built from later events only, so
Marten refuses `SubscribeFromPriorVersionMark()` on an async single-stream or multi-stream projection whose `Version` is
above 1, or on a composite projection at such a version that projects one: the store throws an
`InvalidProjectionException` when it is built. Use `SubscribeFromPriorVersionMark()` with a projection whose new version
works on what the prior version wrote, such as an [event projection](/events/projections/event-projections) that writes
the same documents, and only when the new version has no need to see the earlier events.
:::

### Deploying a New Version Without Starting It {#deploying-a-new-version-without-starting-it}

A new version normally starts building as soon as the green nodes start. With `StartWhenReleased()` you deploy it now
and start it later, at night for example, when the database has room for the work:

<!-- snippet: sample_projection_that_starts_when_released -->
<a id='snippet-sample_projection_that_starts_when_released'></a>
```cs
public class RouteProjection: SingleStreamProjection<Trip, Guid>
{
    public RouteProjection()
    {
        Name = "Route";
        Version = 2;

        // Deploy version 2, but don't build it until somebody releases it
        Options.StartWhenReleased();
    }

    // Apply(...) methods as usual
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/rebuilding_documentation_samples.cs#L30-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_projection_that_starts_when_released' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Version 2 is now registered, but it's *held*: it has no agents, loads no events and writes nothing. Start it from the
command line, using the build that contains the new version:

```bash
dotnet run -- projections release Route --version 2
```

or from code:

<!-- snippet: sample_release_a_projection_version -->
<a id='snippet-sample_release_a_projection_version'></a>
```cs
// True if this call released it, false if it wasn't held
var released = await store.Advanced.ProjectionRollouts.ReleaseAsync("Route", 2, token);

// Every version that waits, or waited, for a release: Held or Building
foreach (var rollout in await store.Advanced.ProjectionRollouts.AllAsync(token))
{
    Console.WriteLine($"{rollout.ProjectionName} version {rollout.Version}: {rollout.State}");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/rebuilding_documentation_samples.cs#L73-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_release_a_projection_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Running applications pick the release up by themselves, without a restart: the daemon looks for one every
`opts.Projections.LeadershipPollingTime`, 5 seconds by default. Releasing is safe to do twice, so it can be the job of a
nightly schedule. `dotnet run -- projections rollouts` lists what is held.

- **One release covers the whole store**: every database and every tenant, including those you add later.
- **It's permanent.** The release survives restarts, rebuilds and `ResetAllData()`.
- **A held version you replace is simply gone.** Deploy version 3 while version 2 is still held, and there is nothing
  to clean up. Version 3 waits for its own release if it also calls `StartWhenReleased()`.
- **A version that already has progress isn't held.** Adding `StartWhenReleased()` to a version that already runs
  doesn't stop it.
- **On a [composite projection](/events/projections/composite)**, set it on the composite. Its members run inside it.
- **An inline projection can't wait.** The store refuses that combination when it's built.

While a version is held, its documents don't exist yet, so `LoadAsync()` and `Query()` find nothing for it.
`FetchForWriting()` and `FetchLatest()` still work, by applying the stream's events each time. Starting, rebuilding or
rewinding a held version is refused, `WaitForNonStaleProjectionDataAsync()` doesn't wait for it, and
[stream compaction](/events/compacting) treats it like any other version that hasn't seen the events yet: a stream it
reads isn't compacted.

Releases are stored in the `mt_event_projection_rollouts` table. The state of a version is one decision for the whole
store, so only one database's table is used, and looking for a release is one query, however many databases there are:

- a store with a master database (a master tenant table, sharded databases, or one server that Marten creates the
  databases on) uses the master database;
- any other store uses its default database, or the first one you registered if there is no default. Add new databases
  after it, so that it stays the first.

Marten creates the table in every event store schema, whether or not you use this. On a server that Marten creates the
databases on, it only puts the table in the maintenance database when a projection waits for a release. Under
`AutoCreate.None`, apply the migration before you release anything.

This works with Marten's own daemon in `Solo` and `HotCold` mode, and with Wolverine's managed event subscription
distribution. If blue and green nodes run in one Wolverine cluster, Wolverine has to
[look for releases on every node](https://wolverinefx.net/guide/durability/marten/distribution.html#deploying-a-projection-version-without-starting-it).
A version that doesn't do that yet starts the released projection after a restart of the green nodes. A daemon you build yourself with `BuildProjectionDaemonAsync()` looks for a release when it starts a shard,
not while it runs.

## Rebuilding a Single Stream <Badge type="tip" text="7.28" /> {#rebuilding-a-single-stream}

A long standing request has been to be able to rebuild only a single stream or subset of streams
by stream id (or string key). Marten now has a (admittedly crude) ability to do so with this syntax
on `IDocumentStore`:

<!-- snippet: sample_rebuild_single_stream -->
<a id='snippet-sample_rebuild_single_stream'></a>
```cs
await theStore.Advanced.RebuildSingleStreamAsync<SimpleAggregate>(streamId);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Aggregation/rebuilding_a_single_stream_projection.cs#L35-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuild_single_stream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The call commits the rebuilt document itself. A stream that folds to nothing (its aggregate was deleted, say) deletes
the document, which is what a full rebuild would leave behind.

When the document is written by an **asynchronous** single-stream projection, Marten 10 takes one of three paths
([#6071](https://github.com/JasperFx/marten/issues/6071)):

1. **A daemon of this store in this process runs the projection's shard.** The rebuild goes through that daemon and is
   bound to the shard's next batch. That batch re-folds the stream from its first event and commits the document
   together with the shard's progression, so the rebuild can't race the shard. The call returns when the batch
   commits.
2. **The shard is running on another node.** If the shard's progression row was written in the last 30 seconds by a
   running agent, the call throws `IdentityRebuildRefusedException` with
   `Reason == IdentityRebuildRefusal.ShardLiveOnAnotherNode`. Do the rebuild on the node that runs the projection.
3. **Otherwise** the stream is aggregated and stored right here, outside any daemon. That is only safe when no daemon is
   running the projection. Without extended progression tracking, a shard on another node that has had nothing to do
   for 30 seconds stops rewriting its row and looks stopped, so the call isn't refused.

Inline and live projections always take the third path, since there is no shard to race.

A document kept by a [single tag projection](/events/projections/single-tag-projections) is keyed by a tag value rather
than a stream, so rebuild it with `Advanced.RebuildSingleTagAsync<T>(tagValue)` <Badge type="tip" text="10.2" />,
which takes the same three paths. See [Rebuilding One Tag Value's Document](/events/projections/single-tag-projections#rebuilding-one-tag-value).

You can also rebuild one identity through a running daemon directly. It works for any single-stream projection the
daemon runs, and for a multi-stream projection that Marten can find one identity's events for: one grouped with
`IdentityFromStream<TEvent>()` or [`IdentityFromTag<TTag>()`](/events/projections/grouping-by-tags), or one with
`Options.UseSliceIndex()` turned on. It refuses with `IdentityRebuildRefusedException` when it can't (the shard isn't
running there, is rebuilding, or has never committed anything):

<!-- snippet: sample_rebuilding_one_identity_through_the_daemon -->
<a id='snippet-sample_rebuilding_one_identity_through_the_daemon'></a>
```cs
var result = await daemon.RebuildIdentityAsync("Trip", tenantId: null, identity: tripId, token);

// The document is now consistent with every event of its stream up to result.BoundCeiling
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Projections/rebuilding_documentation_samples.cs#L89-L95' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rebuilding_one_identity_through_the_daemon' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Any other multi-stream projection is refused with `IdentityRebuildRefusal.IdentityNotFindable`. For those,
`RebuildIdentityByScanAsync()` reads every event of the projection's event types to find the identity's events, which is
as expensive as it sounds. Both are described in
[Rebuilding one identity](https://shared-libs.jasperfx.net/events/parked-identities#rebuilding-one-identity) in the
JasperFx documentation.

Code that only knows the document type as a `Type`, or only has the projection's name, can reach the same rebuild through
JasperFx's store-agnostic `IEventStore`, which `DocumentStore` implements
([#6214](https://github.com/JasperFx/marten/issues/6214)):

```cs
var events = (IEventStore)store;

await events.RebuildSingleStreamAsync(typeof(Trip), tripId, tenantId: null);
await events.RebuildSingleStreamAsync("Trip", tripId, tenantId: "tenant-a");
```

They take the same three paths as `RebuildSingleStreamAsync<T>()`. A null tenant is the default tenant, and the
projection name is the one without a version suffix. A type no projection produces, or an unknown name, throws
`ArgumentException`; a projection that isn't a single-stream aggregation throws `InvalidOperationException`; and a
stream identity of the wrong type (a `string` on a Guid-keyed store) throws `ArgumentOutOfRangeException`.
`IEventStore.SupportsSingleStreamRebuild` is true for Marten.

A projection whose documents are kept in custom projection storage, like an EF Core entity from
`Marten.EntityFrameworkCore`, can't be rebuilt one identity at a time. Use `RebuildProjectionAsync()` for those.
