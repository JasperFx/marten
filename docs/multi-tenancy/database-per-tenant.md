---
description: "Give each tenant, or group of tenants, its own PostgreSQL database with Marten."
---

# Database per Tenant

With these strategies, each tenant, or each group of tenants, has a database of its own. To compare them with the others, see
[Which Strategy Do I Need?](/multi-tenancy/#choosing-a-strategy) For opening sessions, applying schema changes and
querying across the databases, see [Working with Many Tenant Databases](/multi-tenancy/managing-databases).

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
