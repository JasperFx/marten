using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Services;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: SQL written by hand asks the session for the name of the table, and gets the one of the version that
///     session reads. The ways to run that SQL are in <see cref="reading_a_projection_with_two_versions" />.
/// </summary>
public class hand_written_sql_with_two_versions: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    private string prior => $"{SchemaName}.mt_doc_tally";
    private string current => $"{SchemaName}.mt_doc_tally_2";

    private string tableFor(params ProjectionVersionSelector[] versions)
    {
        using var session = theStore.QuerySession(Reading(versions));
        return session.Schema.For<Tally>();
    }

    private string tableForTheStore() => ((IDocumentStore)theStore).Options.Schema.For<Tally>();

    private async Task startRelease2(Action<StoreOptions> configure = null)
    {
        Release1();
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();
        Release2(configure);
    }

    [Fact]
    public async Task the_table_of_the_version_the_session_reads()
    {
        await startRelease2();

        // Naming the table is not reading it. Running the SQL in the session is what throws when it is too early
        tableFor().ShouldBe(prior);
        tableFor(ProjectionVersionSelector.New("Tally")).ShouldBe(current);

        await CatchUp();

        tableFor().ShouldBe(prior);
        tableFor(ProjectionVersionSelector.New("Tally")).ShouldBe(current);
    }

    [Fact]
    public async Task the_newest_version_that_is_ready()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await startRelease2(opts => opts.Events.TimeProvider = time);

        await using var early = theStore.QuerySession(Reading(ProjectionVersionSelector.NewestReady("Tally")));
        early.Schema.For<Tally>().ShouldBe(prior);
        (await read(early)).ShouldBe("release 1");

        await CatchUp();

        // Nodes find out within seconds, and do not ask for every session
        time.Advance(11.Seconds());
        for (var i = 0; i < 100 && tableFor(ProjectionVersionSelector.NewestReady("Tally")) != current; i++)
        {
            await Task.Delay(50.Milliseconds());
        }

        await using var late = theStore.QuerySession(Reading(ProjectionVersionSelector.NewestReady("Tally")));
        late.Schema.For<Tally>().ShouldBe(current);
        (await read(late)).ShouldBe("release 2");

        // A session stays with the version it opened with
        early.Schema.For<Tally>().ShouldBe(prior);
        (await read(early)).ShouldBe("release 1");

        async Task<string> read(IQuerySession session)
        {
            var byHand = (await session.QueryAsync<string>(
                $"select data ->> 'WrittenBy' from {session.Schema.For<Tally>()} where id = ?", _stream)).Single();
            byHand.ShouldBe((await session.LoadAsync<Tally>(_stream)).WrittenBy);
            return byHand;
        }
    }

    [Fact]
    public async Task the_store_gives_the_table_that_is_read_by_default()
    {
        await startRelease2();
        tableForTheStore().ShouldBe(prior);

        await CatchUp();
        tableForTheStore().ShouldBe(prior);

        // Whatever a session was used for in between
        tableFor(ProjectionVersionSelector.New("Tally")).ShouldBe(current);
        tableForTheStore().ShouldBe(prior);
    }

    [Fact]
    public async Task once_the_prior_version_is_removed_there_is_one_answer()
    {
        await startRelease2();
        await CatchUp();

        NextRelease(opts => opts.Projections.Add(new TallyProjection("release 3") { Version = 2 },
            ProjectionLifecycle.Async));

        tableForTheStore().ShouldBe(current);
        tableFor().ShouldBe(current);
        tableFor(ProjectionVersionSelector.New("Tally")).ShouldBe(current);
        tableFor(ProjectionVersionSelector.NewestReady("Tally")).ShouldBe(current);

        await using var session = theStore.QuerySession();
        (await session.QueryAsync<string>($"select data ->> 'WrittenBy' from {session.Schema.For<Tally>()}"))
            .ShouldHaveSingleItem().ShouldBe("release 2");
    }

    [Fact]
    public async Task a_table_name_in_the_sql_stays_that_table()
    {
        await startRelease2();
        await CatchUp();

        await using var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally")));
        (await session.QueryAsync<string>($"select data ->> 'WrittenBy' from {prior}"))
            .ShouldHaveSingleItem().ShouldBe("release 1");
    }

    [Fact]
    public async Task everything_else_has_one_table()
    {
        await startRelease2();

        await using var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally")));
        var store = ((IDocumentStore)theStore).Options.Schema;

        session.Schema.For<Tally>(qualified: false).ShouldBe("mt_doc_tally_2");
        session.Schema.For(typeof(Tally)).ShouldBe(current);
        session.Schema.For(typeof(Tally), qualified: false).ShouldBe("mt_doc_tally_2");

        session.Schema.For<Target>().ShouldBe(store.For<Target>());
        session.Schema.DatabaseSchemaName.ShouldBe(store.DatabaseSchemaName);
        session.Schema.EventsSchemaName.ShouldBe(store.EventsSchemaName);
        foreach (var qualified in new[] { true, false })
        {
            session.Schema.ForEvents(qualified).ShouldBe(store.ForEvents(qualified));
            session.Schema.ForStreams(qualified).ShouldBe(store.ForStreams(qualified));
            session.Schema.ForEventProgression(qualified).ShouldBe(store.ForEventProgression(qualified));
        }
    }

    [Fact]
    public async Task a_store_that_does_not_keep_a_prior_version()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();

        var store = ((IDocumentStore)theStore).Options.Schema;
        foreach (var options in new[]
                 {
                     Reading(), Reading(ProjectionVersionSelector.New("Tally")),
                     Reading(ProjectionVersionSelector.NewestReady("Tally"))
                 })
        {
            await using var session = theStore.LightweightSession(options);
            session.Schema.ShouldBeSameAs(store);
            session.Schema.For<Tally>().ShouldBe(prior);
            (await session.QueryAsync<string>($"select data ->> 'WrittenBy' from {session.Schema.For<Tally>()}"))
                .ShouldHaveSingleItem().ShouldBe("release 1");
        }
    }

    [Fact]
    public async Task projection_code_gets_the_table_of_the_version_it_builds()
    {
        StoreOptions(opts => opts.Projections.Add(new LookingBackProjection(), ProjectionLifecycle.Async));
        await Append(_stream, new Counted(1));
        await CatchUp();

        var projection = new LookingBackProjection { Version = 2 };
        projection.KeepPriorVersion(1);
        NextRelease(opts => opts.Projections.Add(projection, ProjectionLifecycle.Async));
        await Append(_stream, new Counted(2));
        await CatchUp();

        await using var session = theStore.QuerySession();
        (await session.LoadAsync<Tally>(_stream)).Label.ShouldBe("mt_doc_tally");

        await using var current = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally")));
        (await current.LoadAsync<Tally>(_stream)).Label.ShouldBe("mt_doc_tally_2");
    }
}

/// <summary>
///     Writes which table its own code would read
/// </summary>
public partial class LookingBackProjection: SingleStreamProjection<Tally, Guid>
{
    public LookingBackProjection()
    {
        Name = "Tally";
    }

    public override ValueTask<Tally> EvolveAsync(Tally snapshot, Guid id, IQuerySession session, IEvent e,
        CancellationToken cancellation) =>
        new(new Tally { Id = id, Label = session.Schema.For<Tally>(qualified: false) });
}
