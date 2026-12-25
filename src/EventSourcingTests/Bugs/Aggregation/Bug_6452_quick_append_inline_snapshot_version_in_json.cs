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
///     #6452, a follow-up to #6230: under quick append a plain <c>Events.Append(id, ...)</c> left the <c>Inline</c>
///     snapshot's version at 0 in the stored JSON. The <c>mt_version</c> column held the stream's version, and a load
///     copies that onto the member, but anything that reads the JSON (a LINQ filter or projection on the member,
///     raw JSON streamed to a client) saw 0.
/// </summary>
public partial class aggregation_projection_regressions
{
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6452_quick_append_inline_snapshot_version_in_json.the_stored_json_carries_the_stream_version")]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    [InlineData(EventAppendMode.Rich)]
    public async Task the_stored_json_carries_the_stream_version(EventAppendMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Projections.Snapshot<VersionedThing>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();

        // a new stream, through a plain Append rather than StartStream
        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new Started(), new Moved());
            await session.SaveChangesAsync();
        }

        (await versionInTheJson(id)).ShouldBe(2);

        // an existing stream
        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new Moved());
            await session.SaveChangesAsync();
        }

        (await versionInTheJson(id)).ShouldBe(3);

        await using (var query = theStore.QuerySession())
        {
            (await query.Query<VersionedThing>().Where(x => x.Id == id && x.Version == 3).CountAsync()).ShouldBe(1);
        }
    }

    private async Task<int> versionInTheJson(Guid id)
    {
        await using var query = theStore.QuerySession();

        // Select() of a member reads it out of the JSON, not through the load path that copies mt_version onto it
        return await query.Query<VersionedThing>().Where(x => x.Id == id).Select(x => x.Version).SingleAsync();
    }
}
