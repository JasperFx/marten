using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.CodeGeneration;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: KeepPriorVersion() without a number is one line that never has to change
/// </summary>
public class keeping_whichever_version_is_served: KeepPriorVersionContext
{
    // Nothing listens there
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=nowhere;Username=nobody;password=nothing;Timeout=2";

    private readonly Guid _stream = Guid.NewGuid();

    private int _release;

    private void deploy(uint version)
    {
        _release++;
        restart(version);
    }

    // Another process of the same release
    private void restart(uint version) => NextRelease(opts =>
    {
        opts.Projections.ReleaseName = $"2026.{_release}";
        opts.Projections.Add(new TallyProjection($"release {version}") { Version = version }.KeepingWhicheverIsServed(),
            ProjectionLifecycle.Async);
    });

    // Without a daemon, as a pod does that starts next to the others
    private async Task<Tally> read(params ProjectionVersionSelector[] versions)
    {
        await using var session = theStore.QuerySession(Reading(versions));
        return await session.LoadAsync<Tally>(_stream);
    }

    private async Task promote(uint version)
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Until(theStore, "Tally", version, ProjectionRolloutState.Promoted);
        await daemon.StopAllAsync();
    }

    [Fact]
    public async Task three_releases_with_the_same_line()
    {
        StoreOptions(opts => opts.Projections.Add(new TallyProjection("release 1").KeepingWhicheverIsServed(),
            ProjectionLifecycle.Async));
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();
        (await read()).WrittenBy.ShouldBe("release 1");

        deploy(2);
        (await read()).WrittenBy.ShouldBe("release 1");
        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => read(ProjectionVersionSelector.New("Tally")));

        // It finds the new version incomplete, and builds on
        restart(2);
        (await read()).WrittenBy.ShouldBe("release 1");
        await promote(2);

        // This process has decided already. Who can use either version doesn't have to wait
        (await read()).WrittenBy.ShouldBe("release 1");
        (await read(ProjectionVersionSelector.NewestReady("Tally"))).WrittenBy.ShouldBe("release 2");

        // Neither does one that restarts, because the others still read version 1 and somebody has to run it
        restart(2);
        (await read()).WrittenBy.ShouldBe("release 1");
        theStore.Options.Projections.AllShards().Count.ShouldBe(2);

        // The next release serves version 2, and doesn't run version 1
        deploy(2);
        (await read()).WrittenBy.ShouldBe("release 2");
        (await read(ProjectionVersionSelector.New("Tally"))).WrittenBy.ShouldBe("release 2");
        theStore.Options.Projections.AllShards().Select(x => x.Name.Identity).ShouldBe(["Tally:V2:All"]);

        await Append(_stream, new Counted(4));
        await CatchUp();
        (await read()).Total.ShouldBe(7);
        (await Scalar($"select data ->> 'Total' from {SchemaName}.mt_doc_tally")).ShouldBe("3");

        // The same line keeps version 2 now
        deploy(3);
        (await read()).WrittenBy.ShouldBe("release 2");
        await promote(3);
        deploy(3);
        (await read()).WrittenBy.ShouldBe("release 3");
        (await read()).Total.ShouldBe(7);
    }

    [Fact]
    public async Task the_line_is_added_long_after_the_version()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();

        deploy(1);
        (await read()).WrittenBy.ShouldBe("release 1");
        theStore.Options.Projections.AllShards().Count.ShouldBe(1);

        deploy(2);
        (await read()).WrittenBy.ShouldBe("release 1");
        theStore.Options.Projections.AllShards().Select(x => x.Name.Version).Order().ShouldBe([1u, 2u]);
    }

    [Fact]
    public async Task the_next_release_waits_until_the_one_before_it_is_done()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();
        deploy(2);
        await read();

        deploy(3);
        var e = await Should.ThrowAsync<ProjectionVersionNotServedException>(() => read());
        e.ServedVersion.ShouldBe(1u);
        await Should.ThrowAsync<ProjectionVersionNotServedException>(async () => await theStore.BuildProjectionDaemonAsync());

        // With the build that can't start
        (await theStore.Advanced.ProjectionRollouts.FindConflictsAsync()).Count.ShouldBe(1);
        await theStore.Advanced.ProjectionRollouts.AbandonAsync("Tally", 2);

        deploy(3);
        (await read()).WrittenBy.ShouldBe("release 1");
    }

    [Fact]
    public async Task looking_for_it_creates_nothing()
    {
        StoreOptions(opts => opts.DatabaseSchemaName = SchemaName);
        await theStore.Advanced.Clean.CompletelyRemoveAllAsync();

        deploy(2);
        (await List($"select table_name from information_schema.tables where table_schema = '{SchemaName}'")).ShouldBeEmpty();
        (await List($"select sequence_name from information_schema.sequences where sequence_schema = '{SchemaName}'")).ShouldBeEmpty();
    }

    private static IHostBuilder unreachable() => Host.CreateDefaultBuilder()
        .ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.Connection(Unreachable);
            opts.DisableNpgsqlLogging = true;
            opts.Projections.Add(new TallyProjection("release 2") { Version = 2 }.KeepingWhicheverIsServed(),
                ProjectionLifecycle.Async);
        }));

    [Fact]
    public async Task an_application_that_cannot_reach_the_database_does_not_start()
    {
        using var host = unreachable().Build();
        (await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync()))
            .Message.ShouldContain("It is not known which version of projection 'Tally' is served here");
    }

    [Fact]
    public void generating_code_needs_no_database()
    {
        var before = DynamicCodeBuilder.WithinCodegenCommand;
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = unreachable().Build();
            var store = (DocumentStore)host.Services.GetRequiredService<IDocumentStore>();
            store.Options.Projections.AllShards().Select(x => x.Name.Identity).ShouldBe(["Tally:V2:All"]);
            foreach (var collection in host.Services.GetServices<ICodeFileCollection>())
            {
                collection.BuildFiles().ShouldNotBeNull();
            }
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = before;
        }
    }
}
