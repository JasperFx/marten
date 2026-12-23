using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.FetchForWriting;

public record Bug6422Counted;

public class Bug6422Reference
{
    public Guid Id { get; set; }
}

public class Bug6422Tally
{
    public Guid Id { get; set; }
    public int Counted { get; set; }
    public int References { get; set; }
}

/// <summary>
///     A fold that reads through the session it is given, as a projection that looks up reference data does
/// </summary>
public partial class Bug6422TallyProjection: SingleStreamProjection<Bug6422Tally, Guid>
{
    public override async ValueTask<Bug6422Tally> EvolveAsync(Bug6422Tally snapshot, Guid id, IQuerySession session,
        IEvent e, CancellationToken cancellation)
    {
        snapshot ??= new Bug6422Tally { Id = id };
        snapshot.Counted++;
        snapshot.References = await session.Query<Bug6422Reference>().CountAsync(cancellation);
        return snapshot;
    }
}

public enum Bug6422Fetch
{
    FetchForWriting,
    FetchForWritingWithExpectedVersion,
    FetchForExclusiveWriting,
    FetchLatest,
    StreamLatestJson
}

/// <summary>
///     marten#6422: a single fetch folded the events while the reader that read them was still open on the session's
///     connection. A fold that queries the session then needed a second pooled connection next to the one the reader
///     held, or, inside a transaction, failed because the session's only connection was busy with the reader.
/// </summary>
public partial class fetch_for_writing_regressions: OneOffConfigurationsContext
{
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6422_fold_after_the_event_reader_is_closed.a_fold_that_queries_the_session_needs_one_connection")]
    [InlineData(ProjectionLifecycle.Live, Bug6422Fetch.FetchForWriting)]
    [InlineData(ProjectionLifecycle.Live, Bug6422Fetch.FetchForWritingWithExpectedVersion)]
    [InlineData(ProjectionLifecycle.Live, Bug6422Fetch.FetchForExclusiveWriting)]
    [InlineData(ProjectionLifecycle.Live, Bug6422Fetch.FetchLatest)]
    [InlineData(ProjectionLifecycle.Live, Bug6422Fetch.StreamLatestJson)]
    [InlineData(ProjectionLifecycle.Async, Bug6422Fetch.FetchForWriting)]
    [InlineData(ProjectionLifecycle.Async, Bug6422Fetch.FetchForWritingWithExpectedVersion)]
    [InlineData(ProjectionLifecycle.Async, Bug6422Fetch.FetchForExclusiveWriting)]
    [InlineData(ProjectionLifecycle.Async, Bug6422Fetch.FetchLatest)]
    [InlineData(ProjectionLifecycle.Async, Bug6422Fetch.StreamLatestJson)]
    public async Task a_fold_that_queries_the_session_needs_one_connection(ProjectionLifecycle lifecycle,
        Bug6422Fetch fetch)
    {
        var ct = TestContext.Current.CancellationToken;

        // One pooled connection: a fold that needs a second one while the reader holds the first times out
        StoreOptions(opts =>
        {
            opts.Connection(new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
            {
                MaxPoolSize = 1, Timeout = 3
            }.ConnectionString);
            opts.Projections.Add(new Bug6422TallyProjection(), lifecycle);
            opts.Schema.For<Bug6422Reference>();
        });

        var streamId = Guid.NewGuid();
        await using (var setup = theStore.LightweightSession())
        {
            setup.Store(new Bug6422Reference { Id = Guid.NewGuid() }, new Bug6422Reference { Id = Guid.NewGuid() });
            setup.Events.StartStream<Bug6422Tally>(streamId, new Bug6422Counted(), new Bug6422Counted(),
                new Bug6422Counted());
            await setup.SaveChangesAsync(ct);
        }

        await using var session = theStore.LightweightSession();

        var tally = fetch switch
        {
            Bug6422Fetch.FetchForWriting => (await session.Events.FetchForWriting<Bug6422Tally>(streamId, ct)).Aggregate,
            Bug6422Fetch.FetchForWritingWithExpectedVersion =>
                (await session.Events.FetchForWriting<Bug6422Tally>(streamId, 3, ct)).Aggregate,
            Bug6422Fetch.FetchForExclusiveWriting =>
                (await session.Events.FetchForExclusiveWriting<Bug6422Tally>(streamId, ct)).Aggregate,
            Bug6422Fetch.FetchLatest => await session.Events.FetchLatest<Bug6422Tally>(streamId, ct),
            Bug6422Fetch.StreamLatestJson => await streamLatestAsync(session, streamId),
            _ => throw new ArgumentOutOfRangeException(nameof(fetch))
        };

        tally.ShouldNotBeNull();
        tally.Counted.ShouldBe(3);
        tally.References.ShouldBe(2);
    }

    private async Task<Bug6422Tally> streamLatestAsync(IDocumentSession session, Guid streamId)
    {
        var destination = new MemoryStream();
        var found = await session.Events.StreamLatestJson<Bug6422Tally>(streamId, destination,
            TestContext.Current.CancellationToken);
        found.ShouldBeTrue();

        destination.Position = 0;
        return theStore.Options.Serializer().FromJson<Bug6422Tally>(destination);
    }
}
