#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public record Issue6330Opened(string Title);

public record Issue6330Commented(string Comment);

public class Issue6330Ticket
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public int Comments { get; set; }

    public static Issue6330Ticket Create(Issue6330Opened e) => new() { Title = e.Title };

    public void Apply(Issue6330Commented _) => Comments++;
}

public class Issue6330NamedTicket
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public int Comments { get; set; }

    public static Issue6330NamedTicket Create(Issue6330Opened e) => new() { Title = e.Title };

    public void Apply(Issue6330Commented _) => Comments++;
}

/// <summary>
///     #6330: <c>StreamLatestJson</c> from a query session, so a read-only endpoint can stream an aggregate
///     without a document session. Every projection lifecycle, by Guid and by string stream id.
/// </summary>
public class stream_latest_json_from_a_query_session: OneOffConfigurationsContext
{
    private static async Task<string?> streamAsync<T>(IQuerySession session, Guid id) where T : class
    {
        var destination = new MemoryStream();
        var found = await session.Events.StreamLatestJson<T>(id, destination);
        return found ? Encoding.UTF8.GetString(destination.ToArray()) : null;
    }

    private static async Task<string?> streamAsync<T>(IQuerySession session, string id) where T : class
    {
        var destination = new MemoryStream();
        var found = await session.Events.StreamLatestJson<T>(id, destination);
        return found ? Encoding.UTF8.GetString(destination.ToArray()) : null;
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    [InlineData(ProjectionLifecycle.Live)]
    public async Task streams_the_latest_aggregate_by_guid(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts =>
        {
            opts.UseSystemTextJsonForSerialization();
            if (lifecycle == ProjectionLifecycle.Live)
            {
                opts.Projections.LiveStreamAggregation<Issue6330Ticket>();
            }
            else
            {
                opts.Projections.Snapshot<Issue6330Ticket>(lifecycle == ProjectionLifecycle.Inline
                    ? SnapshotLifecycle.Inline
                    : SnapshotLifecycle.Async);
            }
        });

        var id = Guid.NewGuid();
        theSession.Events.StartStream<Issue6330Ticket>(id, new Issue6330Opened("Leaky faucet"),
            new Issue6330Commented("on it"), new Issue6330Commented("fixed"));
        await theSession.SaveChangesAsync();

        // No daemon runs, so under Async the query session folds the events the snapshot has not caught up with
        await using var query = theStore.QuerySession();
        var json = await streamAsync<Issue6330Ticket>(query, id);

        json.ShouldNotBeNull();
        var ticket = theStore.Options.Serializer().FromJson<Issue6330Ticket>(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        ticket.Id.ShouldBe(id);
        ticket.Title.ShouldBe("Leaky faucet");
        ticket.Comments.ShouldBe(2);

        (await streamAsync<Issue6330Ticket>(query, Guid.NewGuid())).ShouldBeNull();
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    [InlineData(ProjectionLifecycle.Live)]
    public async Task streams_the_latest_aggregate_by_string(ProjectionLifecycle lifecycle)
    {
        StoreOptions(opts =>
        {
            opts.UseSystemTextJsonForSerialization();
            opts.Events.StreamIdentity = StreamIdentity.AsString;
            if (lifecycle == ProjectionLifecycle.Live)
            {
                opts.Projections.LiveStreamAggregation<Issue6330NamedTicket>();
            }
            else
            {
                opts.Projections.Snapshot<Issue6330NamedTicket>(lifecycle == ProjectionLifecycle.Inline
                    ? SnapshotLifecycle.Inline
                    : SnapshotLifecycle.Async);
            }
        });

        var id = "ticket-" + Guid.NewGuid().ToString("N");
        theSession.Events.StartStream<Issue6330NamedTicket>(id, new Issue6330Opened("Squeaky door"),
            new Issue6330Commented("oiled"));
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var json = await streamAsync<Issue6330NamedTicket>(query, id);

        json.ShouldNotBeNull();
        var ticket = theStore.Options.Serializer().FromJson<Issue6330NamedTicket>(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        ticket.Id.ShouldBe(id);
        ticket.Title.ShouldBe("Squeaky door");
        ticket.Comments.ShouldBe(1);

        (await streamAsync<Issue6330NamedTicket>(query, "missing-" + Guid.NewGuid())).ShouldBeNull();
    }

    [Fact]
    public async Task a_document_session_streams_the_same_json_as_a_query_session()
    {
        StoreOptions(opts =>
        {
            opts.UseSystemTextJsonForSerialization();
            opts.Projections.Snapshot<Issue6330Ticket>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();
        theSession.Events.StartStream<Issue6330Ticket>(id, new Issue6330Opened("Same"), new Issue6330Commented("x"));
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        await using var session = theStore.LightweightSession();

        var fromQuery = await streamAsync<Issue6330Ticket>(query, id);
        var fromDocumentSession = await streamAsync<Issue6330Ticket>(session, id);

        fromQuery.ShouldBe(fromDocumentSession);
    }
}
