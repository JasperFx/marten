using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Archiving;

public record RangeBeaconLit(string Hill);

/// <summary>
///     marten#6206: under UseArchivedStreamPartitioning an archived stream's events move to the archived partition
///     of mt_events. CountEventsInRangesAsync filters on is_archived = false, which prunes that partition, so
///     archived events never count. The compliance suite cannot turn the partitioning on.
/// </summary>
public class event_range_counts_with_archived_stream_partitioning: OneOffConfigurationsContext
{
    [Fact]
    public async Task archived_partition_never_counts()
    {
        StoreOptions(opts => opts.Events.UseArchivedStreamPartitioning = true);

        var live = theSession.Events.StartStream(new RangeBeaconLit("Amon Din"), new RangeBeaconLit("Eilenach")).Id;
        var archived = theSession.Events.StartStream(new RangeBeaconLit("Nardol"), new RangeBeaconLit("Erelas"),
            new RangeBeaconLit("Min-Rimmon")).Id;
        await theSession.SaveChangesAsync();

        var liveEvents = await theSession.Events.FetchStreamAsync(live);
        var archivedEvents = await theSession.Events.FetchStreamAsync(archived);
        var head = archivedEvents[^1].Sequence;

        var database = (IEventDatabase)theStore.Storage.Database;
        (await database.CountEventsInRangesAsync([(null, 0, head)])).Single().Count.ShouldBe(5);

        theSession.Events.ArchiveStream(archived);
        await theSession.SaveChangesAsync();

        var counts = await database.CountEventsInRangesAsync(
            [(null, 0, head), (null, liveEvents[^1].Sequence, head), (null, 0, liveEvents[^1].Sequence)]);

        counts.Select(x => x.Count).ShouldBe([2L, 0L, 2L]);
    }
}
