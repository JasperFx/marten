using System.Linq;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// marten#6006: an inline projection has no shard to start. Its definition is compared the first time a session of
/// the store saves events to a database, once per database in the life of the store.
/// </summary>
public class inline_projection_definitions: DefinitionTestContext
{
    private readonly RecordingLogger theLogger = new();

    private static System.Action<StoreOptions> inlineNode<T>(ProjectionDefinitionTracking? tracking,
        RecordingLogger logger) where T : Marten.Events.Aggregation.SingleStreamProjection<DefTrip, System.Guid>, new()
        => Node<T>(tracking, logger, ProjectionLifecycle.Inline);

    [Fact]
    public async Task the_first_save_records_the_definition_and_later_saves_ask_nothing()
    {
        var store = StoreOptions(inlineNode<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger));

        // Nothing is compared until events are saved
        (await StateAsync(store)).ShouldBeNull();

        await AppendTripAsync(store, new DefTripStarted("one"));

        var state = await StateAsync(store);
        state.ShouldNotBeNull();
        state.IsMixed.ShouldBeFalse();
        state.Stored.Current.Components[DefinitionKeys.Lifecycle].ShouldBe(nameof(ProjectionLifecycle.Inline));

        await AppendTripAsync(store, new DefTripStarted("two"));
        await AppendTripAsync(store, new DefTripStarted("three"));

        DefinitionEntries(theLogger).Count.ShouldBe(1);
        (await StateAsync(store))!.ChangedAt.ShouldBe(state.ChangedAt);
    }

    [Fact]
    public async Task an_inline_projection_is_not_compared_when_the_store_does_not_opt_in()
    {
        var store = StoreOptions(inlineNode<DefTripProjectionA>(null, theLogger));

        await AppendTripAsync(store, new DefTripStarted("one"));

        store.DefinitionTrackerWasBuilt.ShouldBeFalse();
        (await store.Storage.Database.SchemaTables()).Select(x => x.Name)
            .ShouldNotContain("mt_projection_definitions");
        DefinitionEntries(theLogger).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_changed_inline_projection_is_reported_once_and_stays_mixed()
    {
        var old = StoreOptions(inlineNode<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, new RecordingLogger()));
        await AppendTripAsync(old, new DefTripStarted("one"), new DefTripEnded());

        var changed = SeparateStore(inlineNode<DefTripProjectionB>(ProjectionDefinitionTracking.Warn, theLogger));
        await AppendTripAsync(changed, new DefTripStarted("two"));
        await AppendTripAsync(changed, new DefTripStarted("three"));

        (await StateAsync(changed))!.IsMixed.ShouldBeTrue();

        var warning = DefinitionEntries(theLogger, LogLevel.Warning).Single();
        warning.Message.ShouldContain("changed without a version bump");
        warning.Message.ShouldContain("Re-fold");
    }

    [Fact]
    public async Task throw_mode_refuses_the_save_until_the_change_is_accepted()
    {
        var old = StoreOptions(inlineNode<DefTripProjectionA>(ProjectionDefinitionTracking.Throw, new RecordingLogger()));
        await AppendTripAsync(old, new DefTripStarted("one"), new DefTripEnded());

        var changed = SeparateStore(inlineNode<DefTripProjectionB>(ProjectionDefinitionTracking.Throw, theLogger));

        var refusal = await Should.ThrowAsync<ProjectionDefinitionChangedException>(() =>
            AppendTripAsync(changed, new DefTripStarted("two")));
        refusal.ProjectionName.ShouldBe(Projection);
        refusal.Message.ShouldContain("Re-fold");
        refusal.Message.ShouldContain($"projections definitions --accept {Projection}");

        // And again: the documents must not become a mix by waiting
        await Should.ThrowAsync<ProjectionDefinitionChangedException>(() =>
            AppendTripAsync(changed, new DefTripStarted("two")));

        // Nothing of the refused saves was stored
        await using (var query = changed.QuerySession())
        {
            (await query.Query<DefTrip>().CountAsync(Token)).ShouldBe(1);
            (await query.Events.QueryAllRawEvents().CountAsync(Token)).ShouldBe(2);
        }

        (await changed.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(1);

        // No restart needed
        var stream = await AppendTripAsync(changed, new DefTripStarted("two"), new DefTripEnded());
        await using (var query = changed.QuerySession())
        {
            (await query.LoadAsync<DefTrip>(stream, Token))!.Ended.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task rebuilding_an_inline_projection_clears_the_mixed_state()
    {
        var old = StoreOptions(inlineNode<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, new RecordingLogger()));
        var stream = await AppendTripAsync(old, new DefTripStarted("one"), new DefTripEnded());

        var changed = SeparateStore(inlineNode<DefTripProjectionB>(ProjectionDefinitionTracking.Warn, theLogger));
        await AppendTripAsync(changed, new DefTripStarted("two"));
        (await StateAsync(changed))!.IsMixed.ShouldBeTrue();

        using (var daemon = await changed.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(Projection, Token);
        }

        (await StateAsync(changed))!.IsMixed.ShouldBeFalse();

        await using var query = changed.QuerySession();
        (await query.LoadAsync<DefTrip>(stream, Token))!.Ended.ShouldBeTrue();
    }
}
