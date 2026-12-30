using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.Internals;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// marten#6006: each class of change from the design's table, as the store reports it when a shard starts. The
/// database holds the definition an earlier build left behind, and this build's definition is compared with it.
/// The classification itself is JasperFx's; what is checked here is what Marten does with each answer.
/// </summary>
public class classifying_a_changed_projection_definition: DefinitionTestContext
{
    private readonly RecordingLogger theLogger = new();

    private DocumentStore theNode(ProjectionDefinitionTracking tracking = ProjectionDefinitionTracking.Warn)
        => StoreOptions(Node<DefTripProjectionB>(tracking, theLogger));

    private static string aCodeKey(DocumentStore store)
        => RunningDefinition(store).Components.Keys.First(DefinitionKeys.IsCode);

    [Fact]
    public async Task an_added_event_type_needs_nothing_when_the_store_holds_no_events_of_it()
    {
        var store = theNode();
        await AppendTripAsync(store, new DefTripStarted("one"), new DefTripMoved(2));

        // The earlier build did not handle DefTripEnded
        await SeedEarlierDefinitionAsync(store, earlier => earlier.Remove(EventKey<DefTripEnded>()));

        await RunNodeAsync(store);

        // Recorded as the clean definition: the stored documents are as this build would write them
        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeFalse();
        state.Stored.Clean.ShouldBe(RunningDefinition(store));
        state.Stored.History.Count.ShouldBe(1);

        DefinitionEntries(theLogger, LogLevel.Warning).ShouldBeEmpty();
        var recorded = DefinitionEntries(theLogger, LogLevel.Information).Single();
        recorded.Message.ShouldContain("needs nothing");
        recorded.Message.ShouldContain("holds no events of those types");
    }

    [Fact]
    public async Task an_added_event_type_needs_a_refold_when_the_store_holds_events_of_it()
    {
        var store = theNode();
        await AppendTripAsync(store, new DefTripStarted("one"), new DefTripEnded());

        await SeedEarlierDefinitionAsync(store, earlier => earlier.Remove(EventKey<DefTripEnded>()));

        await RunNodeAsync(store);

        (await StateAsync(store))!.IsMixed.ShouldBeTrue();

        var warning = DefinitionEntries(theLogger, LogLevel.Warning).Single();
        warning.Message.ShouldContain("Re-fold");
        warning.Message.ShouldContain("holds events of those types that the documents never saw");
    }

    [Fact]
    public async Task an_added_document_member_with_a_changed_handler_is_a_backfill_and_says_it_is_advice()
    {
        var store = theNode();
        var code = aCodeKey(store);

        await SeedEarlierDefinitionAsync(store, earlier =>
        {
            earlier.Remove(DefinitionKeys.DocumentMember + nameof(DefTrip.Ended));
            earlier[code] = "an-earlier-hash";
        });

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeTrue();
        state.Change!.Answer.ShouldBe(ProjectionChangeAnswer.BackfillMember);
        state.Change.AddedMembers.ShouldContain(nameof(DefTrip.Ended));

        var warning = DefinitionEntries(theLogger, LogLevel.Warning).Single();
        warning.Message.ShouldContain("Backfill a member");

        // Until a member can be backfilled without a version bump (marten#5632), the advice is to re-fold or bump
        warning.Message.ShouldContain(ProjectionDefinitionComparison.BackfillAdvice);
    }

    [Fact]
    public async Task a_changed_handler_body_is_a_refold_that_cannot_tell_a_refactor_from_a_change()
    {
        var store = theNode();
        var code = aCodeKey(store);

        await SeedEarlierDefinitionAsync(store, earlier => earlier[code] = "an-earlier-hash");

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeTrue();
        state.Change!.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        state.Change.CodeCompared.ShouldBeTrue();

        var warning = DefinitionEntries(theLogger, LogLevel.Warning).Single();
        warning.Message.ShouldContain("Re-fold if behaviour changed");
        warning.Message.ShouldContain(code);
    }

    [Fact]
    public async Task a_removed_document_member_is_a_refold()
    {
        var store = theNode();

        await SeedEarlierDefinitionAsync(store,
            earlier => earlier[DefinitionKeys.DocumentMember + "Driver"] = "string");

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeTrue();
        state.Change!.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        DefinitionEntries(theLogger, LogLevel.Warning).Single().Message.ShouldContain("removed or renamed");
    }

    [Theory]
    [MemberData(nameof(StructuralChanges))]
    public async Task a_structural_change_asks_for_a_new_version(string what, string key, string? earlierValue)
    {
        what.ShouldNotBeNull();
        var store = theNode();

        await SeedEarlierDefinitionAsync(store, earlier =>
        {
            if (earlierValue == null) earlier.Remove(key);
            else earlier[key] = earlierValue;
        });

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeTrue();
        state.Change!.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        DefinitionEntries(theLogger, LogLevel.Warning).Single().Message.ShouldContain("New version");
    }

    public static IEnumerable<object?[]> StructuralChanges()
    {
        yield return ["a member's type changed", DefinitionKeys.DocumentMember + nameof(DefTrip.Miles), "long"];
        yield return ["the identity type changed", DefinitionKeys.Identity, "string"];
        yield return ["the document type changed", DefinitionKeys.Document, "Some.Other.Trip"];
        yield return ["a handled event type was removed", DefinitionKeys.Event + "Some.Event.NoLongerHandled", "Apply"];
        yield return ["a kind of handler was removed", EventKey<DefTripMoved>(), "Apply,ShouldDelete"];
        yield return ["a stream type filter was removed", DefinitionKeys.StreamTypeFilter, "Some.Other.Trip"];
    }

    [Fact]
    public async Task a_definition_stored_without_code_is_compared_by_structure_and_recorded_again()
    {
        var store = theNode();

        // The same structure, stored by a build the source generator did not see
        await SeedEarlierDefinitionAsync(store, _ => { }, withoutCode: true);

        await RunNodeAsync(store);

        // Nothing is known to have changed, so nothing is mixed. The definition with its code is the clean one now
        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeFalse();
        state.Stored.Clean.HasCode.ShouldBeTrue();

        DefinitionEntries(theLogger, LogLevel.Warning).ShouldBeEmpty();
        DefinitionEntries(theLogger, LogLevel.Information).Single().Message.ShouldContain("Code not compared");
    }

    // Its code may have changed with the name, and that can't be told
    [Theory]
    [InlineData(ProjectionDefinitionTracking.Warn)]
    [InlineData(ProjectionDefinitionTracking.Throw)]
    public async Task a_renamed_class_is_reported_once_and_stops_nothing(ProjectionDefinitionTracking tracking)
    {
        var store = theNode(tracking);
        await SeedEarlierDefinitionAsync(store, earlier =>
        {
            foreach (var key in earlier.Keys.Where(DefinitionKeys.IsCode).ToArray())
            {
                earlier.Remove(key, out var hash);
                earlier[key.Insert(key.IndexOf(':', DefinitionKeys.Code.Length), "BeforeTheRename")] = hash!;
            }
        });

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeFalse();

        // Which projection, why, and where to look
        var said = DefinitionEntries(theLogger, LogLevel.Warning).Single().Message;
        said.ShouldContain("couldn't fully compare the two definitions of projection " + state.Name);
        said.ShouldContain("because a class was renamed");
        said.ShouldContain($"projections definitions --projection \"{state.Name}\"");
        said.ShouldContain("projections definitions --check <lock file>");
    }

    [Fact]
    public async Task a_structural_change_is_still_found_when_the_code_cannot_be_compared()
    {
        var store = theNode();

        await SeedEarlierDefinitionAsync(store,
            earlier => earlier[DefinitionKeys.DocumentMember + nameof(DefTrip.Miles)] = "long", withoutCode: true);

        await RunNodeAsync(store);

        var state = await StateAsync(store);
        state!.IsMixed.ShouldBeTrue();
        state.Change!.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        state.Change.CodeCompared.ShouldBeFalse();
        DefinitionEntries(theLogger, LogLevel.Warning).Single().Message.ShouldContain("Code not compared");
    }
}
