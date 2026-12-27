---
description: Configure multi-tenancy in Marten with database-per-tenant, conjoined tenancy, sharded databases, master table routing, and dynamic tenant provisioning.
---

# Multi-Tenancy with Database per Tenant

Marten has support for two types of multi-tenanted storage and data retrieval, [conjoined multi-tenancy](/documents/multi-tenancy) where
data for separate tenants is stored in the same tables, but separated by a `tenant_id` column. Marten can also efficiently
separate tenant data by using separate databases for each tenant or for a group of logical tenants.

First off, let's try to answer the obvious questions you probably have:

* *Can I combine [conjoined multi-tenancy](/documents/multi-tenancy) and database per tenant?* - That's a **yes**.  
* *Does Marten know how to handle database migrations with multiple databases?* - Yes.
* *Will the [async daemon](/events/projections/async-daemon) work with multiple databases?* - Yes, and there's nothing else you need to do to enable that on the async daemon side
* *What strategies does Marten support out of the box for this?* - That's explained in the next two sections below.
* *If Marten doesn't do what I need for this feature, can I plug in my own strategy?* - That's also a yes, see the section on writing your own.
* *Does the `IDocumentStore.Advanced` features work for multiple databases?* - This is a little more complicated, but the answer is still yes. See [Administering Multiple Databases](#administering-multiple-databases) below.
* *Can this strategy use different database schemas in the same database?* - **That's a hard no.** The databases have to be identical in all structures.

This live stream tours multi-tenancy across Marten, Polecat and Wolverine:

@[youtube](u53mAICPCcI)

## Tenant Id Case Sensitivity

Case-sensitive comparisons of the `tenantId` values passed into Marten have caused real bugs. To guard against that,
you can force Marten to convert every tenant id it is given to upper or lower case:

<!-- snippet: sample_using_tenant_id_style -->
<a id='snippet-sample_using_tenant_id_style'></a>
```cs
var store = DocumentStore.For(opts =>
{
    // This is the default
    opts.TenantIdStyle = TenantIdStyle.CaseSensitive;

    // Or opt into this behavior:
    opts.TenantIdStyle = TenantIdStyle.ForceLowerCase;

    // Or force all tenant ids to be converted to upper case internally
    opts.TenantIdStyle = TenantIdStyle.ForceUpperCase;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L16-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_tenant_id_style' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you also use Wolverine, set `opts.Durability.TenantIdStyle` in Wolverine to the same value as Marten's
`TenantIdStyle`. When the two differ, Wolverine rewrites a mixed-case tenant id that Marten doesn't, and Marten throws
`UnknownTenantIdException`. See [Tenant Id Casing](https://shared-libs.jasperfx.net/configuration/tenant-id-case)
in the JasperFx documentation.

## Static Database to Tenant Mapping

::: info
This is a simple option for a static number of tenant databases that may or may not be housed in the same physical PostgreSQL
instance. Marten does not automatically create the databases themselves.
:::

The first and simplest option built in is the `MultiTenantedDatabases()` syntax that assumes that all tenant databases are built upfront
and there is no automatic database provisioning at runtime. In this case, you can supply the mapping of databases to tenant id as shown
in the following code sample:

<!-- snippet: sample_using_multi_tenanted_databases -->
<a id='snippet-sample_using_multi_tenanted_databases'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(opts =>
            {
                // Explicitly map tenant ids to database connection strings
                opts.MultiTenantedDatabases(x =>
                {
                    // Map multiple tenant ids to a single named database
                    x.AddMultipleTenantDatabase(db1ConnectionString, "database1")
                        .ForTenants("tenant1", "tenant2");

                    // Map a single tenant id to a database, which uses the tenant id as well for the database identifier
                    x.AddSingleTenantDatabase(tenant3ConnectionString, "tenant3");
                    x.AddSingleTenantDatabase(tenant4ConnectionString, "tenant4");
                });

                opts.RegisterDocumentType<User>();
                opts.RegisterDocumentType<Target>();
            })

            // All detected changes will be applied to all
            // the configured tenant databases on startup
            .ApplyAllDatabaseChangesOnStartup();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/using_static_database_multitenancy.cs#L37-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_multi_tenanted_databases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Single Instance Multi-Tenancy

::: info
This might be the simplest possible way to get started with multi-tenancy per database. In only this case, Marten is able
to build any missing tenant databases based on the tenant id.
:::

The second out of the box option is to use a separate named database in the same database instance for each individual tenant. In this case, Marten is able to provision new tenant databases on the fly when a new tenant id is encountered for the first time. That will obviously depend on the application having sufficient permissions for this to work. We think this option may be mostly suitable for development and automated testing rather than production usage.

<!-- Jeremy to review -->
The command line follows the same rule as [`CreateDatabasesForTenants()`](/schema/#create-database)
<Badge type="tip" text="10.0" />: only `db-apply`, `resources setup` and `AddResourceSetupOnStartup()` create a
configured tenant database that is missing, and `db-apply --database` creates only the one it names. The read-only
commands, `db-assert`, `db-patch`, `db-list`, `db-dump`, `resources check` and `resources statistics`, never do.
`db-list`, `db-assert` and `db-patch` name each configured database that doesn't exist yet, and `db-assert` and
`db-patch` fail on it. At runtime nothing changed: the first session for a tenant creates its database.

This usage is shown below:

<!-- snippet: sample_using_single_server_multi_tenancy -->
<a id='snippet-sample_using_single_server_multi_tenancy'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(opts =>
        {
            opts
                // You have to specify a connection string for "administration"
                // with rights to provision new databases on the fly
                .MultiTenantedWithSingleServer(
                    ConnectionSource.ConnectionString,
                    t => t
                        // You can map multiple tenant ids to a single named database
                        .WithTenants("tenant1", "tenant2").InDatabaseNamed("database1")

                        // Just declaring that there are additional tenant ids that should
                        // have their own database
                        .WithTenants("tenant3", "tenant4") // own database
                );

            opts.RegisterDocumentType<User>();
            opts.RegisterDocumentType<Target>();
        }).ApplyAllDatabaseChangesOnStartup();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/using_per_database_multitenancy.cs#L97-L124' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_single_server_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning Rotating credentials (Entra ID / managed identity)
The administration connection above is supplied as a plain connection string, so this on-the-fly
`MultiTenantedWithSingleServer` provisioning path cannot authenticate to a server that only accepts a
rotating credential (for example an Azure Entra ID access token). That support is still connection-string only.

If instead you provision a known set of tenant databases up front through
[`CreateDatabasesForTenants`](/schema/#create-database), you *can* use a rotating credential: its
`MaintenanceDatabase()` option accepts a caller-owned `NpgsqlDataSource` carrying a periodic password
provider. See [Azure Database for PostgreSQL with Entra ID](/configuration/azure-managed-identity#database-provisioning-with-a-rotating-credential).
:::

Every tenant has a database of its own here, so there is no default tenant. A session or bulk insert that doesn't name
a tenant throws `DefaultTenantUsageDisabledException`, and anything that falls back on the default tenant's database,
like `store.Storage.Database`, throws `NotSupportedException`.

### Which tenants each database holds {#single-server-tenants-by-database}

To list the tenants of each database without creating a database, ask the tenancy:

```cs
var tenancy = (ISingleServerMultiTenancy)store.Options.Tenancy;

foreach (var (databaseName, tenantIds) in tenancy.TenantsByDatabase())
{
    Console.WriteLine($"{databaseName}: {string.Join(", ", tenantIds)}");
}
```

That lists every database configured with `WithTenants()` and `InDatabaseNamed()`, whether it exists yet or not. A
tenant that was never configured shows up only once this process has opened a session for it. `store.Storage.AllDatabases()`
gives the same tenants in each database's `TenantIds`, but it creates any configured database that is missing first,
and so does `DescribeDatabasesAsync()`. `store.Options.Tenancy.TryFindDatabase(tenantId)` finds a configured tenant's
database without creating it, and answers null when the database doesn't exist yet.

### Provisioning command timeout {#provisioning-command-timeout}

Creating a database can take a while on a busy server, longer than the command timeout you tuned for queries. So
`CREATE DATABASE` and `DROP DATABASE` run under their own command timeout, two minutes by default. Every other command
keeps the store's command timeout. The provisioning timeout only ever lengthens the timeout, so a longer store command
timeout is kept, and `TimeSpan.Zero` means no limit.

<!-- snippet: sample_provisioning_command_timeout_single_server -->
<a id='snippet-sample_provisioning_command_timeout_single_server'></a>
```cs
opts.MultiTenantedWithSingleServer(connectionString, t =>
{
    t.WithTenants("tenant1", "tenant2");
    t.ProvisioningCommandTimeout = TimeSpan.FromMinutes(5);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L19-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_provisioning_command_timeout_single_server' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`CreateDatabasesForTenants()` has the same setting, and extension installs (`CREATE EXTENSION`) use the one on
Weasel's migrator:

<!-- snippet: sample_provisioning_command_timeout_create_databases -->
<a id='snippet-sample_provisioning_command_timeout_create_databases'></a>
```cs
opts.CreateDatabasesForTenants(c =>
{
    c.ProvisioningCommandTimeout(TimeSpan.FromMinutes(5));
    c.ForTenant().CheckAgainstPgDatabase();
});

opts.Advanced.Migrator.ProvisioningCommandTimeout = TimeSpan.FromMinutes(5);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/multitenancy_documentation_samples.cs#L32-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_provisioning_command_timeout_create_databases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Master Table Tenancy Model

::: info
Use this option if you have any need to add new tenant databases at runtime without incurring any application downtime.
This option may also be easier to maintain than the static mapped option if the number of tenant databases grows large, but that's
going to be a matter of preference and taste rather than any hard technical reasoning
:::

Marten has a built in recipe for database multi-tenancy that discovers new tenant databases at runtime:

<!-- snippet: sample_master_table_multi_tenancy -->
<a id='snippet-sample_master_table_multi_tenancy'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(services =>
    {
        services.AddMarten(sp =>
            {
                var configuration = sp.GetRequiredService<IConfiguration>();
                var masterConnection = configuration.GetConnectionString("master");
                var options = new StoreOptions();

                // This is opting into a multi-tenancy model where a database table in the
                // master database holds information about all the possible tenants and their database connection
                // strings
                options.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
                {
                    x.ConnectionString = masterConnection;

                    // You can optionally configure the schema name for where the mt_tenants
                    // table is stored
                    x.SchemaName = "tenants";

                    // If set, this will override the database schema rules for
                    // only the master tenant table from the parent StoreOptions
                    x.AutoCreate = AutoCreate.CreateOrUpdate;

                    // Optionally seed rows in the master table. This may be very helpful for
                    // testing or local development scenarios
                    // This operation is an "upsert" upon application startup
                    x.RegisterDatabase("tenant1", configuration.GetConnectionString("tenant1"));
                    x.RegisterDatabase("tenant2", configuration.GetConnectionString("tenant2"));
                    x.RegisterDatabase("tenant3", configuration.GetConnectionString("tenant3"));

                    // Tags the application name to all the used connection strings as a diagnostic
                    // Default is the name of the entry assembly for the application or "Marten" if
                    // .NET cannot determine the entry assembly for some reason
                    x.ApplicationName = "MyApplication";
                });

                // Other Marten configuration

                return options;
            })
            // All detected changes will be applied to all
            // the configured tenant databases on startup
            .ApplyAllDatabaseChangesOnStartup();;
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/EventSourcingTests/Examples/MultiTenancyExamples.cs#L15-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_master_table_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With this model, Marten sets up a table named `mt_tenant_databases` with three columns:

1. `tenant_id`
2. `connection_string`
3. `disabled` (`boolean`, default `false`), set by `DisableTenantAsync()`

At runtime, when you ask for a new session for a specific tenant like so:

```csharp
using var session = store.LightweightSession("tenant1");
```

This new Marten tenancy strategy will first look for a database with the “tenant1” identifier its own memory, 
and if it’s not found, will try to reach into the database table to “find” the connection string for this 
newly discovered tenant. If a record is found, the new tenancy strategy caches the information, and proceeds just like normal.

The cache follows the table. Disabling, removing or clearing tenants through the tenancy evicts them straight away, and
whenever Marten re-reads the table (as the async daemon does to discover new tenant databases), a cached tenant whose
row has since been deleted or disabled, by another node or by hand, is evicted too. A disabled tenant is refused with
`DisabledTenantException`, an unregistered one with `UnknownTenantIdException`.

Now, let me try to anticipate a couple questions you might have here:

* **Can Marten track and apply database schema changes to new tenant databases at runtime?** Yes, Marten does the schema check tracking on a database by database basis. This means that if you add a new tenant database to that underlying table, Marten will absolutely be able to make schema changes as needed to just that tenant database regardless of the state of other tenant databases.
* **Will the Marten command line tools recognize new tenant databases?** Yes, same thing. If you call `dotnet run -- db-apply` for example (see [db-apply](https://weasel.jasperfx.net/cli/db-apply.html), whose `--parallel` flag exists for exactly this case), Marten will do the schema migrations independently for each tenant database, so any outstanding changes will be performed on each tenant database. The same goes for `db-assert`, `db-patch` and `resources setup`.
* **Can Marten spin up asynchronous projections for a new tenant database without requiring downtime?** Yes. This integration test proves it:

<!-- snippet: sample_add_tenant_database_and_verify_the_daemon_projections_are_running -->
<a id='snippet-sample_add_tenant_database_and_verify_the_daemon_projections_are_running'></a>
```cs
[Fact]
public async Task add_tenant_database_and_verify_the_daemon_projections_are_running()
{
    // In this code block, I'm adding new tenant databases to the system that I
    // would expect Marten to discover and start up an asynchronous projection
    // daemon for all three newly discovered databases
    var tenancy = (MasterTableTenancy)theStore.Options.Tenancy;
    await tenancy.AddDatabaseRecordAsync("tenant1", tenant1ConnectionString);
    await tenancy.AddDatabaseRecordAsync("tenant2", tenant2ConnectionString);
    await tenancy.AddDatabaseRecordAsync("tenant3", tenant3ConnectionString);

    // This is a new service in Marten specifically to help you interrogate or
    // manipulate the state of running asynchronous projections within the current process
    var coordinator = _host.Services.GetRequiredService<IProjectionCoordinator>();
    var daemon1 = await coordinator.DaemonForDatabase("tenant1");
    var daemon2 = await coordinator.DaemonForDatabase("tenant2");
    var daemon3 = await coordinator.DaemonForDatabase("tenant3");

    // Just proving that the configured projections for the 3 new databases
    // are indeed spun up and running after Marten's new daemon coordinator
    // "finds" the new databases
    await daemon1.WaitForShardToBeRunning("TripCustomName:All", 30.Seconds());
    await daemon2.WaitForShardToBeRunning("TripCustomName:All", 30.Seconds());
    await daemon3.WaitForShardToBeRunning("TripCustomName:All", 30.Seconds());
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/MultiTenancy/dynamic_spin_up_of_dynamic_tenants.cs#L92-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_add_tenant_database_and_verify_the_daemon_projections_are_running' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The async daemon checks regularly that some node runs every async projection on every known database, so it picks up a new tenant database without a restart.

### Managing tenants at runtime {#managing-master-table-tenants}

`MasterTableTenancy` has methods for the whole life of a tenant. Each takes an optional `CancellationToken`, and each
creates the `mt_tenant_databases` table first if it does not exist yet:

| Method | What it does |
| --- | --- |
| `AddDatabaseRecordAsync(tenantId, connectionString)` | Adds the tenant's row, or updates its connection string, and caches its database straight away |
| `DisableTenantAsync(tenantId)` | Sets `disabled` on the tenant's row and evicts it from the cache. The row is kept, and the tenant is refused with `DisabledTenantException` until it is enabled again |
| `EnableTenantAsync(tenantId)` | Clears `disabled`. The tenant is loaded again the next time it is used. Enabling a tenant that has no row does nothing |
| `AllDisabledAsync()` | Returns the ids of the disabled tenants |
| `DeleteDatabaseRecordAsync(tenantId)` | Evicts the tenant and deletes its row. The tenant's own database is left alone |
| `ClearAllDatabaseRecordsAsync()` | Evicts every tenant and deletes every row, which is handy between integration tests |

<!-- snippet: sample_master_table_tenant_lifecycle -->
<a id='snippet-sample_master_table_tenant_lifecycle'></a>
```cs
var tenancy = (MasterTableTenancy)store.Options.Tenancy;

// Add a tenant, or change its connection string
await tenancy.AddDatabaseRecordAsync("tenant4", "tenant4 connection string", token);

// Switch a tenant off without losing its record. Sessions for it
// are refused with DisabledTenantException until it is enabled again
await tenancy.DisableTenantAsync("tenant4", token);
IReadOnlyList<string> disabled = await tenancy.AllDisabledAsync(token);
await tenancy.EnableTenantAsync("tenant4", token);

// Delete a tenant's record. Its database is left alone
await tenancy.DeleteDatabaseRecordAsync("tenant4", token);

// Delete every tenant record, handy between integration tests
await tenancy.ClearAllDatabaseRecordsAsync(token);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/Examples/ConfigurationDocsSamples.cs#L265-L284' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_master_table_tenant_lifecycle' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The same operations are available without the cast through `IDynamicTenantSource<string>`, the store-agnostic tenant
administration interface from JasperFx that tools such as CritterWatch use. Its `RemoveTenantAsync()` is
`DeleteDatabaseRecordAsync()`, and its methods take no `CancellationToken`. `AddMarten(opts => ...)` and
`AddMarten(storeOptions)` register it in the container when the tenancy they configure is dynamic, as master table
tenancy is:

<!-- snippet: sample_master_table_tenant_lifecycle_from_services -->
<a id='snippet-sample_master_table_tenant_lifecycle_from_services'></a>
```cs
// AddMarten(opts => ...) registers this when the tenancy it
// configures is dynamic, master table tenancy included
var tenants = services.GetRequiredService<IDynamicTenantSource<string>>();

await tenants.AddTenantAsync("tenant5", "tenant5 connection string");
await tenants.DisableTenantAsync("tenant5");
await tenants.EnableTenantAsync("tenant5");

// Deletes the tenant's record, not its database
await tenants.RemoveTenantAsync("tenant5");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/Examples/ConfigurationDocsSamples.cs#L310-L323' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_master_table_tenant_lifecycle_from_services' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `AddMarten(sp => ...)` overload used in the master table example above cannot tell when it is registered whether
the tenancy it will build is dynamic, and neither can a tenancy configured later through `ConfigureMarten()` or a store
added with `AddMartenStore<T>()`. Ask for the registration with `ExposeDynamicTenantSource()` <Badge type="tip" text="10.0" />
in those cases. It is resolved from the built store, and resolving it throws if the store's tenancy turns out not to be
dynamic:

<!-- snippet: sample_expose_dynamic_tenant_source -->
<a id='snippet-sample_expose_dynamic_tenant_source'></a>
```cs
services.AddMarten(sp =>
    {
        var options = new StoreOptions();
        options.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
        {
            x.ConnectionString = "master database connection string";
        });

        return options;
    })
    // The tenancy is only built from the function above when the store is,
    // so ask for IDynamicTenantSource<string> to be registered
    .ExposeDynamicTenantSource();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/Examples/ConfigurationDocsSamples.cs#L289-L305' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_expose_dynamic_tenant_source' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Sharded Multi-Tenancy with Database Pooling <Badge type="tip" text="8.x" />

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

### Configuration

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

### Tenant Assignment Strategies

When a previously unknown tenant ID is encountered, Marten needs to decide which database in the pool
should host that tenant. Three built-in strategies are available, and you can provide your own.

#### Hash Assignment (Default)

```csharp
x.UseHashAssignment();
```

Uses a deterministic FNV-1a hash of the tenant ID modulo the number of available (non-full) databases.
This is the fastest strategy and requires no database queries to make the assignment decision. A tenant keeps the
database it was first assigned. While the pool doesn't change, the same tenant id always hashes to the same database.

Best for: systems where tenants are roughly equal in size and you want even distribution without any
management overhead.

#### Smallest Database Assignment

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

#### Explicit Assignment

```csharp
x.UseExplicitAssignment();
```

Requires all tenants to be pre-assigned to a database via the admin API before they can be used.
Any attempt to use an unrecognized tenant ID throws an `UnknownTenantIdException`. This gives you
complete control over tenant placement at the cost of requiring an upfront registration step.

Best for: regulated environments where tenant placement must be deliberate, or when you need to
co-locate related tenants in the same database.

#### Custom Strategy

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

### Database Registry Tables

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

### Admin API

Marten provides an admin API on `IDocumentStore.Advanced` for managing the database pool and tenant
assignments at runtime. All mutating operations acquire a PostgreSQL advisory lock on the master
database to prevent concurrent corruption.

#### Adding Tenants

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

#### Managing the Database Pool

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

#### Implicit Assignment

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

#### When an Assigned Database Is Missing {#assigned-shard-not-found}

A tenant stays on the database it was assigned to. If that database is no longer in the pool, opening a session for the
tenant throws `AssignedShardNotFoundException`, with the `TenantId` and `DatabaseId`. Marten doesn't pick another
database, because the tenant's data is still on the old one. Add the database back with `AddDatabaseToPoolAsync()`, or
move the tenant's data yourself and then assign the tenant explicitly with `AddTenantToShardAsync()`.

### Async Daemon Support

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
[per-tenant event partitioning](/events/multitenancy#per-tenant-event-partitioning): sharding distributes tenants
across the database pool, while `Events.UseTenantPartitionedEvents` physically isolates each tenant's events (and
projection progress) *within* whichever database hosts that tenant, running one daemon agent per (database, tenant).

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

## Write your own tenancy strategy!

:::tip
It is strongly recommended that you first refer to the existing Marten options for per-database multi-tenancy before you write your own model. There are several helpers in the Marten codebase that will hopefully make this task easier. Failing all else, please feel free to ask questions in the [Marten's Discord channel](https://discord.gg/WMxrvegf8H) about custom multi-tenancy strategies.
:::

The multi-tenancy strategy is pluggable. Start by implementing the `Marten.Storage.ITenancy` interface:

<!-- snippet: sample_itenancy -->
<a id='snippet-sample_itenancy'></a>
```cs
/// <summary>
///     Pluggable interface for Marten multi-tenancy by database
/// </summary>
public interface ITenancy: IDatabaseSource, IDisposable, IDatabaseUser
{
    /// <summary>
    ///     The default tenant. This can be null.
    /// </summary>
    Tenant Default { get; }

    /// <summary>
    ///     A composite document cleaner for the entire collection of databases
    /// </summary>
    IDocumentCleaner Cleaner { get; }

    /// <summary>
    ///     Retrieve or create a Tenant for the tenant id.
    /// </summary>
    /// <param name="tenantId"></param>
    /// <exception cref="UnknownTenantIdException"></exception>
    /// <returns></returns>
    Tenant GetTenant(string tenantId);

    /// <summary>
    ///     Retrieve or create a tenant for the tenant id
    /// </summary>
    /// <param name="tenantId"></param>
    /// <returns></returns>
    ValueTask<Tenant> GetTenantAsync(string tenantId);

    /// <summary>
    ///     Find or create the named database
    /// </summary>
    /// <param name="tenantIdOrDatabaseIdentifier"></param>
    /// <returns></returns>
    ValueTask<IMartenDatabase> FindOrCreateDatabase(string tenantIdOrDatabaseIdentifier);

    /// <summary>
    ///     Find or create the named database
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    ValueTask<IMartenDatabase> FindDatabase(DatabaseId id)
    {
        throw new NotImplementedException("You will need to implement this interface method to use a Marten store with Wolverine projection/subscription distribution");
    }

    /// <summary>
    ///     Find the named database WITHOUT creating or provisioning anything, returning null when the
    ///     tenant id or database identifier resolves to nothing. This is the read-only counterpart to
    ///     <see cref="FindOrCreateDatabase"/>, for diagnostics and monitoring reads that must not change
    ///     what exists just by being called.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     #5400. <see cref="FindOrCreateDatabase"/> is documented as "find or create" and several tenancy
    ///     models take the second half literally: sharded tenancy assigns an unknown tenant to a shard and
    ///     runs partition + sequence DDL for it, and single-server tenancy creates a whole PostgreSQL
    ///     database named after the id. That is correct for real tenant traffic and wrong for an explorer
    ///     read, where a typo'd or retired tenant id would silently bring a tenant into existence.
    ///     </para>
    ///     <para>
    ///     The default implementation delegates to <see cref="FindOrCreateDatabase"/> so an existing custom
    ///     tenancy keeps working exactly as before rather than breaking on an added member. That default is
    ///     deliberately the permissive one: a tenancy that provisions will still provision until it
    ///     overrides this, which is no worse than today. Marten's own tenancy models all override it.
    ///     </para>
    /// </remarks>
    /// <param name="tenantIdOrDatabaseIdentifier"></param>
    /// <returns>The database, or null when nothing is registered under that identifier.</returns>
    async ValueTask<IMartenDatabase?> TryFindDatabase(string tenantIdOrDatabaseIdentifier)
        => await FindOrCreateDatabase(tenantIdOrDatabaseIdentifier).ConfigureAwait(false);

    /// <summary>
    ///  Asserts that the requested tenant id is part of the current database
    /// </summary>
    /// <param name="database"></param>
    /// <param name="tenantId"></param>
    bool IsTenantStoredInCurrentDatabase(IMartenDatabase database, string tenantId);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten/Storage/ITenancy.cs#L21-L104' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_itenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Assuming that we have a custom `ITenancy` model:

<!-- snippet: sample_myspecialtenancy -->
<a id='snippet-sample_myspecialtenancy'></a>
```cs
// Make sure you implement the Dispose() method and
// dispose all MartenDatabase objects
public class MySpecialTenancy: ITenancy
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/using_per_database_multitenancy.cs#L30-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_myspecialtenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

We can utilize that by applying that model at configuration time:

<!-- snippet: sample_apply_custom_tenancy -->
<a id='snippet-sample_apply_custom_tenancy'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("connection string");

    // Apply custom tenancy model
    opts.Tenancy = new MySpecialTenancy();
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/using_per_database_multitenancy.cs#L82-L92' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_apply_custom_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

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
