using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Documents;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Examples;

public record CrateLoaded(string Cargo, int Tonnes);

public record CrateUnloaded(string Cargo);

public class Warehouse
{
    public Guid Id { get; set; }
    public int Tonnes { get; set; }

    public void Apply(CrateLoaded e) => Tonnes += e.Tonnes;
}

public class read_only_event_store_samples: OneOffConfigurationsContext
{
    [Fact]
    public async Task query_events_by_page()
    {
        StoreOptions(opts => opts.Events.MetadataConfig.CorrelationIdEnabled = true);

        await using (var session = theStore.LightweightSession())
        {
            session.CorrelationId = "import-1";
            session.Events.StartStream<Warehouse>(new CrateLoaded("Coal", 10), new CrateLoaded("Ore", 20),
                new CrateUnloaded("Coal"));
            await session.SaveChangesAsync();
        }

        var store = theStore;
        var token = CancellationToken.None;

        #region sample_read_only_event_store_query_events

        await using var query = store.QuerySession();
        var reader = (IReadOnlyEventStore)query.Events;

        var page = await reader.QueryEventsAsync(new EventQuery
        {
            // These are event type names as they are stored in mt_events.type
            EventTypeNames = ["crate_loaded", "crate_unloaded"],
            CorrelationId = "import-1",
            TimestampFrom = DateTimeOffset.UtcNow.AddDays(-1),
            PageNumber = 1,
            PageSize = 2
        }, token);

        // This page, ordered by sequence
        foreach (var e in page.Events)
        {
            Console.WriteLine($"{e.Sequence}: {e.EventTypeName}");
        }

        // The number of matching events in all pages
        Console.WriteLine(page.TotalCount);

        #endregion

        page.Events.Count.ShouldBe(2);
        page.TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task a_metadata_filter_that_is_not_captured_is_refused()
    {
        var reader = (IReadOnlyEventStore)theSession.Events;

        await Should.ThrowAsync<NotSupportedException>(() =>
            reader.QueryEventsAsync(new EventQuery { CorrelationId = "import-1", PageNumber = 1, PageSize = 10 },
                CancellationToken.None));
    }

    [Fact]
    public async Task query_with_linq()
    {
        theSession.Events.StartStream<Warehouse>(new CrateLoaded("Coal", 100), new CrateLoaded("Ore", 5));
        theSession.Events.StartStream(new CrateLoaded("Grain", 200));
        await theSession.SaveChangesAsync();

        var reader = (IReadOnlyEventStore)theSession.Events;
        var token = CancellationToken.None;

        #region sample_read_only_event_store_linq

        // Streams, from mt_streams
        var busyWarehouses = reader.QueryStreamStates()
            .Where(x => x.AggregateType == typeof(Warehouse) && !x.IsArchived)
            .Where(x => x.Version - x.CompactedVersion > 1)
            .OrderByDescending(x => x.Version)
            .Take(20);

        // The bodies of one event type
        var bigCrates = reader.QueryEventData<CrateLoaded>()
            .Where(x => x.Tonnes >= 100);

        // Every event, with its metadata
        var recent = reader.QueryRawEvents()
            .Where(x => x.Timestamp > DateTimeOffset.UtcNow.AddHours(-1))
            .OrderBy(x => x.Sequence);

        // These async operators are in the JasperFx.Events.Documents namespace
        var streams = await DocumentQueryableExtensions.ToListAsync(busyWarehouses, token);
        var bigCount = await DocumentQueryableExtensions.CountAsync(bigCrates, token);
        var first = await DocumentQueryableExtensions.FirstOrDefaultAsync(recent, token);

        #endregion

        streams.Count.ShouldBe(1);
        bigCount.ShouldBe(2);
        first.ShouldNotBeNull();
    }
}
