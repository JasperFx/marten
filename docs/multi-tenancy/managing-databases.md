---
description: "Open sessions, apply schema changes, administer and query across many tenant databases with Marten."
---

# Working with Many Tenant Databases

This page applies to every strategy that uses more than one database: [database per tenant](/multi-tenancy/database-per-tenant)
and the [sharded pool](/multi-tenancy/sharded).

## Synchronous sessions and tenants that are not cached yet

The synchronous session factories (`LightweightSession(tenantId)`, `QuerySession(tenantId)`, `OpenSession(...)`
and the rest) and synchronous `ForTenant(tenantId)` have to resolve the tenant's database before they can return.
Apart from the static mapping, which knows its databases up front, that takes a trip to the database the first time
a process sees a tenant. The answer is cached, so it happens **once per tenant per process**.

How that first resolution runs depends on the tenancy:

| Tenancy | First synchronous resolution of a tenant |
| --- | --- |
| Master table | Reads the tenant's row from the control table with synchronous I/O on the calling thread ([weasel#838](https://github.com/JasperFx/weasel/issues/838)). Still blocks the calling thread on asynchronous work for the first tenant resolution in the process, which checks the control table's schema, and for every other resolution that starts before that one has finished: `ApplyAllDatabaseChangesOnStartup()` or one `GetTenantAsync()` at startup does that work ahead of the first request |
| Single instance | Checks that the tenant's database exists, and runs `CREATE DATABASE` when it does not, with synchronous I/O on the calling thread ([weasel#839](https://github.com/JasperFx/weasel/issues/839)). The new database's schema is not applied here: as before, that happens on its first write |
| Sharded | For a tenant that already has a shard and all of its partitions, reads the assignment and checks the partitions with synchronous I/O on the calling thread ([#5986](https://github.com/JasperFx/marten/issues/5986)). Still blocks the calling thread on asynchronous work for the first tenant resolution in the process, which checks the pool's tables and seeds the configured databases; for a new tenant, which goes through your assignment strategy's `AssignTenantToDatabaseAsync()`; and for a tenant whose partitions or event sequence are missing and get repaired |

A thread-pool thread blocked on asynchronous work waits for that work to be finished by another pool thread. Take a
burst of synchronous session opens for tenants that this process has not seen yet, such as the first requests after a
deploy or a batch of newly onboarded tenants. In the cases above that still block, that burst can hold every pool
thread, so the work they are all waiting on cannot run, and the whole process stalls until the thread pool has added
enough threads. Synchronous I/O holds the calling thread too, but only for its own round trip, and it does not need
another pool thread to finish.

A single instance tenancy resolves uncached tenants one at a time, synchronous callers on one lock and asynchronous
callers on another, and a caller gives up with a `TimeoutException` after waiting five seconds for the others. That
only matters when a burst of brand-new tenants all need `CREATE DATABASE` at once.

To keep that off the synchronous path:

* **Warm the tenants you already know at startup.** `ApplyAllDatabaseChangesOnStartup()` builds every database the
  tenancy knows about, and that caches every tenant in a master table, every assigned tenant of a sharded tenancy and
  every tenant declared with `WithTenants()` for a single instance tenancy. For a master table or sharded tenancy it
  also does the one-off work that keeps later tenants on the synchronous path.
* **Resolve a new tenant asynchronously before its first synchronous session.** Do it where the tenant is
  onboarded, or in asynchronous middleware ahead of the code that opens the session:

```cs
// Caches the tenant, so the synchronous session below finds it without a database round trip
await store.Tenancy.GetTenantAsync(tenantId);

using var session = store.LightweightSession(tenantId);
```

* **Use an asynchronous session factory** where the session's semantics fit, for example
  `LightweightSerializableSessionAsync(tenantId)` or `QuerySerializableSessionAsync(tenantId)`. These resolve the
  tenant asynchronously, but they open a serializable transaction.

## Dynamically applying changes to tenants databases

If you didn't call the `ApplyAllDatabaseChangesOnStartup` method, Marten would still try to create a database [upon the session creation](/documents/sessions). This action is invasive and can cause issues like timeouts, cold starts, or deadlocks. It also won't apply all defined changes upfront (so, e.g. [indexes](/documents/indexing/), [custom schema extensions](/schema/extensions)).

If you don't know the tenant upfront, you can create and apply changes dynamically by:

<!-- snippet: sample_manual_single_tenancy_apply_changes -->
<a id='snippet-sample_manual_single_tenancy_apply_changes'></a>
```cs
var tenant = await theStore.Tenancy.GetTenantAsync(tenantId);
await tenant.Database.ApplyAllConfiguredChangesToDatabaseAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/adding_custom_schema_objects.cs#L151-L156' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_manual_single_tenancy_apply_changes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can place this code somewhere in the tenant initialization code. For instance:

* tenant setup procedure,
* dedicated API endpoint
* [custom session factory](/configuration/hostbuilder#customizing-session-creation-globally), although that's not recommended for the reasons mentioned above. 

## Administering Multiple Databases

We've tried to make Marten support all the existing `IDocumentStore.Advanced` features either across all databases at one time where possible, or exposed a mechanism to access only one database at a time as shown below:

<!-- snippet: sample_administering_multiple_databases -->
<a id='snippet-sample_administering_multiple_databases'></a>
```cs
// Apply all detected changes in every known database
await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

// Only apply to the default database if not using multi-tenancy per
// database
await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();

// Find a specific database
var database = await store.Storage.FindOrCreateDatabase("tenant1");

// Tear down everything
await database.CompletelyRemoveAllAsync();

// Check out the projection state in just this database
var state = await database.FetchEventStoreStatistics();

// Apply all outstanding database changes in just this database
await database.ApplyAllConfiguredChangesToDatabaseAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/using_static_database_multitenancy.cs#L237-L258' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_administering_multiple_databases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

All remaining methods on `IDocumentStore.Advanced` apply to all databases.

### Querying Across All Databases

With a multi-database tenancy there is no session that spans databases, so a query that has to answer for the whole
fleet has to visit every database. `QueryAcrossAllDatabasesAsync()` opens a query session per database, runs your
query with bounded parallelism, and flattens the results:

<!-- snippet: sample_query_across_all_databases -->
<a id='snippet-sample_query_across_all_databases'></a>
```cs
var users = await store.Advanced.QueryAcrossAllDatabasesAsync(
    async (session, ct) => await session.Query<User>()
        .Where(x => x.Age > 30)
        .ToListAsync(ct),
    maxParallelism: 16);

// Or, when the query also needs the database itself (daemon progression, statistics, ...)
var names = await store.Advanced.QueryAcrossAllDatabasesAsync<string>(
    (session, database, ct) => Task.FromResult<IReadOnlyList<string>>([database.Identifier]));
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L111-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_across_all_databases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The query reads every tenant. For conjoined documents and events, which is everything under
`MultiTenantedWithShardedDatabases()`, each session reads all the tenants in its database: LINQ queries, compiled
queries, `LoadAsync()` / `LoadManyAsync()` and `FetchStreamAsync()` alike. An `AnyTenant()` or `TenantIsOneOf()` in
your query still applies as written. If two tenants in one database share a document id, `LoadAsync()` returns one of them; use
`LoadManyAsync()` or a query when that matters.

To read only some tenants, pass their ids at the end. Marten only visits the databases that hold those tenants, and
each session only reads those tenants' rows, as if your query said `TenantIsOneOf(...)`:

```cs
var users = await store.Advanced.QueryAcrossAllDatabasesAsync(
    async (session, ct) => await session.Query<User>().ToListAsync(ct),
    8, cancellationToken, "tenant1", "tenant7");
```

A tenant id the store does not know throws an `UnknownTenantIdException` before any database is queried. No tenant
ids at all is an empty result.

The results are grouped per database: each database's items stay together. The order of the databases is whatever the
store lists for that call, and for sharded and master table tenancies that order can differ from one call to the next.

Each parallel slot holds one connection to a different database, so pick `maxParallelism` with the size of your
connection pools in mind. The first failing database fails the whole call.
