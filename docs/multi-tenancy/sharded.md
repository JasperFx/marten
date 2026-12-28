---
description: "Spread many tenants over a pool of PostgreSQL databases with Marten's sharded multi-tenancy."
---

# Sharded Multi-Tenancy with Database Pooling <Badge type="tip" text="8.x" /> {#sharded-multi-tenancy-with-database-pooling}

::: tip
This strategy was designed for extreme scalability scenarios targeting hundreds of billions of events across
many tenants. It combines database-level sharding, conjoined tenancy, and native PostgreSQL list partitioning
into a single cohesive multi-tenancy model.
:::

For systems with very large numbers of tenants and massive data volumes, Marten provides a sharded tenancy model
that distributes tenants across a **pool of databases**. Within each database, tenant data is physically isolated
using native PostgreSQL LIST partitioning by tenant ID, while Marten's conjoined tenancy handles the query-level
filtering.

This approach gives you:

* **Horizontal scaling** — spread data across many databases to distribute I/O and storage
* **Physical tenant isolation** — each tenant has its own PostgreSQL partitions for document tables, and for event tables too if you turn on `UseTenantPartitionedEvents`
* **Dynamic tenant routing** — new tenants are automatically assigned to databases based on a pluggable strategy
* **Runtime expandability** — add new databases to the pool without downtime

## Configuration

<!-- snippet: sample_configure_sharded_tenancy -->
<a id='snippet-sample_configure_sharded_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.MultiTenantedWithShardedDatabases(x =>
    {
        // Connection to the master database that holds the pool registry
        x.ConnectionString = masterConnectionString;

        // Schema for the registry tables in the master database
        x.SchemaName = "tenants";

        // Schema for the partition tracking table within each tenant database
        x.PartitionSchemaName = "partitions";

        // Seed the database pool on startup
        x.AddDatabase("shard_01", shard1ConnectionString);
        x.AddDatabase("shard_02", shard2ConnectionString);
        x.AddDatabase("shard_03", shard3ConnectionString);
        x.AddDatabase("shard_04", shard4ConnectionString);

        // Choose a tenant assignment strategy (see below)
        x.UseHashAssignment(); // this is the default
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L52-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_sharded_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Calling `MultiTenantedWithShardedDatabases()` automatically enables:

* `Policies.AllDocumentsAreMultiTenanted()` — all document types use conjoined tenancy
* `Events.TenancyStyle = TenancyStyle.Conjoined` — events carry a tenant id (they are partitioned by tenant only with `Events.UseTenantPartitionedEvents`)
* `Policies.PartitionMultiTenantedDocumentsUsingMartenManagement()` — native PG list partitions are created per tenant

## Tenant Assignment Strategies

When a previously unknown tenant ID is encountered, Marten needs to decide which database in the pool
should host that tenant. Three built-in strategies are available, and you can provide your own.

### Hash Assignment (Default)

```csharp
x.UseHashAssignment();
```

Uses a deterministic FNV-1a hash of the tenant ID modulo the number of available (non-full) databases.
This is the fastest strategy and requires no database queries to make the assignment decision. A tenant keeps the
database it was first assigned. While the pool doesn't change, the same tenant id always hashes to the same database.

Best for: systems where tenants are roughly equal in size and you want even distribution without any
management overhead.

### Smallest Database Assignment

```csharp
x.UseSmallestDatabaseAssignment();

// Or with a custom sizing strategy
x.UseSmallestDatabaseAssignment(new MyCustomSizingStrategy());
```

Assigns new tenants to the database with the fewest existing tenants. By default, "smallest" is
determined by the `tenant_count` column in the pool registry table. You can provide a custom
`IDatabaseSizingStrategy` implementation that queries actual row counts, disk usage, or any other
metric to determine database capacity.

```csharp
public interface IDatabaseSizingStrategy
{
    ValueTask<string> FindSmallestDatabaseAsync(
        IReadOnlyList<PooledDatabase> databases);
}
```

Best for: systems where tenants vary significantly in size and you want to balance load more carefully.

### Explicit Assignment

```csharp
x.UseExplicitAssignment();
```

Requires all tenants to be pre-assigned to a database via the admin API before they can be used.
Any attempt to use an unrecognized tenant ID throws an `UnknownTenantIdException`. This gives you
complete control over tenant placement at the cost of requiring an upfront registration step.

Best for: regulated environments where tenant placement must be deliberate, or when you need to
co-locate related tenants in the same database.

### Custom Strategy

```csharp
x.UseCustomAssignment(new MyStrategy());
```

Implement the `ITenantAssignmentStrategy` interface from `Weasel.Core.MultiTenancy`:

```csharp
public interface ITenantAssignmentStrategy
{
    ValueTask<string> AssignTenantToDatabaseAsync(
        string tenantId,
        IReadOnlyList<PooledDatabase> availableDatabases);
}
```

The strategy is called under a PostgreSQL advisory lock, so it does not need to handle concurrency
itself. The `availableDatabases` list only includes databases that are not marked as full.

## Database Registry Tables

The sharded tenancy model uses two tables in the master database to track the pool and tenant assignments:

**`mt_database_pool`** — registry of all databases in the pool:

| Column | Type | Description |
| ------ | ---- | ----------- |
| `database_id` | `VARCHAR` (PK) | Unique identifier for the database |
| `connection_string` | `VARCHAR NOT NULL` | PostgreSQL connection string |
| `is_full` | `BOOLEAN NOT NULL DEFAULT false` | When true, no new tenants are assigned here |
| `tenant_count` | `INTEGER NOT NULL DEFAULT 0` | Number of tenants currently assigned |

**`mt_tenant_assignments`** — maps each tenant to its assigned database:

| Column | Type | Description |
| ------ | ---- | ----------- |
| `tenant_id` | `VARCHAR` (PK) | The tenant identifier |
| `database_id` | `VARCHAR NOT NULL` (FK) | References `mt_database_pool.database_id` |
| `assigned_at` | `TIMESTAMPTZ NOT NULL DEFAULT now()` | When the assignment was made |

These tables are created automatically when `AutoCreateSchemaObjects` is enabled.

## Admin API

Marten provides an admin API on `IDocumentStore.Advanced` for managing the database pool and tenant
assignments at runtime. All mutating operations acquire a PostgreSQL advisory lock on the master
database to prevent concurrent corruption.

### Adding Tenants

<!-- snippet: sample_sharded_tenancy_add_tenant_to_shard -->
<a id='snippet-sample_sharded_tenancy_add_tenant_to_shard'></a>
```cs
// Auto-assign a tenant using the configured strategy
// Returns the database_id the tenant was assigned to
var dbId = await store.Advanced.AddTenantToShardAsync("new-tenant", ct);

// Explicitly assign a tenant to a specific database
await store.Advanced.AddTenantToShardAsync("vip-tenant", "shard_01", ct);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L84-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sharded_tenancy_add_tenant_to_shard' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When a tenant is assigned, Marten automatically creates native PostgreSQL LIST partitions for that
tenant in the target database across all multi-tenanted document tables, and the event tables under `UseTenantPartitionedEvents`.

### Managing the Database Pool

<!-- snippet: sample_sharded_tenancy_manage_database_pool -->
<a id='snippet-sample_sharded_tenancy_manage_database_pool'></a>
```cs
// Add a new database to the pool at runtime
await store.Advanced.AddDatabaseToPoolAsync("shard_05", newConnectionString, ct);

// Mark a database as full. No new tenants are assigned to it
await store.Advanced.MarkDatabaseFullAsync("shard_01", ct);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L98-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sharded_tenancy_manage_database_pool' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Marking a database as full is useful when a database is approaching capacity limits. Existing tenants
in that database continue to work normally, but all new tenant assignments will go to other databases.

### Implicit Assignment

If you are using the hash or smallest strategy, you do not need to explicitly add tenants. When a
session is opened for an unknown tenant ID, Marten will automatically:

1. Acquire an advisory lock on the master database
2. Check if another process already assigned the tenant (double-check after lock)
3. Run the assignment strategy to pick a database
4. Write the assignment to `mt_tenant_assignments`
5. Create list partitions in the target database
6. Release the lock and return the session

This means your application code can simply use `store.LightweightSession("any-tenant-id")` and
Marten handles the rest.

Within one process, new tenants are provisioned one at a time, and each waits for its turn before it opens
a connection. A session opened for a tenant that another session provisioned while it waited finds the tenant
ready and skips the work. A burst of first sessions for more new tenants than the connection pool holds
therefore waits its turn instead of draining the pool. Before Marten 10.8, the waiters each held a
connection, and once they filled the pool the provisioner holding the lock could not get the connection it
needed to finish. `Advanced.AddTenantToShardAsync()` takes the same turns, and so does
`Advanced.AddMartenManagedTenantsAsync()` for each connection pool.

### When an Assigned Database Is Missing {#assigned-shard-not-found}

A tenant stays on the database it was assigned to. If that database is no longer in the pool, opening a session for the
tenant throws `AssignedShardNotFoundException`, with the `TenantId` and `DatabaseId`. Marten doesn't pick another
database, because the tenant's data is still on the old one. Add the database back with `AddDatabaseToPoolAsync()`, or
move the tenant's data yourself and then assign the tenant explicitly with `AddTenantToShardAsync()`.

## Async Daemon Support

The async daemon automatically discovers all databases in the pool through `BuildDatabases()` and
runs asynchronous projections across all of them. When new databases or tenants are added at runtime,
the daemon's periodic health check picks them up and starts projection processing without any
downtime or reconfiguration.

When projection work is distributed across an application cluster — either by Marten's own daemon or by
[Wolverine-managed projection distribution](https://wolverinefx.net/guide/durability/marten/distribution.html) —
multi-database tenancies like this one get **database-affine assignment** automatically: all of one database's
projection agents are grouped onto the same node, so the number of open connections per shard database stays flat
instead of every node in the cluster holding connections to every database. This is derived from the tenancy model
itself and requires no extra configuration. <Badge type="tip" text="9.13" />

Sharded multi-tenancy also composes with
[per-tenant event partitioning](/multi-tenancy/event-partitioning#per-tenant-event-partitioning): sharding distributes tenants
across the database pool, while `Events.UseTenantPartitionedEvents` physically isolates each tenant's events (and
projection progress) *within* whichever database hosts that tenant, running one daemon agent per (database, tenant).
