---
description: "Keep each tenant's documents separate in shared tables with Marten's conjoined multi-tenancy."
---

# Multi-Tenanted Documents

Marten supports multi-tenancy to provide data isolation between tenants, aka groups of users. In effect, this allows scoping storage operations, such as persisting and loading data, so that no tenant can access data of others. Marten provides multi-tenancy at the logical level, by associating data records with a tenant identifier. In addition, multi-tenancy through separate databases is supported via separate database tenancy strategies.

By default, Marten operates in single-tenancy mode (`TenancyStyle.Single`) with multi-tenancy disabled.

Once configured for multi-tenancy, Marten exposes it via sessions (`IQuerySession`, `IDocumentSession`) scoped to specific tenants, as well as `ForTenant()` on a session and tenant overloads of `BulkInsertAsync()`.

Whether `Acme` and `acme` are the same tenant depends on `TenantIdStyle`. [Tenant Id Casing](https://shared-libs.jasperfx.net/configuration/tenant-id-case) lists what each Critter Stack tool does with it.

## Scoping Sessions to Tenancy

The following sample demonstrates scoping a document session to tenancy identified as _tenant1_. With multi-tenancy enabled, the persisted `User` objects are then associated with the tenancy of the session.

<!-- snippet: sample_tenancy-scoping-session-write -->
<a id='snippet-sample_tenancy-scoping-session-write'></a>
```cs
// Write some User documents to tenant "tenant1"
using (var session = store.LightweightSession("tenant1"))
{
    session.Store(new User { UserName = "Bill" });
    session.Store(new User { UserName = "Lindsey" });
    await session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L58-L68' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-scoping-session-write' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As with storing, the load operations respect tenancy of the session.

<!-- snippet: sample_tenancy-scoping-session-read -->
<a id='snippet-sample_tenancy-scoping-session-read'></a>
```cs
// When you query for data from the "tenant1" tenant,
// you only get data for that tenant
using (var query = store.QuerySession("tenant1"))
{
    (await query.Query<User>()
        .OrderBy(x => x.UserName)
        .Select(x => x.UserName)
        .ToListAsync())
        .ShouldHaveTheSameElementsAs("Bill", "Lindsey");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L78-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-scoping-session-read' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To write to a different tenant from the same session, use `session.ForTenant("tenant2").Store(doc)`. `IDocumentStore.BulkInsertAsync()` has an overload that takes a tenant id.
Code written against JasperFx's store-agnostic `IDocumentWriteOperations` can call its `ForTenant(tenantId)` on a Marten
session too, and gets the same tenant scope <Badge type="tip" text="10.7" />. Before, that call threw `NotSupportedException`
([#6367](https://github.com/JasperFx/marten/issues/6367)).

## Default Tenancy

With multi-tenancy enabled, Marten associates each record with a tenancy. If no explicit tenancy is specified, either via policies, mappings, scoped sessions or overloads, Marten will default to `StorageConstants.DefaultTenantId` with a constant value of `*DEFAULT*`.

The following sample demonstrates persisting documents as non-tenanted, under default tenant and other named tenants then querying them back in a session scoped to a specific named tenant and default tenant.

<!-- snippet: sample_tenancy-mixed-tenancy-non-tenancy-sample -->
<a id='snippet-sample_tenancy-mixed-tenancy-non-tenancy-sample'></a>
```cs
using var store = DocumentStore.For(opts =>
{
    opts.DatabaseSchemaName = "mixed_multi_tenants_conjoined";
    opts.Connection(ConnectionSource.ConnectionString);
    opts.Schema.For<Target>().MultiTenanted(); // tenanted
    opts.Schema.For<User>(); // non-tenanted
    opts.Schema.For<Issue>().MultiTenanted(); // tenanted
});

await store.Advanced.Clean.DeleteAllDocumentsAsync();

// Add documents to tenant Green
var greens = Target.GenerateRandomData(10).ToArray();
await store.BulkInsertAsync("Green", greens);

// Add documents to tenant Red
var reds = Target.GenerateRandomData(11).ToArray();
await store.BulkInsertAsync("Red", reds);

// Add non-tenanted documents
// User is non-tenanted in schema
var user1 = new User { UserName = "Frank" };
var user2 = new User { UserName = "Bill" };
await store.BulkInsertAsync(new[] { user1, user2 });

// Add documents to default tenant
// Note that schema for Issue is multi-tenanted hence documents will get added
// to default tenant if tenant is not passed in the bulk insert operation
var issue1 = new Issue { Title = "Test issue1" };
var issue2 = new Issue { Title = "Test issue2" };
await store.BulkInsertAsync(new[] { issue1, issue2 });

// Create a session with tenant Green
using (var session = store.QuerySession("Green"))
{
    // Query tenanted document as the tenant passed in session
    (await session.Query<Target>().CountAsync()).ShouldBe(10);

    // Query non-tenanted documents
    (await session.Query<User>().CountAsync()).ShouldBe(2);

    // Query documents in default tenant from a session using tenant Green
    (await session.Query<Issue>().CountAsync(x => x.TenantIsOneOf(StorageConstants.DefaultTenantId))).ShouldBe(2);

    // Query documents from tenant Red from a session using tenant Green
    (await session.Query<Target>().CountAsync(x => x.TenantIsOneOf("Red"))).ShouldBe(11);
}

// create a session without passing any tenant, session will use default tenant
using (var session = store.QuerySession())
{
    // Query non-tenanted documents
    (await session.Query<User>().CountAsync()).ShouldBe(2);

    // Query documents in default tenant
    // Note that session is using default tenant
    (await session.Query<Issue>().CountAsync()).ShouldBe(2);

    // Query documents on tenant Green
    (await session.Query<Target>().CountAsync(x => x.TenantIsOneOf("Green"))).ShouldBe(10);

    // Query documents on tenant Red
    (await session.Query<Target>().CountAsync(x => x.TenantIsOneOf("Red"))).ShouldBe(11);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/MultiTenancy/conjoined_multi_tenancy.cs#L249-L316' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-mixed-tenancy-non-tenancy-sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In some cases, You may want to disable using the default tenant for storing documents, set `StoreOptions.Advanced.DefaultTenantUsageEnabled` to `false`. With this option disabled, Tenant (non-default tenant) should be passed via method argument or `SessionOptions` when creating a session using document store. Marten will throw an exception `DefaultTenantUsageDisabledException` if a session is created using default tenant.

::: warning
`Marten.Exceptions.DefaultTenantUsageDisabledException` now derives from
`JasperFx.Events.DefaultTenantUsageDisabledException` rather than from `MartenException`, so code that
handles this refusal across Critter Stack stores can catch the one shared type. If you were relying on a
broad `catch (MartenException)` to handle it, catch the exception itself — or the JasperFx base — instead.
:::

## Querying Multi-Tenanted Documents {#querying-multi-tenanted-documents}

Inside the LINQ provider, when you open a session for a specific tenant like so:

<!-- snippet: sample_tenancy-scoping-session-read -->
<a id='snippet-sample_tenancy-scoping-session-read'></a>
```cs
// When you query for data from the "tenant1" tenant,
// you only get data for that tenant
using (var query = store.QuerySession("tenant1"))
{
    (await query.Query<User>()
        .OrderBy(x => x.UserName)
        .Select(x => x.UserName)
        .ToListAsync())
        .ShouldHaveTheSameElementsAs("Bill", "Lindsey");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L78-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-scoping-session-read' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Marten will automatically filter the LINQ query for the current tenant _if the current document type is tenanted_. However, if
you want to query across multiple tenants or across documents for any tenant, you're still in luck with the `TenantIsOneOf()` LINQ
filter:

<!-- snippet: sample_tenant_is_one_of -->
<a id='snippet-sample_tenant_is_one_of'></a>
```cs
// query data for a selected list of tenants
var actual = await query.Query<Target>().Where(x => x.TenantIsOneOf("Green", "Red") && x.Flag)
    .OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/MultiTenancy/conjoined_multi_tenancy.cs#L393-L399' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenant_is_one_of' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or the `AnyTenant()` filter:

<!-- snippet: sample_any_tenant -->
<a id='snippet-sample_any_tenant'></a>
```cs
// query data across all tenants
var actual =(await  query.Query<Target>().Where(x => x.AnyTenant() && x.Flag)
    .OrderBy(x => x.Id).Select(x => x.Id).ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/MultiTenancy/conjoined_multi_tenancy.cs#L338-L344' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_any_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Configuring Tenancy

The two values of the `TenancyStyle` enum that Marten uses for logical (single-database) tenancy are:

- `Single`, no multi-tenancy
- `Conjoined`, multi-tenancy through tenant id

Multi-tenancy through separate databases is implemented via separate tenancy strategies (not a `TenancyStyle` enum value).

Tenancy can be configured at the store level, applying to all documents or, at the most fine-grained level, on individual documents.

### Tenancy Through Policies

Tenancy can be configured through Document Policies, accessible via `StoreOptions.Policies`. The following sample demonstrates setting the default tenancy to `TenancyStyle.Conjoined` for all documents.

<!-- snippet: sample_tenancy-configure-through-policy -->
<a id='snippet-sample_tenancy-configure-through-policy'></a>
```cs
storeOptions.Policies.AllDocumentsAreMultiTenanted();
// Shorthand for
// storeOptions.Policies.ForAllDocuments(_ => _.TenancyStyle = TenancyStyle.Conjoined);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiTenancy.cs#L47-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-configure-through-policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Tenancy At Document Level & Policy Overrides

Tenancy can be configured at a document level through document mappings. This also enables overriding store-level configurations applied through Document Policies. The following sample demonstrates setting, through `StoreOptions` the tenancy for `Target` to `TenancyStyle.Conjoined`, making it deviate from the configured default policy of `TenancyStyle.Single`.

<!-- snippet: sample_tenancy-configure-override -->
<a id='snippet-sample_tenancy-configure-override'></a>
```cs
storeOptions.Policies.ForAllDocuments(x => x.TenancyStyle = TenancyStyle.Single);
storeOptions.Schema.For<Target>().MultiTenanted();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Configuration/document_policies.cs#L54-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-configure-override' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also do it the other way round, having the default set to `TenancyStyle.Conjoined` and overriding it to `TenancyStyle.Single` for `Target`.

<!-- snippet: sample_tenancy-configure-override-with-single-tenancy -->
<a id='snippet-sample_tenancy-configure-override-with-single-tenancy'></a>
```cs
storeOptions.Policies.ForAllDocuments(x => x.TenancyStyle = TenancyStyle.Conjoined);
storeOptions.Schema.For<Target>().SingleTenanted();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Configuration/document_policies.cs#L71-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-configure-override-with-single-tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Make all documents start their index by tenant_id

When using conjoined multi tenancy it is often beneficial to have database indexes start with tenant_id. Even when a tenant is specified on the session and PostgreSQL can already restrict queries to the relevant table partition, this does not always fully isolate a single tenant. With hash partitioning, multiple tenants can end up in the same partition, so indexes that do not start with tenant_id may still scan entries belonging to other tenants. By consistently prefixing tenant_id on all indexes, either globally through policies or per document type, Marten allows PostgreSQL to efficiently filter within a partition as well, improving index selectivity and reducing unnecessary index scans in databases with many tenants.

This is opt in. With it on, a conjoined document's computed indexes start with `tenant_id`, and a unique index scoped
per tenant leads with `tenant_id` instead of ending with it. A unique index scoped `TenancyScope.Global` never gets
`tenant_id`, so it stays unique across tenants.

::: tip When to turn it on
Turn it on for a large conjoined table that's queried tenant by tenant, especially with many tenants. What it costs:
turning it on rebuilds every computed index on the table, which blocks writes while each one builds, so run that
migration in a maintenance window. A query across tenants (`AnyTenant()`, or reporting reads without a tenant) can no
longer seek on those indexes, because their first column is unconstrained. That's why it isn't the default
([#6144](https://github.com/JasperFx/marten/issues/6144)).
:::

These are the settings:

<!-- snippet: sample_tenancy-start_indexes_by_tenant_id -->
<a id='snippet-sample_tenancy-start_indexes_by_tenant_id'></a>
```cs
_.Policies.ForAllDocuments(x =>
{
    x.StartIndexesByTenantId = true;
});
_.Schema.For<User>()
    .StartIndexesByTenantId()
    .Index(x => x.UserName);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/computed_tenancy_indexes.cs#L30-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenancy-start_indexes_by_tenant_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Deleting Data For a Single Tenant

::: warning
This is permanent, and may not be the fastest operation in bigger databases. You may want to do this in off peak hours.
:::

::: info
This API is probably mostly useful for the case of using "Conjoined" tenancy. In the case of doing multi-tenancy through
a separate database for each tenant, just remove that database.
:::

If you need to delete all the data for a single named tenant, you can do that in one step with this API:

<!-- snippet: sample_delete_all_data_by_tenant -->
<a id='snippet-sample_delete_all_data_by_tenant'></a>
```cs
public static async Task delete_all_tenant_data(IDocumentStore store, CancellationToken token)
{
    await store.Advanced.DeleteAllTenantDataAsync("AAA", token);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/MultiTenancy/conjoined_multi_tenancy.cs#L27-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_delete_all_data_by_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This API will:

- Delete all event and event stream data for the named tenant
- Delete tenant specific data out of any document table that is configured for `Conjoined` multi-tenancy for that named tenant

This API is able to differentiate between documents that are configured for tenancy and document types that are global.

## Implementation Details

Within one database, Marten has two tenancy styles: single and conjoined. Database-per-tenant tenancy is configured separately; see [Multi-Tenancy with Database per Tenant](/multi-tenancy/database-per-tenant).

### Conjoined Tenancy

The conjoined (`TenancyStyle.Conjoined`) multi-tenancy in Marten is implemented by associating each record with a tenant identifier. Marten filters by that identifier in the SQL it generates. Data isolation is not enforced by the database itself unless you turn on [Row Level Security](/multi-tenancy/row-level-security#row-level-security).

#### Effects On Schema

Once enabled, `TenancyStyle.Conjoined` introduces a `tenant_id` column to Marten tables. This column, of type `varchar` with the default value of `*DEFAULT*` (default tenancy), holds the tenant identifier associated with the record. The column leads the primary key by default, so it needs no index of its own. Marten only adds a separate index on it when the primary key ordering is `PrimaryKeyTenancyOrdering.Id_Then_TenantId`.

A unique index may optionally be scoped per tenant (see [unique indexes](/documents/indexing/unique)).
