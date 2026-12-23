using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: an application that dropped the version that is being served does not start
/// </summary>
public class removing_the_prior_version: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    // Version 1 is served, and version 2 was registered next to it but did not process anything
    private async Task startRelease2()
    {
        Release1();
        await Append(_stream, new Counted(1), new Counted(2));
        await CatchUp();

        using var host = await startHost(x => x.Projections.Add(
            new TallyProjection("release 2") { Version = 2 }.Keeping(1), ProjectionLifecycle.Async));
        await host.StopAsync();
    }

    private Task<IHost> startHost(Action<StoreOptions> configure) => Host.CreateDefaultBuilder()
        .ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName;
            opts.DisableNpgsqlLogging = true;
            configure(opts);
        }))
        .StartAsync();

    private static void version2Alone(StoreOptions opts) =>
        opts.Projections.Add(new TallyProjection("release 3") { Version = 2 }, ProjectionLifecycle.Async);

    [Fact]
    public async Task too_early()
    {
        await startRelease2();

        var e = await Should.ThrowAsync<ProjectionVersionNotServedException>(() => startHost(version2Alone));
        e.ProjectionName.ShouldBe("Tally");
        e.Version.ShouldBe(2u);
        e.ServedVersion.ShouldBe(1u);
        e.Message.ShouldContain("Put KeepPriorVersion(1) back");

        // Without a host the daemon is what starts
        NextRelease(version2Alone);
        await Should.ThrowAsync<ProjectionVersionNotServedException>(async () => await theStore.BuildProjectionDaemonAsync());
    }

    [Fact]
    public async Task when_the_new_version_has_caught_up()
    {
        await startRelease2();
        Release2();
        await CatchUp();

        // Nothing asked whether version 2 is ready before this release starts
        using var host = await startHost(version2Alone);
        await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.LoadAsync<Tally>(_stream)).WrittenBy.ShouldBe("release 2");
        await host.StopAsync();
    }

    [Fact]
    public async Task rolling_back_to_the_prior_version()
    {
        await startRelease2();

        using (var host = await startHost(opts =>
                   opts.Projections.Add(new TallyProjection("release 1"), ProjectionLifecycle.Async)))
        {
            await host.StopAsync();
        }

        // And forward again
        using (var host = await startHost(opts => opts.Projections.Add(
                   new TallyProjection("release 2") { Version = 2 }.Keeping(1), ProjectionLifecycle.Async)))
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task giving_up_on_a_version_that_never_caught_up()
    {
        await startRelease2();

        // Not without saying so, because version 2 may be hours on its way
        (await waitsFor(3, 1)).ShouldBe(2u);

        Release2();
        (await theStore.Advanced.ProjectionRollouts.AbandonAsync("Tally")).ShouldBeTrue();
        (await waitsFor(3, 1)).ShouldBeNull();

        // Neither version 3 nor version 2 is complete
        (await waitsFor(4, 3)).ShouldBe(3u);
        await Should.ThrowAsync<ProjectionVersionNotServedException>(() => startHost(opts => opts.Projections.Add(
            new TallyProjection("release 4") { Version = 4 }.Keeping(2), ProjectionLifecycle.Async)));
    }

    // What a release with this version waits for. It starts either way, and serves version 1
    private async Task<uint?> waitsFor(uint version, uint prior)
    {
        using var host = await startHost(opts => opts.Projections.Add(
            new TallyProjection($"release {version}") { Version = version }.Keeping(prior), ProjectionLifecycle.Async));
        var rollouts = ((DocumentStore)host.Services.GetRequiredService<IDocumentStore>()).Advanced.ProjectionRollouts;
        rollouts.ServedVersionOf("Tally").ShouldBe(1u);
        var waiting = (await rollouts.AllAsync()).Single(x => x.Version == version).WaitsForVersion;
        await host.StopAsync();
        return waiting;
    }

    [Fact]
    public async Task a_version_that_never_had_a_prior_version_next_to_it()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();

        using var host = await startHost(version2Alone);
        await host.StopAsync();
    }
}
