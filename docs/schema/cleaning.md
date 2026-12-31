# Cleaning up database

For the purpose of automated testing where you need to carefully control the state of the database, Marten supplies few helper functions.

## Tearing Down Document Storage

Marten supplies the `IDocumentCleaner` service to quickly remove persisted document state or even to completely tear down the entire document storage.

This service is exposed as the `IDocumentStore.Advanced.Clean` property. You can see the usages of the document cleaner below:

<!-- snippet: sample_clean_out_documents -->
<a id='snippet-sample_clean_out_documents'></a>
```cs
public async Task clean_out_documents(IDocumentStore store)
{
    // Completely remove all the database schema objects related
    // to the User document type
    await store.Advanced.Clean.CompletelyRemoveAsync(typeof(User));

    // Tear down and remove all Marten related database schema objects
    await store.Advanced.Clean.CompletelyRemoveAllAsync();

    // Deletes all the documents stored in a Marten database
    await store.Advanced.Clean.DeleteAllDocumentsAsync();

    // Deletes all the event data stored in a Marten database
    await store.Advanced.Clean.DeleteAllEventDataAsync();

    // Deletes all of the persisted User documents
    await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(User));

    // For cases where you may want to keep some document types,
    // but eliminate everything else. This is here specifically to support
    // automated testing scenarios where you have some static data that can
    // be safely reused across tests
    await store.Advanced.Clean.DeleteDocumentsExceptAsync(typeof(Company), typeof(User));
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/DocumentCleanerExamples.cs#L13-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_clean_out_documents' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`DeleteAllDocumentsAsync()` deletes data, not configuration. It leaves alone the tenants registered with
`AddMartenManagedTenantsAsync()` (the `mt_tenant_partitions` table) and the projection start floors and event range
marks, so a store with Marten-managed tenant partitions keeps working for those tenants after a clean. <Badge type="tip" text="10.6" />
To unregister a tenant, use `RemoveMartenManagedTenantsAsync()`. `CompletelyRemoveAllAsync()` drops all of those
tables along with everything else.

`DeleteAllEventDataAsync()` leaves documents in place, including the snapshots of aggregates projected with
`ProjectionLifecycle.Async`. Fetching one of those aggregates afterwards throws `SnapshotWithoutStreamException`,
so delete its documents too, for example with `DeleteDocumentsByTypeAsync()`.

It also deletes the [slice indexes](/events/projections/rebuilding-by-identity#from-a-slice-index) of projections and,
since Marten 10.8, the marks that say where each one starts. The marks of a stored-event rewrite or a projection
backfill stay.

`DeleteAllTenantDataAsync(tenantId)` does the same for one tenant under conjoined tenancy <Badge type="tip" text="10.8" />:
with the tenant's events and streams it deletes the tenant's slice index rows and marks, its parked identities and its
rebuilds by identity, and leaves those of every other tenant alone. The tenant's marks of a rewrite or a backfill stay.

You can also tear down all Data from the `IHost` instance using the `IHost.CleanAllMartenDataAsync()` method.

<!-- snippet: sample_clean_out_documents_ihost -->
<a id='snippet-sample_clean_out_documents_ihost'></a>
```cs
public async Task clean_out_documents(IHost host)
{
    // Clean off all Marten data in the default DocumentStore for this host
    await host.CleanAllMartenDataAsync();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/DocumentCleanerExamples.cs#L42-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_clean_out_documents_ihost' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you're working with [multiple Marten databases](/configuration/hostbuilder#ancillary-marten-stores), you can use `IHost.CleanAllMartenDataAsync<TStore>()` to clean out all data in a specific database:

<!-- snippet: sample_clean_out_documents_ihost_specific_database -->
<a id='snippet-sample_clean_out_documents_ihost_specific_database'></a>
```cs
public async Task clean_out_database_documents(IHost host)
{
    // Clean off all Marten data in the IInvoicing DocumentStore for this host
    await host.CleanAllMartenDataAsync<IInvoicingStore>();
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/DocumentCleanerExamples.cs#L50-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_clean_out_documents_ihost_specific_database' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Reset all data

Use `IDocumentStore.Advanced.ResetAllData()` to delete all current document and event data, and then (re)apply the configured initial data.

<!-- snippet: sample_reset_all_data -->
<a id='snippet-sample_reset_all_data'></a>
```cs
theStore.Advanced.InitialDataCollection.Add(new Users());

await theStore.Advanced.ResetAllData();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/SessionMechanics/reset_all_data_usage.cs#L33-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reset_all_data' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Use `IHost.ResetAllMartenDataAsync()` to delete all current document and event data, restart the AsyncDaemon if it us running, and then (re)apply the configured initial data from the `IHost` instance.

<!-- snippet: sample_reset_all_data_ihost -->
<a id='snippet-sample_reset_all_data_ihost'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(
        services =>
        {
            services.AddMarten(
                    opts =>
                    {
                        opts.Connection(ConnectionSource.ConnectionString);
                    }
                )
                .InitializeWith(new Users());
        }
    )
    .StartAsync();

await host.ResetAllMartenDataAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/StressTests/reset_all_data_usage_ihost.cs#L27-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reset_all_data_ihost' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you're working with [multiple Marten databases](/configuration/hostbuilder#ancillary-marten-stores), you can use `IHost.ResetAllMartenDataAsync<TStore>()` to reset all data in a specific database:

<!-- snippet: sample_reset_all_data_ihost_specific_database -->
<a id='snippet-sample_reset_all_data_ihost_specific_database'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureServices(
        services =>
        {
            services.AddMartenStore<IInvoicingStore>(
                    opts =>
                    {
                        opts.Connection(ConnectionSource.ConnectionString);
                    }
                )
                .InitializeWith(new Users());
        }
    )
    .StartAsync();

await host.ResetAllMartenDataAsync<IInvoicingStore>();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/StressTests/reset_all_data_usage_ihost.cs#L52-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reset_all_data_ihost_specific_database' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
