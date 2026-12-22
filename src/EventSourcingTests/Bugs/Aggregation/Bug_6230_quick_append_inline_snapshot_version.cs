using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6230: with quick append, a plain <c>Events.Append(id, ...)</c> to an existing stream left an <c>Inline</c>
///     single stream snapshot's <c>Version</c> member at 0. Starting the stream, appending with an expected version
///     and appending through <c>FetchForWriting()</c> all set it.
/// </summary>
public partial class aggregation_projection_regressions: OneOffConfigurationsContext
{
    public record Started;

    public record Moved;

    public class VersionedThing
    {
        public Guid Id { get; set; }
        public int Version { get; set; }
        public int Moves { get; set; }

        public void Apply(Started _)
        {
        }

        public void Apply(Moved _) => Moves++;
    }

    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6230_quick_append_inline_snapshot_version.inline_snapshot_version_after_a_plain_append")]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Rich)]
    public async Task inline_snapshot_version_after_a_plain_append(EventAppendMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Projections.Snapshot<VersionedThing>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<VersionedThing>(id, new Started());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            (await session.LoadAsync<VersionedThing>(id))!.Version.ShouldBe(1);
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new Moved());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            var doc = await session.LoadAsync<VersionedThing>(id);
            var state = await session.Events.FetchStreamStateAsync(id);

            state!.Version.ShouldBe(2);
            doc!.Moves.ShouldBe(1);
            doc.Version.ShouldBe(2);

            (await session.Events.FetchLatest<VersionedThing>(id))!.Version.ShouldBe(2);
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.Query<VersionedThing>().SingleAsync(x => x.Id == id)).Version.ShouldBe(2);
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new Moved(), new Moved());
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            var doc = await session.LoadAsync<VersionedThing>(id);
            doc!.Moves.ShouldBe(3);
            doc.Version.ShouldBe(4);
        }
    }
}
