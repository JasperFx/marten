using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6459. Two stores on one schema with different <c>Events.MetadataConfig</c> flags build different
///     <c>mt_quick_append_events</c> functions, so each store's migration replaces the other's and the replaced store
///     no longer matches (and fails its next append with 42883). The #5765 two-store test passes only because neither
///     store registers an event type, so its last assert never looks at the event store.
/// </summary>
public partial class event_schema_regressions
{
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6459_two_stores_with_different_metadata_flags.a_flags_off_store_does_not_replace_the_append_function_of_a_flags_on_store",
        Skip = "Needs design: #6459")]
    public async Task a_flags_off_store_does_not_replace_the_append_function_of_a_flags_on_store()
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<AEvent>();
            opts.Events.MetadataConfig.CorrelationIdEnabled = true;
            opts.Events.MetadataConfig.CausationIdEnabled = true;
            opts.Events.MetadataConfig.HeadersEnabled = true;
            opts.Events.MetadataConfig.UserNameEnabled = true;
        });
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var off = SeparateStore(opts => opts.Events.AddEventType<AEvent>());

        await off.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent));
        await off.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await off.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        // the original store still matches, now that it has an event type and its assert covers the event store
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
