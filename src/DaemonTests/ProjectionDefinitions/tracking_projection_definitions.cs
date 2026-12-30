using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx;
using JasperFx.CommandLine;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events.Projections;
using Marten.Storage;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// marten#6006: a store that tracks projection definitions (<c>opts.Projections.TrackDefinitions()</c>) records
/// each projection's definition when a shard starts, notices a change without a version bump, and keeps the
/// "mixed" state until the projection is rebuilt or the change is accepted. A store that does not opt in does
/// none of it.
/// </summary>
public class tracking_projection_definitions: DefinitionTestContext
{
    private readonly RecordingLogger theLogger = new();

    [Fact]
    public async Task a_store_that_does_not_opt_in_gets_no_table_no_query_and_no_log_line()
    {
        var store = StoreOptions(Node<DefTripProjectionA>(null, theLogger));
        await AppendTripAsync(store, new DefTripStarted("one"), new DefTripMoved(5));

        await RunNodeAsync(store);

        var tables = await store.Storage.Database.SchemaTables();
        tables.Select(x => x.Name).ShouldNotContain("mt_projection_definitions");

        // The tracker is what runs every query of this feature, and it was never built
        store.DefinitionTrackerWasBuilt.ShouldBeFalse();

        DefinitionEntries(theLogger).ShouldBeEmpty();
        (await store.Advanced.FetchProjectionDefinitionsAsync(Token)).ShouldBeEmpty();

        // There is nothing to accept, and it says so instead of doing nothing
        await Should.ThrowAsync<NotSupportedException>(() =>
            store.Advanced.AcceptProjectionDefinitionAsync(Projection, Token));
        Should.Throw<NotSupportedException>(() =>
        {
            _ = ((IEventStore)store).AcceptProjectionDefinitionAsync(Projection, null, Token);
        });

        store.DefinitionTrackerWasBuilt.ShouldBeFalse();
    }

    [Fact]
    public async Task the_table_appears_when_a_store_opts_in_later_and_neither_store_sees_drift()
    {
        var before = StoreOptions(Node<DefTripProjectionA>(null, theLogger));
        await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await before.Storage.Database.SchemaTables()).Select(x => x.Name)
            .ShouldNotContain("mt_projection_definitions");

        var tracking = SeparateStore(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger));
        await tracking.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await tracking.Storage.Database.SchemaTables()).Select(x => x.Name)
            .ShouldContain("mt_projection_definitions");

        // A table that re-introspects differently from how it is declared is a migration on every start
        await tracking.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        // The store that never opted in does not know the table, and leaves it alone
        await before.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await tracking.Storage.Database.SchemaTables()).Select(x => x.Name)
            .ShouldContain("mt_projection_definitions");
    }

    [Fact]
    public async Task the_first_start_records_the_definition_as_clean()
    {
        var store = StoreOptions(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger));
        await AppendTripAsync(store, new DefTripStarted("one"));

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(1u);
        state.IsMixed.ShouldBeFalse();
        state.Change.ShouldBeNull();
        state.Stored.Current.ShouldBe(RunningDefinition(store));
        state.Stored.History.ShouldBeEmpty();
        state.RegisteredBy.ShouldStartWith("DaemonTests");

        DefinitionEntries(theLogger, LogLevel.Information).Count.ShouldBe(1);
        DefinitionEntries(theLogger, LogLevel.Warning).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_source_generator_hashed_the_projection_in_this_assembly()
    {
        // The code half of a definition exists only when the generator saw the class at compile time
        var store = StoreOptions(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger));

        var definition = RunningDefinition(store);
        definition.Code.ShouldBe(ProjectionCodeVisibility.Visible);
        definition.Components.Keys.Count(DefinitionKeys.IsCode).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task an_unchanged_definition_writes_nothing_and_logs_nothing()
    {
        var first = StoreOptions(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger));
        await AppendTripAsync(first, new DefTripStarted("one"));
        await RunNodeAsync(first);
        var before = await StateAsync(first);

        var restartLogger = new RecordingLogger();
        var restarted = SeparateStore(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, restartLogger));
        await RunNodeAsync(restarted);

        var after = await StateAsync(restarted);
        after.ShouldNotBeNull();
        after.ChangedAt.ShouldBe(before!.ChangedAt);
        after.CleanAt.ShouldBe(before.CleanAt);
        after.IsMixed.ShouldBeFalse();

        DefinitionEntries(restartLogger).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_changed_definition_stays_mixed_across_restarts_and_is_reported_at_every_start()
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);

        var changed = await StateAsync(theStore);
        changed.ShouldNotBeNull();
        changed.IsMixed.ShouldBeTrue();
        changed.Stored.History.Count.ShouldBe(1);
        changed.Change!.AddedEventTypes.ShouldContain(DefinitionTypeNames.For(typeof(DefTripEnded)));

        // The first start of the new build says what changed, what it needs, and how to clear it
        var warning = DefinitionEntries(theLogger, LogLevel.Warning).Single();
        warning.Message.ShouldContain("changed without a version bump");
        warning.Message.ShouldContain("Re-fold");
        warning.Message.ShouldContain(DefinitionTypeNames.For(typeof(DefTripEnded)));
        warning.Message.ShouldContain("AcceptProjectionDefinitionAsync");

        // A restart of the same build: nothing new happened, and it is said again
        var restartLogger = new RecordingLogger();
        var restarted = SeparateStore(Node<DefTripProjectionB>(ProjectionDefinitionTracking.Warn, restartLogger));
        await RunNodeAsync(restarted);

        var still = await StateAsync(restarted);
        still!.IsMixed.ShouldBeTrue();
        still.ChangedAt.ShouldBe(changed.ChangedAt);
        still.Stored.History.Count.ShouldBe(1);

        DefinitionEntries(restartLogger, LogLevel.Warning).Single().Message.ShouldContain("still a mix of two definitions");
    }

    [Fact]
    public async Task record_mode_stores_the_change_and_logs_it_at_information_level()
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Record);

        (await StateAsync(theStore))!.IsMixed.ShouldBeTrue();

        DefinitionEntries(theLogger, LogLevel.Warning).ShouldBeEmpty();
        DefinitionEntries(theLogger, LogLevel.Information)
            .ShouldContain(x => x.Message.Contains("changed without a version bump"));
    }

    [Fact]
    public async Task a_finished_rebuild_clears_the_mixed_state()
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);
        (await StateAsync(theStore))!.IsMixed.ShouldBeTrue();

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(Projection, Token);
        }

        var rebuilt = await StateAsync(theStore);
        rebuilt!.IsMixed.ShouldBeFalse();
        rebuilt.Stored.Clean.ShouldBe(RunningDefinition(theStore));

        // The earlier definition is still in the history, so a node that runs it is told apart
        rebuilt.Stored.History.Count.ShouldBe(1);

        // And the next start has nothing to say
        var restartLogger = new RecordingLogger();
        await RunNodeAsync(SeparateStore(Node<DefTripProjectionB>(ProjectionDefinitionTracking.Warn, restartLogger)));
        DefinitionEntries(restartLogger).ShouldBeEmpty();
    }

    [Fact]
    public async Task accepting_the_change_clears_the_mixed_state_without_a_rebuild()
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);

        (await theStore.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(1);

        var accepted = await StateAsync(theStore);
        accepted!.IsMixed.ShouldBeFalse();
        accepted.Stored.Clean.ShouldBe(RunningDefinition(theStore));

        // Nothing left to accept
        (await theStore.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(0);

        var restartLogger = new RecordingLogger();
        await RunNodeAsync(SeparateStore(Node<DefTripProjectionB>(ProjectionDefinitionTracking.Warn, restartLogger)));
        DefinitionEntries(restartLogger).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_change_can_be_accepted_before_any_node_runs_the_new_build()
    {
        var old = StoreOptions(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Throw, new RecordingLogger()));
        await AppendTripAsync(old, new DefTripStarted("one"), new DefTripEnded());
        await RunNodeAsync(old);

        // A step of the deployment, with the new build and before its nodes start
        var changed = SeparateStore(Node<DefTripProjectionB>(ProjectionDefinitionTracking.Throw, theLogger));
        (await changed.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(1);

        var state = await StateAsync(changed);
        state!.IsMixed.ShouldBeFalse();
        state.Stored.Clean.ShouldBe(RunningDefinition(changed));
        state.Stored.History.Count.ShouldBe(1);

        // So the new build starts, under Throw, with nothing to report
        await RunNodeAsync(changed);
        DefinitionEntries(theLogger, LogLevel.Warning).ShouldBeEmpty();
    }

    // The second one is from before the name of the projection became an argument of every action, and scripts have it
    [Theory]
    [InlineData("fingerprint", Projection, "--accept", "--yes")]
    [InlineData("fingerprint", "--accept", Projection, "--yes")]
    public async Task the_fingerprint_command_accepts_a_change_in_the_database(params string[] arguments)
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);
        (await StateAsync(theStore))!.IsMixed.ShouldBeTrue();

        var view = new AcceptingView();
        var input = (ProjectionInput)new ProjectionsCommand().Usages.BuildInput(
            new Queue<string>(arguments.Select(x => x.ToLowerInvariant())), new ActivatorCommandCreator());

        // As the command does before it calls the controller
        input.ProjectionName.ShouldBe(Projection, StringCompareShould.IgnoreCase);
        input.ProjectionFlag = input.ProjectionName;

        (await new ProjectionFingerprintController([theStore], view).ExecuteAsync(input, Token))
            .ShouldBeTrue(string.Join("\n", view.Errors));

        (await StateAsync(theStore))!.IsMixed.ShouldBeFalse();
    }

    [Fact]
    public async Task the_fingerprint_command_refuses_to_accept_on_a_store_that_does_not_track_definitions()
    {
        var store = StoreOptions(Node<DefTripProjectionA>(null, theLogger));

        var view = new AcceptingView();
        var input = new ProjectionInput
        {
            Action = ProjectionAction.fingerprint, ProjectionFlag = Projection, AcceptFlag = true, YesFlag = true
        };

        (await new ProjectionFingerprintController([store], view).ExecuteAsync(input, Token)).ShouldBeFalse();
        view.Errors.Single().ShouldContain("does not track projection definitions");
    }

    private sealed class AcceptingView: IProjectionFingerprintView
    {
        public List<string> Errors { get; } = new();

        public void WriteDefinitions(ProjectionDefinitionLock definitions)
        {
        }

        public void WriteCheck(ProjectionDefinitionCheck check, bool failed)
        {
        }

        public void WriteMessage(string message)
        {
        }

        public void WriteError(string message) => Errors.Add(message);

        public bool Confirm(string question) => true;
    }

    [Fact]
    public async Task throw_mode_refuses_to_start_the_shard_until_the_change_is_accepted()
    {
        var old = StoreOptions(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Throw, theLogger));
        var stream = await AppendTripAsync(old, new DefTripStarted("one"), new DefTripMoved(3), new DefTripEnded());
        await RunNodeAsync(old);

        theStore = SeparateStore(Node<DefTripProjectionB>(ProjectionDefinitionTracking.Throw, theLogger));
        var shard = theStore.Options.Projections.AllShards().Single(x => x.Name.Name == Projection).Name;

        using var daemon = await theStore.BuildProjectionDaemonAsync();

        // A refusal of its own kind, not a fault
        var thrown = await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shard, Token));
        thrown.Reason.ShouldBe(ShardStartFailureReason.DefinitionChanged);

        var refusal = thrown.InnerException.ShouldBeOfType<ProjectionDefinitionChangedException>();
        refusal.ProjectionName.ShouldBe(Projection);
        refusal.Shard.ShouldBe(shard);
        refusal.Message.ShouldContain("Re-fold");
        refusal.Message.ShouldContain(DefinitionTypeNames.For(typeof(DefTripEnded)));
        refusal.Message.ShouldContain(theStore.Tenancy.Default.Database.Identifier);
        refusal.Message.ShouldContain("AcceptProjectionDefinitionAsync");
        refusal.Message.ShouldContain($"projections fingerprint --accept {Projection}");
        refusal.Message.ShouldContain("projections rebuild");

        daemon.CurrentAgents().ShouldBeEmpty();

        // Refused again, for as long as nothing clears it, by the shard's identity as well
        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shard, Token)))
            .Reason.ShouldBe(ShardStartFailureReason.DefinitionChanged);
        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shard.Identity, Token)))
            .Reason.ShouldBe(ShardStartFailureReason.DefinitionChanged);

        // The new build never ran, so the document is as the old build left it
        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<DefTrip>(stream, Token))!.Ended.ShouldBeFalse();
        }

        (await theStore.Advanced.AcceptProjectionDefinitionAsync(Projection, Token)).ShouldBe(1);

        await daemon.StartAgentAsync(shard, Token);
        daemon.CurrentAgents().Count.ShouldBe(1);
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task an_old_node_whose_definition_was_superseded_logs_it_and_still_starts()
    {
        // Two nodes with different builds of the projection over one database
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);
        var afterNewNode = await StateAsync(theStore);

        // The old node takes the shard back
        var oldLogger = new RecordingLogger();
        var oldNode = SeparateStore(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, oldLogger));
        var stream = await AppendTripAsync(oldNode, new DefTripStarted("two"), new DefTripMoved(7));
        await RunNodeAsync(oldNode);

        // It ran
        await using (var query = oldNode.QuerySession())
        {
            (await query.LoadAsync<DefTrip>(stream, Token))!.Miles.ShouldBe(7);
        }

        DefinitionEntries(oldLogger, LogLevel.Warning).Single().Message.ShouldContain("replaced by a later one");

        // And wrote nothing: what the newer node stored stands
        var afterOldNode = await StateAsync(oldNode);
        afterOldNode!.Stored.Current.ShouldBe(afterNewNode!.Stored.Current);
        afterOldNode.ChangedAt.ShouldBe(afterNewNode.ChangedAt);
        afterOldNode.Stored.History.Count.ShouldBe(1);
    }

    [Fact]
    public async Task under_throw_a_superseded_node_still_starts()
    {
        await aChangedDefinition(ProjectionDefinitionTracking.Warn);

        var oldLogger = new RecordingLogger();
        var oldNode = SeparateStore(Node<DefTripProjectionA>(ProjectionDefinitionTracking.Throw, oldLogger));

        // Decision for the first slice: detect and log, never refuse
        await RunNodeAsync(oldNode);

        DefinitionEntries(oldLogger, LogLevel.Warning).Single().Message.ShouldContain("replaced by a later one");
    }

    [Fact]
    public async Task conjoined_tenancy_keeps_one_row_for_the_projection_and_not_one_per_tenant()
    {
        var store = StoreOptions(opts =>
        {
            Node<DefTripProjectionA>(ProjectionDefinitionTracking.Warn, theLogger)(opts);
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
        });

        foreach (var tenant in new[] { "red", "green", "blue" })
        {
            await using var session = store.LightweightSession(tenant);
            session.Events.StartStream<DefTrip>(Guid.NewGuid(), new DefTripStarted(tenant));
            await session.SaveChangesAsync(Token);
        }

        await RunNodeAsync(store);

        (await store.Advanced.FetchProjectionDefinitionsAsync(Token)).Count(x => x.Name == Projection).ShouldBe(1);
    }

    [Fact]
    public async Task a_database_that_was_not_migrated_keeps_starting_its_shards()
    {
        var before = StoreOptions(Node<DefTripProjectionA>(null, theLogger));
        await before.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        var stream = await AppendTripAsync(before, new DefTripStarted("one"), new DefTripMoved(4));

        // Tracking turned on, and the schema is somebody else's to migrate
        var tracking = SeparateStore(opts =>
        {
            Node<DefTripProjectionA>(ProjectionDefinitionTracking.Throw, theLogger)(opts);
            opts.AutoCreateSchemaObjects = AutoCreate.None;
        });

        await RunNodeAsync(tracking);

        await using (var query = tracking.QuerySession())
        {
            (await query.LoadAsync<DefTrip>(stream, Token))!.Miles.ShouldBe(4);
        }

        theLogger.Warnings.Count(x => x.Message.Contains("mt_projection_definitions")).ShouldBe(1);
        (await tracking.Advanced.FetchProjectionDefinitionsAsync(Token)).ShouldBeEmpty();
    }

    // The old build ran over a stream that holds an event the new build handles and the old one did not, then the
    // new build started. theStore is the new build's node.
    private async Task aChangedDefinition(ProjectionDefinitionTracking tracking)
    {
        var old = StoreOptions(Node<DefTripProjectionA>(tracking, new RecordingLogger()));
        await AppendTripAsync(old, new DefTripStarted("one"), new DefTripMoved(3), new DefTripEnded());
        await RunNodeAsync(old);

        theStore = SeparateStore(Node<DefTripProjectionB>(tracking, theLogger));
        await RunNodeAsync(theStore);
    }
}
