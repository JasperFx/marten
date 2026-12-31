using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Parking;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6541: two versions of a projection run side by side under the same name. Rebuilding or rewinding one of
///     them deleted the dead letters of every version, so nobody could see any more which events the other version
///     skipped. A dead letter now records its version, and one from before that goes with any version, as it did.
/// </summary>
public class Bug_6541_dead_letters_of_another_version: OneOffConfigurationsContext
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public Bug_6541_dead_letters_of_another_version()
    {
        // Drops what an earlier run left in the schema, which both versions share
        StoreOptions(_ => { });
    }

    private DocumentStore version(uint version)
        => SeparateStore(opts =>
            opts.Projections.Add(new VersionedLedgerProjection(version), ProjectionLifecycle.Async));

    // A dead letter at sequence 5 and one at 15 for version 1, version 2, and from before the version was recorded
    private async Task deadLettersOfEveryVersionAsync(IDocumentStore store)
    {
        await using var session = store.LightweightSession();
        foreach (var projectionVersion in new int?[] { 1, 2, null })
        {
            foreach (var sequence in new long[] { 5, 15 })
            {
                session.Store(new DeadLetterEvent
                {
                    Id = Guid.NewGuid(),
                    ProjectionName = VersionedLedgerProjection.ProjectionName,
                    ShardName = ShardName.All,
                    ProjectionVersion = projectionVersion,
                    EventSequence = sequence,
                    Timestamp = DateTimeOffset.UtcNow,
                    ExceptionMessage = "boom",
                    ExceptionType = nameof(InvalidOperationException)
                });
            }
        }

        await session.SaveChangesAsync(Cancellation);
    }

    private static async Task<(int? Version, long Sequence)[]> deadLettersAsync(IDocumentStore store)
    {
        await using var query = store.QuerySession();
        var letters = await query.Query<DeadLetterEvent>()
            .Where(x => x.ProjectionName == VersionedLedgerProjection.ProjectionName)
            .ToListAsync(Cancellation);

        return letters.Select(x => (x.ProjectionVersion, x.EventSequence)).OrderBy(x => x).ToArray();
    }

    private static async Task rebuildAsync(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync(VersionedLedgerProjection.ProjectionName, Cancellation);
    }

    private static Task rewindAsync(DocumentStore store, string subscriptionName, long floor)
        => ((IEventStore<IDocumentOperations, IQuerySession>)store).RewindSubscriptionProgressAsync(
            (IEventDatabase)store.Storage.Database, subscriptionName, Cancellation, floor);

    [Fact]
    public async Task a_rebuild_of_the_new_version_leaves_those_of_the_old_version_alone()
    {
        var first = version(1);
        var second = version(2);

        await using (var session = first.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new LedgerOpened("A"), new LedgerPosted());
            await session.SaveChangesAsync(Cancellation);
        }

        await deadLettersOfEveryVersionAsync(first);

        await rebuildAsync(second);

        (await deadLettersAsync(first)).ShouldBe([(1, 5L), (1, 15L)]);
    }

    [Fact]
    public async Task a_rebuild_of_the_old_version_leaves_those_of_the_new_version_alone()
    {
        var first = version(1);
        var second = version(2);

        await using (var session = second.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new LedgerOpened("A"), new LedgerPosted());
            await session.SaveChangesAsync(Cancellation);
        }

        await deadLettersOfEveryVersionAsync(second);

        await rebuildAsync(first);

        (await deadLettersAsync(second)).ShouldBe([(2, 5L), (2, 15L)]);
    }

    [Fact]
    public async Task a_rewind_of_one_version_leaves_those_of_the_other_version_alone()
    {
        var first = version(1);
        var second = version(2);

        // A rewind writes the progression rows, and nothing has been appended to create the event tables
        await first.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await deadLettersOfEveryVersionAsync(first);

        // As the daemon asks for it: by the shard's identity
        await rewindAsync(second, new ShardName(VersionedLedgerProjection.ProjectionName, ShardName.All, 2).Identity,
            10);

        (await deadLettersAsync(first)).ShouldBe([(null, 5L), (1, 5L), (1, 15L), (2, 5L)]);

        // By the projection's name, which is every version this store runs
        await rewindAsync(first, VersionedLedgerProjection.ProjectionName, 10);

        (await deadLettersAsync(first)).ShouldBe([(null, 5L), (1, 5L), (2, 5L)]);
    }
}
