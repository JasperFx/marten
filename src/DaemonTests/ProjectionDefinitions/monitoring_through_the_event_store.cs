using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.ProjectionDefinitions;

/// <summary>
/// jasperfx#1569: what a monitoring tool reads from Marten through <see cref="IEventStore" /> alone: the recorded
/// definitions with their mixed state, and the rebuilds by identity that did not finish.
/// </summary>
public class monitoring_through_the_event_store: OneOffConfigurationsContext
{
    private const string Composite = "Trips";

    private static CancellationToken token => TestContext.Current.CancellationToken;

    private static Action<StoreOptions> theBuild(uint version, ProjectionBase total,
        ProjectionDefinitionTracking? tracking = ProjectionDefinitionTracking.Warn)
        => opts =>
        {
            if (tracking.HasValue) opts.Projections.TrackDefinitions(tracking.Value);

            opts.Projections.CompositeProjectionFor(Composite, composite =>
            {
                composite.Version = version;
                composite.Add((IProjectionSource<IDocumentOperations, IQuerySession>)total);
                composite.Add(new KeepNameProjection());
            });
        };

    private static async Task runAsync(DocumentStore store)
    {
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DefTripStarted("One"), new DefTripMoved(5));
            await session.SaveChangesAsync(token);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task a_store_that_does_not_track_definitions_says_so_before_it_is_asked()
    {
        IEventStore store = StoreOptions(theBuild(1, new KeepTotalProjection(), tracking: null));

        store.TracksProjectionDefinitions.ShouldBeFalse();
        await Should.ThrowAsync<NotSupportedException>(() => store.FetchRecordedProjectionDefinitionsAsync(null, token));
    }

    // Marten rebuilds every member with its composite
    [Fact]
    public async Task every_member_is_rebuilt_with_a_new_version_of_its_composite()
    {
        await runAsync(StoreOptions(theBuild(1, new KeepTotalProjection())));
        var next = SeparateStore(theBuild(2, new KeepTotalProjection()));
        await runAsync(next);
        IEventStore events = next;

        events.TracksProjectionDefinitions.ShouldBeTrue();
        var recorded = (await events.FetchRecordedProjectionDefinitionsAsync(null, token)).Single();

        recorded.DatabaseIdentifier.ShouldBe(next.Tenancy.Default.Database.Identifier);
        recorded.NotRecorded.ShouldBeEmpty();
        recorded.Definitions.Select(x => x.Version).ShouldBe([1u, 2u]);

        var second = recorded.Definitions.Single(x => x.Version == 2);
        second.IsMixed.ShouldBeFalse();
        second.Members.Select(x => x.Name).ShouldBe(["Name", "Total"], ignoreOrder: true);
        second.Members.ShouldAllBe(x => x.Documents == MemberDocuments.Rebuilt && !x.IsMixed);
        recorded.Definitions.Single(x => x.Version == 1).Members.ShouldAllBe(x => x.Documents == MemberDocuments.New);
    }

    [Fact]
    public async Task a_change_without_a_version_bump_says_what_changed()
    {
        await runAsync(StoreOptions(theBuild(1, new KeepTotalProjection())));
        // Another class would be a rename, which can't be compared and is recorded as clean
        var next = SeparateStore(theBuild(1, new KeepTotalProjection { IncludeArchivedEvents = true }));
        await runAsync(next);

        var definition = (await ((IEventStore)next).FetchRecordedProjectionDefinitionsAsync(null, token)).Single()
            .Definitions.Single();

        definition.IsMixed.ShouldBeTrue();
        definition.Members.Single(x => x.Name == "Total").IsMixed.ShouldBeTrue();
        definition.Members.Single(x => x.Name == "Name").IsMixed.ShouldBeFalse();

        var change = definition.Change.ShouldNotBeNull();
        change.Answer.ShouldNotBe(ProjectionChangeAnswer.Nothing);
        change.AnswerLabel.ShouldBe(ProjectionDefinitionComparison.Label(change.Answer));
        var total = change.Members.Single(x => x.Name == "Total").Change;
        total.Changes.ShouldNotBeEmpty();
        total.Caveat.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task an_unfinished_rebuild_by_identity_is_listed()
    {
        var store = StoreOptions(opts => opts.Projections.Add(new KeepTotalProjection(), ProjectionLifecycle.Async));
        IEventStore events = store;
        var typed = (IEventStore<IDocumentOperations, IQuerySession>)store;
        var shard = typed.AllShards().Single().Name;
        var database = (await events.AllDatabases()).Single();

        events.SupportsRebuildByIdentity.ShouldBeTrue();
        (await events.FetchUnfinishedRebuildsByIdentityAsync(null, token)).ShouldBeEmpty();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new DefTripMoved(5));
            session.Events.StartStream(Guid.NewGuid(), new DefTripMoved(7));
            await session.SaveChangesAsync(token);
        }

        var source = typed.RebuildByIdentitySourceFor(database);
        await source.PrepareAsync(
            new RebuildByIdentityRequest(shard, 2, IdentityAccess.SingleStream)
            {
                IdentityType = typeof(Guid), EventTypes = [typeof(DefTripMoved)]
            }, token);

        var unfinished = (await events.FetchUnfinishedRebuildsByIdentityAsync(database.Identifier, token)).Single();
        unfinished.ProjectionName.ShouldBe("Total");
        unfinished.IdentitySource.ShouldBe(IdentityAccessClass.SingleStream);
        unfinished.Status.State.ShouldBe(RebuildByIdentityState.Rebuilding);
        unfinished.Status.Total.ShouldBe(2);

        await source.BeginAbandonAsync(shard, token);
        (await events.FetchUnfinishedRebuildsByIdentityAsync(null, token)).Single().Status.State
            .ShouldBe(RebuildByIdentityState.Abandoned);
    }
}
