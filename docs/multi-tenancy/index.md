---
description: Choose a multi-tenancy strategy for Marten, from shared tables with a tenant id to a database per tenant or a sharded pool of databases.
---

# Multi-Tenancy

Marten can keep the data of separate tenants apart in two ways, and you can combine them:

* **Conjoined**: tenants share the same tables, and a `tenant_id` column separates their data.
* **Separate databases**: each tenant, or each group of tenants, has a database of its own.

## Which Strategy Do I Need? {#choosing-a-strategy}

Start with the first row that meets your needs.

| Strategy | Where a tenant's data lives | Adding a tenant | Choose it when |
| --- | --- | --- | --- |
| Conjoined [documents](/multi-tenancy/documents) and [events](/multi-tenancy/events) | Shared tables, separated by `tenant_id` | Nothing to do | You want the simplest setup, with one database to run |
| Conjoined with partitions, for [documents](/multi-tenancy/partitioning) or [events](/multi-tenancy/event-partitioning) | A PostgreSQL partition per tenant, in one database | Add the tenant's partitions at runtime | The shared tables have become a bottleneck |
| [Static database mapping](/multi-tenancy/database-per-tenant#static-database-to-tenant-mapping) | The database you mapped it to | Create the database, and change the configuration | You have a small, fixed set of tenant databases |
| [Single instance](/multi-tenancy/database-per-tenant#single-instance-multi-tenancy) | Its own database on one PostgreSQL server | Marten creates the database | You're developing or testing with a database per tenant |
| [Master table](/multi-tenancy/database-per-tenant#master-table-tenancy-model) | Its own database, on any server | Create the database, and add a row to a table at runtime | You add tenant databases without downtime |
| [Sharded pool](/multi-tenancy/sharded) | Partitions in one of a pool of databases | Marten assigns a database, or you do | You have very many tenants and very large volumes |

To have PostgreSQL itself enforce the separation in conjoined document tables, add
[Row Level Security](/multi-tenancy/row-level-security). If none of these fit, you can
[write your own tenancy strategy](/multi-tenancy/database-per-tenant#write-your-own-tenancy-strategy).

## Common Questions

* *Can I combine [conjoined multi-tenancy](/multi-tenancy/documents) and database per tenant?* - That's a **yes**.
* *Does Marten know how to handle database migrations with multiple databases?* - Yes.
* *Will the [async daemon](/events/async-daemon/) work with multiple databases?* - Yes, and there's nothing else you need to do to enable that on the async daemon side
* *Does the `IDocumentStore.Advanced` features work for multiple databases?* - This is a little more complicated, but the answer is still yes. See [Administering Multiple Databases](/multi-tenancy/managing-databases#administering-multiple-databases).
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

## Multi-Tenancy in Other Features

* [Unique index per tenant](/documents/indexing/unique#unique-index-per-tenant)
* [Bulk appending events](/events/bulk-appending#multi-tenancy)
* [Multi-stream projections under conjoined tenancy](/events/projections/multi-stream-projections#under-conjoined-tenancy) and [rollups by tenant](/events/projections/multi-stream-projections#rollup-by-tenant-id)
* [EF Core projections](/events/projections/efcore#conjoined-multi-tenancy)
* [Daemon memory with many tenants](/events/async-daemon/tuning#bounding-daemon-memory-with-per-tenant-agents)
* [Creating tenant databases](/schema/#create-database)
