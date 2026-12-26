using System;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6461: QueryEventsAsync chose the stream filter from the shape of EventQuery.StreamId rather than from
/// the store's stream identity. On a string-keyed store, a key that happened to be the text of a Guid was
/// matched against the unmapped StreamId member, so its stream read back as having no events.
/// </summary>
public class Bug_6461_query_events_by_guid_shaped_stream_key: OneOffConfigurationsContext
{
    [Fact]
    public async Task a_string_keyed_stream_whose_key_is_the_text_of_a_guid_is_found()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsString);

        var ct = TestContext.Current.CancellationToken;
        var plainKey = "party-" + Guid.NewGuid().ToString("N");
        var guidKey = Guid.NewGuid().ToString();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(plainKey, new AEvent(), new BEvent(), new CEvent());
            session.Events.StartStream(guidKey, new AEvent(), new BEvent());
            await session.SaveChangesAsync(ct);
        }

        await using var query = theStore.QuerySession();
        var readStore = (IReadOnlyEventStore)query.Events;

        var plain = await readStore.QueryEventsAsync(new EventQuery { StreamId = plainKey }, ct);
        plain.TotalCount.ShouldBe(3);
        plain.Events.ShouldAllBe(e => e.StreamKey == plainKey);

        var guidShaped = await readStore.QueryEventsAsync(new EventQuery { StreamId = guidKey }, ct);
        guidShaped.TotalCount.ShouldBe(2);
        guidShaped.Events.Count.ShouldBe(2);
        guidShaped.Events.ShouldAllBe(e => e.StreamKey == guidKey);
    }

    [Fact]
    public async Task a_guid_store_finds_a_stream_by_the_text_of_its_id_and_nothing_for_other_text()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsGuid);

        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new AEvent(), new BEvent());
            await session.SaveChangesAsync(ct);
        }

        await using var query = theStore.QuerySession();
        var readStore = (IReadOnlyEventStore)query.Events;

        var found = await readStore.QueryEventsAsync(new EventQuery { StreamId = id.ToString() }, ct);
        found.TotalCount.ShouldBe(2);
        found.Events.Select(e => e.StreamId).Distinct().ShouldBe([id]);

        var notAGuid = await readStore.QueryEventsAsync(new EventQuery { StreamId = "not-a-guid" }, ct);
        notAGuid.TotalCount.ShouldBe(0);
        notAGuid.Events.ShouldBeEmpty();
    }
}
