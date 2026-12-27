using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6459. Two stores on one schema with different <c>Events.MetadataConfig</c> flags build different
///     <c>mt_quick_append_events</c> functions, so each store's migration replaces the other's and the replaced store
///     fails its next append with 42883. Stores that share a schema must agree on the settings the function is built
///     from: a store that would build a different function from another live store on the same schema is warned about
///     when it is built, and an append that finds the function in another form fails with a message that says why.
/// </summary>
public partial class event_schema_regressions
{
    private static void allMetadata(StoreOptions opts)
    {
        opts.Events.AddEventType<AEvent>();
        opts.Events.MetadataConfig.CorrelationIdEnabled = true;
        opts.Events.MetadataConfig.CausationIdEnabled = true;
        opts.Events.MetadataConfig.HeadersEnabled = true;
        opts.Events.MetadataConfig.UserNameEnabled = true;
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6459_two_stores_with_different_metadata_flags.a_second_store_on_the_schema_with_other_metadata_flags_is_warned_about")]
    public void a_second_store_on_the_schema_with_other_metadata_flags_is_warned_about()
    {
        StoreOptions(allMetadata);

        var logger = new RecordingLogger6459();
        SeparateStore(opts =>
        {
            opts.Events.AddEventType<AEvent>();
            opts.Logger(new DefaultMartenLogger(logger));
        });

        var warning = logger.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("mt_quick_append_events");
        warning.ShouldContain(SchemaName);
        warning.ShouldContain("MetadataConfig");
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6459_two_stores_with_different_metadata_flags.a_second_store_on_the_schema_with_another_append_mode_is_warned_about")]
    public void a_second_store_on_the_schema_with_another_append_mode_is_warned_about()
    {
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<AEvent>();
            opts.Events.AppendMode = EventAppendMode.Quick;
        });

        var logger = new RecordingLogger6459();
        SeparateStore(opts =>
        {
            opts.Events.AddEventType<AEvent>();
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            opts.Logger(new DefaultMartenLogger(logger));
        });

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("AppendMode = QuickWithServerTimestamps");
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6459_two_stores_with_different_metadata_flags.stores_with_the_same_settings_share_a_schema")]
    public async Task stores_with_the_same_settings_share_a_schema()
    {
        StoreOptions(allMetadata);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var logger = new RecordingLogger6459();
        var other = SeparateStore(opts =>
        {
            allMetadata(opts);
            opts.Logger(new DefaultMartenLogger(logger));
        });
        logger.Warnings.ShouldBeEmpty();
        await other.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await other.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6459_two_stores_with_different_metadata_flags.an_append_that_finds_the_function_in_another_form_says_why")]
    public async Task an_append_that_finds_the_function_in_another_form_says_why()
    {
        // The first store builds the function with every metadata parameter, as a deployment would
        StoreOptions(allMetadata);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        theStore.Dispose();

        // Another process with other flags replaces it
        var other = SeparateStore(opts => opts.Events.AddEventType<AEvent>());
        await other.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        other.Dispose();

        var production = SeparateStore(opts =>
        {
            allMetadata(opts);
            opts.AutoCreateSchemaObjects = AutoCreate.None;
        });

        await using var session = production.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new AEvent());

        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        ex.Message.ShouldContain("mt_quick_append_events");
        ex.Message.ShouldContain("MetadataConfig");
    }

    private class RecordingLogger6459: ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public string[] Warnings => _warnings.ToArray();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) _warnings.Enqueue(formatter(state, exception));
        }
    }
}
