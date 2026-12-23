using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Services;
using Marten.Testing.Harness;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: every way to read the document of a projection uses the prior version, unless the session asks for the
///     new one
/// </summary>
public class reading_a_projection_with_two_versions: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    // Version 1 is complete, and nothing of version 2 exists yet
    private async Task startRelease2(Action<StoreOptions> configure = null)
    {
        Release1();
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();
        Release2(configure);
    }

    public static TheoryData<string> WaysToRead() => new(theWaysToRead.Keys);

    private static readonly Dictionary<string, Func<IDocumentSession, Guid, Task<string>>> theWaysToRead = new()
    {
        ["Load"] = async (s, id) => (await s.LoadAsync<Tally>(id))?.WrittenBy,
        ["LoadMany"] = async (s, id) => (await s.LoadManyAsync<Tally>(id)).SingleOrDefault()?.WrittenBy,
        ["Query"] = async (s, id) => (await s.Query<Tally>().SingleOrDefaultAsync(x => x.Id == id))?.WrittenBy,
        ["Query by member"] = async (s, _) =>
            (await s.Query<Tally>().Where(x => x.Total == 3).ToListAsync()).SingleOrDefault()?.WrittenBy,
        ["Select"] = async (s, _) => await s.Query<Tally>().Select(x => x.WrittenBy).SingleOrDefaultAsync(),
        ["Raw SQL"] = async (s, id) =>
            (await s.QueryAsync<Tally>("where id = ?", id)).SingleOrDefault()?.WrittenBy,
        ["Hand-written SQL"] = async (s, id) =>
            (await s.QueryAsync<string>($"select data ->> 'WrittenBy' from {s.Schema.For<Tally>()} where id = ?", id))
            .SingleOrDefault(),
        ["Advanced SQL"] = async (s, id) =>
            (await s.AdvancedSql.QueryAsync<Tally>($"select id, data, mt_version from {s.Schema.For<Tally>()} where id = ?",
                CancellationToken.None, id)).SingleOrDefault()?.WrittenBy,
        ["Hand-written command"] = async (s, id) =>
        {
            var command = new NpgsqlCommand($"select data ->> 'WrittenBy' from {s.Schema.For<Tally>()} where id = $1");
            command.Parameters.AddWithValue(id);
            await using var reader = await s.ExecuteReaderAsync(command);
            return await reader.ReadAsync() ? reader.GetString(0) : null;
        },
        ["Hand-written SQL on the connection of the session"] = async (s, id) =>
        {
            var conn = await s.GetConnectionAsync();
            await using var command = conn.CreateCommand();
            command.CommandText = $"select data ->> 'WrittenBy' from {s.Schema.For<Tally>()} where id = $1";
            command.Parameters.AddWithValue(id);
            return (string)await command.ExecuteScalarAsync();
        },
        ["Compiled query"] = async (s, id) => (await s.QueryAsync(new TallyById { Id = id }))?.WrittenBy,
        ["Compiled query for JSON"] = async (s, id) =>
        {
            var stream = new MemoryStream();
            return await s.StreamJsonOne(new TallyById { Id = id }, stream) ? releaseIn(stream) : null;
        },
        ["JSON"] = async (s, id) =>
        {
            var stream = new MemoryStream();
            return await s.Json.StreamById<Tally>(id, stream) ? releaseIn(stream) : null;
        },
        ["Batch"] = async (s, id) =>
        {
            var batch = s.CreateBatchQuery();
            var loaded = batch.Load<Tally>(id);
            var queried = batch.Query<Tally>().Where(x => x.Id == id).SingleOrDefault();
            var compiled = batch.Query(new TallyById { Id = id });
            await batch.Execute();

            return new[] { await loaded, await queried, await compiled }.Select(x => x?.WrittenBy).Distinct().Single();
        }
    };

    private static string releaseIn(MemoryStream stream)
    {
        var json = Encoding.UTF8.GetString(stream.ToArray());
        return new[] { "release 1", "release 2" }.Single(json.Contains);
    }

    [Theory]
    [MemberData(nameof(WaysToRead))]
    public async Task the_prior_version_is_read_by_default(string way)
    {
        await startRelease2();

        await using (var session = theStore.LightweightSession())
        {
            (await theWaysToRead[way](session, _stream)).ShouldBe("release 1");
        }

        await CatchUp();

        await using (var session = theStore.LightweightSession())
        {
            (await theWaysToRead[way](session, _stream)).ShouldBe("release 1");
        }
    }

    [Theory]
    [MemberData(nameof(WaysToRead))]
    public async Task the_new_version_is_read_by_a_session_that_asks_for_it(string way)
    {
        await startRelease2();

        await using (var early = theStore.LightweightSession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            var e = await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
                theWaysToRead[way](early, _stream));
            e.ProjectionName.ShouldBe("Tally");
            e.Version.ShouldBe(2u);
            e.PriorVersion.ShouldBe(1u);
        }

        await CatchUp();

        await using var session = theStore.LightweightSession(Reading(ProjectionVersionSelector.New("Tally")));
        (await theWaysToRead[way](session, _stream)).ShouldBe("release 2");

        // Both versions in one store, one after the other, so nothing that is cached can belong to the other version
        await using var other = theStore.LightweightSession();
        (await theWaysToRead[way](other, _stream)).ShouldBe("release 1");
    }

    [Fact]
    public async Task a_session_that_opens_asynchronously_fails_when_it_opens()
    {
        await startRelease2();

        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
            theStore.OpenSerializableSessionAsync(Reading(ProjectionVersionSelector.New("Tally"))));

        await CatchUp();

        await using var session =
            await theStore.OpenSerializableSessionAsync(Reading(ProjectionVersionSelector.New("Tally")));
        (await session.LoadAsync<Tally>(_stream)).WrittenBy.ShouldBe("release 2");
    }

    [Fact]
    public async Task the_newest_version_that_is_ready()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await startRelease2(opts => opts.Events.TimeProvider = time);

        (await newestReady()).ShouldBe("release 1");

        await CatchUp();

        // Nodes find out within seconds, and do not ask for every session
        time.Advance(11.Seconds());
        string release = null;
        for (var i = 0; i < 100 && release != "release 2"; i++)
        {
            release = await newestReady();
            await Task.Delay(50.Milliseconds());
        }

        release.ShouldBe("release 2");

        async Task<string> newestReady()
        {
            await using var session =
                theStore.QuerySession(Reading(ProjectionVersionSelector.NewestReady("Tally")));
            return (await session.LoadAsync<Tally>(_stream)).WrittenBy;
        }
    }

    [Fact]
    public async Task fetching_for_writing_starts_from_the_prior_version()
    {
        await startRelease2();
        await CatchUp();

        // Not caught up with this event
        await Append(_stream, new Counted(4));

        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.Events.FetchForWriting<Tally>(_stream);
            stream.Aggregate.Total.ShouldBe(7);
            stream.CurrentVersion.ShouldBe(3);
            stream.AppendOne(new Counted(8));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            (await session.Events.FetchLatest<Tally>(_stream)).Total.ShouldBe(15);
        }

        await using (var session = theStore.LightweightSession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            (await session.Events.FetchForWriting<Tally>(_stream)).Aggregate.Total.ShouldBe(15);
            (await session.Events.FetchLatest<Tally>(_stream)).Total.ShouldBe(15);
        }
    }

    [Fact]
    public async Task fetching_for_writing_uses_the_stored_document_of_its_own_version()
    {
        await startRelease2();
        await CatchUp();

        // Up to date, so what is stored is what comes back
        await using (var session = theStore.LightweightSession())
        {
            (await session.Events.FetchForWriting<Tally>(_stream)).Aggregate.WrittenBy.ShouldBe("release 1");
            (await session.Events.FetchLatest<Tally>(_stream)).WrittenBy.ShouldBe("release 1");
        }

        await using (var session = theStore.LightweightSession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            (await session.Events.FetchForWriting<Tally>(_stream)).Aggregate.WrittenBy.ShouldBe("release 2");
            (await session.Events.FetchLatest<Tally>(_stream)).WrittenBy.ShouldBe("release 2");
        }
    }

    [Fact]
    public async Task once_the_prior_version_is_removed_everybody_reads_the_new_version()
    {
        await startRelease2();
        await CatchUp();

        // What makes the new version known as caught up. A running application does that with its own health check
        NextRelease(opts => opts.Projections.Add(new TallyProjection("release 3") { Version = 2 },
            ProjectionLifecycle.Async));

        foreach (var options in new[]
                 {
                     Reading(), Reading(ProjectionVersionSelector.New("Tally")),
                     Reading(ProjectionVersionSelector.NewestReady("Tally"))
                 })
        {
            await using var session = theStore.QuerySession(options);
            (await session.LoadAsync<Tally>(_stream)).WrittenBy.ShouldBe("release 2");
        }
    }

    [Fact]
    public async Task selectors_that_make_no_sense()
    {
        await startRelease2();

        Should.Throw<ArgumentOutOfRangeException>(() =>
                theStore.QuerySession(Reading(ProjectionVersionSelector.New("Taly"))))
            .Message.ShouldContain("There is no projection 'Taly'. The registered projections are Tally");

        Should.Throw<ArgumentException>(() => theStore.QuerySession(
            Reading(ProjectionVersionSelector.New("Tally"), ProjectionVersionSelector.NewestReady("Tally"))));
    }
}

public class TallyById: ICompiledQuery<Tally, Tally>
{
    public Guid Id { get; set; }

    public Expression<Func<IMartenQueryable<Tally>, Tally>> QueryIs() =>
        q => q.SingleOrDefault(x => x.Id == Id);
}
