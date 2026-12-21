using System;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx.Events;
using Marten.Events;
using Marten.Events.Schema;
using Marten.Testing;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;
using QueryableExtensions = Marten.QueryableExtensions;

namespace EventSourcingTests;

public class marking_events_as_skipped_as_string_identified : IntegrationContext
{
    private string theStreamId = Guid.NewGuid().ToString();

    public marking_events_as_skipped_as_string_identified(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override StorePermutation Permutation => StorePermutation.StringStreamIntEnum;

    protected override async Task fixtureSetup()
    {
        // The shared store has event skipping on, which is the Marten default this class used to set
        theStore.Options.Events.EnableEventSkippingInProjectionsOrSubscriptions.ShouldBeTrue();

        theSession.Events.StartStream(theStreamId,  new AEvent(), new BEvent(), new BEvent(), new CEvent(), new CEvent(), new CEvent());
        await theSession.SaveChangesAsync();

        var aggregate1 = await theSession.Events.AggregateStreamAsync<SimpleAggregateAsString>(theStreamId);

        // CEvent have not been skipped
        aggregate1.CCount.ShouldBe(3);

        // Only this test's stream: the store is shared, so other tests' CEvents are in it too
        var events = await QueryableExtensions.ToListAsync(theSession.Events.QueryAllRawEvents()
            .Where(x => x.StreamKey == theStreamId)
            .Where(x => LinqExtensions.EventTypesAre(x, typeof(CEvent))));

        events.Any().ShouldBeTrue();

        var sequences = events.Select(x => x.Sequence).ToArray();

        await theStore.Storage.Database.MarkEventsAsSkipped(sequences);
    }

    [Fact]
    public async Task has_the_is_skipped_column()
    {
        var table = new EventsTable(theStore.Events);
        var column = table.ColumnFor("is_skipped");
        column.ShouldNotBeNull();

        await theStore.EnsureStorageExistsAsync(typeof(IEvent));

        using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        var existing = await table.FetchExistingAsync(conn);
        await conn.CloseAsync();

        existing.ColumnFor("is_skipped").ShouldNotBeNull();
    }

    /*
     * TODO -- test it with...
     * Async + FetchLatest
     * Async + FetchForWriting
     *
     * Do everything as Guid v. string identified
     */

    [Fact]
    public async Task use_skip_for_realsies_and_live_aggregation()
    {
        var aggregate2 = await theSession.Events.AggregateStreamAsync<SimpleAggregateAsString>(theStreamId);

        // All the CCount were skipped
        aggregate2.CCount.ShouldBe(0);
    }

    [Fact]
    public async Task applies_to_fetch_latest_as_live()
    {
        var aggregate2 = await theSession.Events.FetchLatest<SimpleAggregateAsString>(theStreamId);

        // All the CCount were skipped
        aggregate2.CCount.ShouldBe(0);
    }

    [Fact]
    public async Task applies_to_fetch_fetch_for_writing_as_live()
    {
        var aggregate2 = await theSession.Events.FetchForWriting<SimpleAggregateAsString>(theStreamId);

        // All the CCount were skipped
        aggregate2.Aggregate.CCount.ShouldBe(0);
    }



}
