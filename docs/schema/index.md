---
description: "How Marten uses PostgreSQL schemas, tables and functions, and how to create databases for tenants."
---

# Marten and the PostgreSQL Schema

Marten works by adding tables and functions (yes, Virginia, we've let stored procedures creep back into our life) to a PostgreSQL schema. Marten will generate and add a table and matching `upsert` function for each unique document type as needed. It also adds some other tables and functions for the [event store functionality](/events/) and [HiLo id generation](/documents/identity)

In all cases, the Marten schema objects are all prefixed with `mt_.`

As of Marten v0.8, you have much finer grained ability to control the automatic generation or updates of schema objects through the
`StoreOptions.AutoCreateSchemaObjects` like so:

<!-- snippet: sample_autocreateschemaobjects -->
<a id='snippet-sample_autocreateschemaobjects'></a>
```cs
var store = DocumentStore.For(opts =>
{
    // Marten will create any new objects that are missing,
    // attempt to update tables if it can, but drop and replace
    // tables that it cannot patch. The only mode that can lose
    // a whole table's data.
    opts.AutoCreateSchemaObjects = AutoCreate.All;

    // Marten will create any new objects that are missing and
    // update tables in place where it can. It never drops a whole
    // table -- but the update delta DOES drop columns, indexes and
    // foreign keys that the configuration no longer declares. For
    // example, removing a [DuplicateField] drops that column and
    // the data in it.
    opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;

    // Marten will create missing objects on demand, but
    // will not change any existing schema objects
    opts.AutoCreateSchemaObjects = AutoCreate.CreateOnly;

    // Marten will neither create nor update any schema object --
    // and will not validate one either. The lazy storage check
    // simply returns, so a missing or stale table surfaces later
    // as a raw PostgreSQL error ("42P01 relation does not exist").
    // Use db-assert / AssertDatabaseMatchesConfigurationAsync()
    // for the validation. Note that db-apply, "resources setup"
    // and ApplyAllConfiguredChangesToDatabaseAsync() deliberately
    // treat None as CreateOrUpdate and migrate anyway.
    opts.AutoCreateSchemaObjects = AutoCreate.None;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/StoreOptionsTests.cs#L51-L86' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_autocreateschemaobjects' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To prevent unnecessary loss of data, even in development, on the first usage of a document type, Marten will:

1. Compare the current schema table to what's configured for that document type
2. If the table matches, do nothing
3. If the table is missing, try to create the table depending on the auto create schema setting shown above
4. If the table has new, searchable columns, adds the new column and runs an "UPDATE" command to duplicate the
   information in the JsonB data field. Do note that this could be expensive for large tables. This is also impacted
   by the auto create schema mode shown above.

Our thought is that in development you probably run in the "All" mode, but in production use one of the more restrictive auto creation modes.

::: tip
The `AutoCreate` policy and the migration engine behind it belong to [Weasel](https://weasel.jasperfx.net/core/schema-migrations.html#autocreate-policy),
which Marten shares with Polecat, Fisher and Wolverine. For the choice between letting Marten migrate lazily, applying the schema at startup,
running `db-apply` or `resources setup` as a deployment step, or handing `db-patch` scripts to a DBA, see
[Schema Migrations and Patches](/schema/migrations#choosing-an-approach).
:::

Marten also checks whether each table's columns, indexes, foreign keys and partitions match what is configured in the
document store, and updates them if necessary based on the same All/None/CreateOnly/CreateOrUpdate rules as the tables
themselves.

## Overriding Schema Name

By default marten will use the default `public` database schema to create the document tables and functions. You may, however, choose to set a different document store database schema name, like so:

```cs
// opts is the StoreOptions in AddMarten() or DocumentStore.For()
opts.DatabaseSchemaName = "other";
```

The `Hilo` sequence table is always created in this document store database schema.

If you wish to assign certain document tables to different (new or existing) schemas, you can do so like that:

```cs
opts.Schema.For<User>().DatabaseSchemaName("other");
```

With no other configuration, that creates the `User` table as `other.mt_doc_user`, while every other document type stays in
the store's schema, as `public.mt_doc_company` for example. When a schema doesn't exist it will be generated in the database.

### Event Store

The EventStore database object are by default created in the document store DatabaseSchemaName. This can be overridden by setting the DatabaseSchemaName property of the event store options.

```cs
opts.Events.DatabaseSchemaName = "event_store";
```

This will ensure that all EventStore tables (`mt_streams`, `mt_events`, ...) and functions are created in the `event_store` schema.

## Create Database

::: warning
You will probably need to use the `AddMarten().ApplyAllDatabaseChangesOnStartup()` option to force Marten to check and build additional databases on start up times by registering
an `IHostedService` into your system that will run on startup.
:::

Marten can be configured to create (or drop & create) databases in case they do not exist. This is done via store options, through `StoreOptions.CreateDatabasesForTenants`.
Note that this functionality is only available by bootstrapping Marten as part of an `IHost` and does not execute by 
merely building a `DocumentStore`. This change was made in V7 so the database connectivity could run with asynchronous code. You 
might need to add `Persist Security Info Property=true` to your connection string if there is any issue with PostgreSQL claiming
that it is missing a password.

<!-- snippet: sample_marten_create_database -->
<a id='snippet-sample_marten_create_database'></a>
```cs
var maintenanceConnectionString = ConnectionSource.ConnectionString;
var applicationConnectionString = "";
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(options =>
{
    // This might be different than the maintenance connection string
    options.Connection(applicationConnectionString);

    options.CreateDatabasesForTenants(c =>
    {
        // Specify a db to which to connect in case database needs to be created.
        // If not specified, defaults to 'postgres' on the connection for a tenant.
        c.MaintenanceDatabase(maintenanceConnectionString);
        c.ForTenant()
            .CheckAgainstPgDatabase()

            .WithOwner("postgres")
            .WithEncoding("UTF-8")
            .ConnectionLimit(-1);
    });
});

using var host = builder.Build();

// NOTE: The new database will only be built upon the call to IHost.StartAsync()
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/StressTests/create_database_Tests.cs#L21-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_create_database' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ForTenant()` has these options:

| Method | What it does |
| --- | --- |
| `WithOwner()`, `WithEncoding()`, `ConnectionLimit()` | Set `OWNER`, `ENCODING` and `CONNECTION LIMIT` |
| `LcCollate()`, `LcType()` | Set `LC_COLLATE` and `LC_CTYPE` |
| `TableSpace()` | Sets the default `TABLESPACE` |
| `CheckAgainstPgDatabase()` | Looks the database up in `pg_database` instead of trying to connect to it |
| `DropExisting()` | Drops an existing database and creates it again. Pass `true` to close its open connections first |
| `OnDatabaseCreated()` | Runs your callback after the database is created. The connection it gets is to the maintenance database, not the new one |

Marten doesn't set `TEMPLATE`. PostgreSQL only accepts an encoding or locale that differs from `template1` when the new
database is created from `template0`, so such a combination fails.

Databases are checked for existence upon store initialization. By default, connection attempts are made against the databases specified for tenants. If a connection attempt results in an invalid catalog error (3D000), database creation is triggered. `ITenantDatabaseCreationExpressions.CheckAgainstPgDatabase` can be used to alter this behavior to check for database existence from `pg_database`.

<!-- Jeremy to review -->
The databases are created before anything else sets them up, whichever way that happens <Badge type="tip" text="10.0" />:

- on `IHost.StartAsync()`, with `ApplyAllDatabaseChangesOnStartup()`, as above;
- under JasperFx's `AddResourceSetupOnStartup()`, which starts ahead of Marten's own hosted service. The databases exist
  before any resource is set up, so another tool's storage in the same databases, such as Wolverine's message storage,
  is covered too;
- from the command line, which never starts the host, by the setup commands: `dotnet run -- resources setup` and
  `db-apply`. `--database` doesn't stop `db-apply` creating every configured database that is missing, not only the
  one named.

<!-- Jeremy to review -->
The read-only commands never create a database: `db-assert`, `db-patch`, `db-list`, `db-dump`, `resources check` and
`resources statistics`. A check that created what it was checking would hide the problem it exists to find. `db-list`,
`db-assert` and `db-patch` name each configured database that doesn't exist yet, and `db-assert` and `db-patch` fail on
it, saying the database does not exist. `db-patch` writes no patch for it.

A database is only ever dropped by starting the host. `DropExisting()` applies on `IHost.StartAsync()` (with or without
`AddResourceSetupOnStartup()`) and on `IHost.SetupResources()` or `IHost.ResetResourceState()` in a test. The command
line creates a missing database but never drops an existing one, whatever `DropExisting()` says.

Note that database creation requires the `CREATEDB` privilege. See PostgreSQL [CREATE DATABASE](https://www.postgresql.org/docs/current/static/sql-createdatabase.html) documentation for more.

`CREATE DATABASE` and `DROP DATABASE` run under their own command timeout, two minutes by default, rather than the store's
command timeout, which is usually tuned for queries. Change it with `ProvisioningCommandTimeout()` inside
`CreateDatabasesForTenants()`. See [Provisioning command timeout](/configuration/multitenancy#provisioning-command-timeout).

::: tip
`MaintenanceDatabase()` also accepts a caller-owned `NpgsqlDataSource` instead of a connection string. Use that overload when the maintenance server authenticates with a rotating credential — for example an Azure Entra ID / managed-identity access token — so provisioning can log in through the data source's token provider. See [Azure Database for PostgreSQL with Entra ID](/configuration/azure-managed-identity#database-provisioning-with-a-rotating-credential).
:::
