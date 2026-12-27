---
description: "Split Marten's conjoined document tables into PostgreSQL partitions by tenant."
---

# Partitioning Document Tables by Tenant

Both options on this page build on [conjoined documents](/multi-tenancy/documents). To partition the event tables, see
[Per-Tenant Event Partitioning](/multi-tenancy/event-partitioning).

## Partitioning by Tenant <Badge type="tip" text="7.26" /> {#partitioning-by-tenant}

::: warning
This is an "opt in" model so as to not impact existing users. Moving from non-partitioned to partitioned tables
_may_ require some system downtime as this requires some potentially destructive changes to the database as Marten
will have to copy, drop, and recreate the document storage.
:::

If you are using conjoined multi-tenancy with Marten, you may be able to achieve a significant performance gain
by opting into [PostgreSQL table partitioning](https://www.postgresql.org/docs/current/ddl-partitioning.html) based on the tenant id. This can be a way to achieve greater scalability
without having to take on the extra deployment complexity that comes with multi-tenancy through separate databases. In effect,
this lets PostgreSQL store data in smaller, tenant specific table partitions.

To enable table partitioning by the tenant id for all document types, use this syntax:

<!-- snippet: sample_tenancy-configure-through-policy_with_partitioning -->
<a id='snippet-sample_tenancy-configure-through-policy_with_partitioning'></a>
```cs
storeOptions.Policies.AllDocumentsAreMultiTenantedWithPartitioning(x =>
{
    // Selectively by LIST partitioning
    x.ByList()
        // Adding explicit table partitions for specific tenant ids
        .AddPartition("t1", "T1")
        .AddPartition("t2", "T2");

    // OR Use LIST partitioning, but allow the partition tables to be
    // controlled outside of Marten by something like pg_partman
    // https://github.com/pgpartman/pg_partman
    x.ByExternallyManagedListPartitions();

    // OR Just spread out the tenant data by tenant id through
    // HASH partitioning
    // This is using three different partitions with the supplied
    // suffix names
    x.ByHash("one", "two", "three");

    // OR Partition by tenant id based on ranges of tenant id values
    x.ByRange()
        .AddRange("north_america", "na", "nazzzzzzzzzz")
        .AddRange("asia", "a", "azzzzzzzz");

    // OR use RANGE partitioning with the actual partitions managed
    // externally
    x.ByExternallyManagedRangePartitions();
}, PrimaryKeyTenancyOrdering.TenantId_Then_Id);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L117-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-configure-through-policy_with_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The primary key of a partitioned, conjoined table is `(tenant_id, id)` (`PrimaryKeyTenancyOrdering.TenantId_Then_Id`),
both here and with the per-document `MultiTenantedWithPartitioning()`. Before Marten 10 the overload without a
`PrimaryKeyTenancyOrdering` argument used `(id, tenant_id)` instead; pass `PrimaryKeyTenancyOrdering.Id_Then_TenantId` to
keep that primary key.

To enable partitioning for a specific document type, use this option:

<!-- snippet: sample_configure_partitioning_on_single_table -->
<a id='snippet-sample_configure_partitioning_on_single_table'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    opts.Schema.For<User>().MultiTenantedWithPartitioning(x =>
    {
        x.ByExternallyManagedListPartitions();
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L200-L212' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_partitioning_on_single_table' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And lastly, if you need to use a mix of tenanted and global document types, but still want to use a consistent 
partitioning scheme for the document types that are tenanted, you have this option:

<!-- snippet: sample_multi_tenancy_partitioning_policy -->
<a id='snippet-sample_multi_tenancy_partitioning_policy'></a>
```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    // This document type is global, so no tenancy
    opts.Schema.For<Region>().SingleTenanted();

    // We want these document types to be tenanted
    opts.Schema.For<Invoice>().MultiTenanted();
    opts.Schema.For<User>().MultiTenanted();

    // Apply table partitioning by tenant id to each document type
    // that is using conjoined multi-tenancy
    opts.Policies.PartitionMultiTenantedDocuments(x =>
    {
        x.ByExternallyManagedListPartitions();
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L217-L238' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_multi_tenancy_partitioning_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Marten-Managed Table Partitioning by Tenant <Badge type="tip" text="7.28" /> {#marten-managed-table-partitioning-by-tenant}

Use this when you have many tenants, use conjoined tenancy, and want a table partition per tenant. Marten stores each
tenant id and its partition name in a table it manages, and creates the partitions for every conjoined document type.

Here's a sample of using this feature. First, the configuration is:

<!-- snippet: sample_configure_marten_managed_tenant_partitioning -->
<a id='snippet-sample_configure_marten_managed_tenant_partitioning'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("marten"));

    // Make all document types use "conjoined" multi-tenancy -- unless explicitly marked with
    // [SingleTenanted] or explicitly configured via the fluent interfce
    // to be single-tenanted
    opts.Policies.AllDocumentsAreMultiTenanted();

    // It's required to explicitly tell Marten which database schema to put
    // the mt_tenant_partitions table
    opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/marten_managed_tenant_id_partitioning.cs#L306-L323' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_marten_managed_tenant_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The tenant to partition name mapping will be stored in a table created by Marten called `mt_tenant_partitions` with
two columns:

1. `partition_name` -- really the partition table suffix name. If you want a one to one relationship, this is the tenant id
2. `partition_value`-- the value of the tenant id

Before the application is initialized, it's possible to load or delete data directly into these tables. At runtime, 
you can add new tenant id partitions with this helper API on `IDocumentStore.Advanced`:

<!-- snippet: sample_add_managed_tenants_at_runtime -->
<a id='snippet-sample_add_managed_tenants_at_runtime'></a>
```cs
await theStore
    .Advanced
    // This is ensuring that there are tenant id partitions for all multi-tenanted documents
    // with the named tenant ids
    .AddMartenManagedTenantsAsync(CancellationToken.None, "a1", "a2", "a3");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/marten_managed_tenant_id_partitioning.cs#L86-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_add_managed_tenants_at_runtime' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The API above will try to add any missing table partitions to all known document types. There is also a separate overload
that will take a `Dictionary<string, string>` argument that maps tenant ids to a named partition suffix. This might 
be valuable if you frequently query for multiple tenants at one time. We think that the 1 to 1 tenant id to partition model
is a good default approach though. 

::: tip
You may want to tell Marten about all possible document types upfront, with `opts.RegisterDocumentType<T>()` or
`opts.Schema.For<T>()`, so that it is better able to add the partitions for each tenant id as needed.
:::

To exempt document types from having partitioned tables, such as for tables you expect to be so small that there's no value and maybe
even harm by partitioning, you can use either an attribute on the document type:

<!-- snippet: sample_using_donotpartitionattribute -->
<a id='snippet-sample_using_donotpartitionattribute'></a>
```cs
[DoNotPartition]
public class DocThatShouldBeExempted1
{
    public Guid Id { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/marten_managed_tenant_id_partitioning.cs#L353-L361' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_donotpartitionattribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or exempt a single document type through the fluent interface:

<!-- snippet: sample_exempt_from_partitioning_through_fluent_interface -->
<a id='snippet-sample_exempt_from_partitioning_through_fluent_interface'></a>
```cs
Options.Schema.For<DocThatShouldBeExempted2>().DoNotPartition();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/MultiTenancyTests/marten_managed_tenant_id_partitioning.cs#L38-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_exempt_from_partitioning_through_fluent_interface' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Partitioning your own tables by tenant <Badge type="tip" text="10.0" /> {#partitioning-your-own-tables-by-tenant}

If you add your own tables to the store through `opts.Storage.ExtendedSchemaObjects` and want them partitioned per
tenant the same way as the document tables, use `opts.Storage.PartitionPerTenant(table)`:

<!-- snippet: sample_partition_extended_table_per_tenant -->
<a id='snippet-sample_partition_extended_table_per_tenant'></a>
```cs
var table = new Table(new DbObjectName(_schema, "ledger_entries"));
table.AddColumn<Guid>("id").AsPrimaryKey();
table.AddColumn<string>("tenant_id").NotNull();
table.AddColumn<int>("amount");

// One LIST partition per tenant, created as tenants are added,
// and left alone by later schema migrations
opts.Storage.PartitionPerTenant(table);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/Partitioning/partition_extended_table_per_tenant.cs#L62-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_partition_extended_table_per_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The table needs a `tenant_id` column. Marten adds it to the table's primary key, because PostgreSQL requires the
partition key there, and adds the table to `ExtendedSchemaObjects` if you haven't already. `AddMartenManagedTenantsAsync()`
then creates each tenant's partition in your table along with the document tables.

You can wire this up by hand, but don't skip `IgnorePartitionsInMigration`. Without it, a schema migration compares
the partitions it expects with the ones that exist, and on a database that already has tenants it can decide to
rebuild the whole table through a `_temp` copy. `PartitionPerTenant()` sets it for you, just like Marten does for its
own tables.

The store has to use Marten-managed tenant partitioning (`Policies.PartitionMultiTenantedDocumentsUsingMartenManagement()`,
`Events.UseTenantPartitionedEvents` or sharded tenancy). If it doesn't, building the store throws.
