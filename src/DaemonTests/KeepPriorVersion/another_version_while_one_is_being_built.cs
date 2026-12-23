using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: a release can always go out, also when it has yet another version while one is still being built
/// </summary>
public class another_version_while_one_is_being_built: KeepPriorVersionContext
{
    private const uint WhicheverIsServed = 0;

    private readonly Guid _stream = Guid.NewGuid();
    private int _release;

    private void deploy(uint version, uint prior)
    {
        _release++;
        NextRelease(opts =>
        {
            opts.Projections.ReleaseName = $"2026.{_release}";
            var projection = new TallyProjection($"release {version}") { Version = version };
            opts.Projections.Add(
                prior == WhicheverIsServed ? projection.KeepingWhicheverIsServed() : projection.Keeping(prior),
                ProjectionLifecycle.Async);
        });
    }

    private async Task<Tally> read()
    {
        await using var session = theStore.QuerySession();
        return await session.LoadAsync<Tally>(_stream);
    }

    private async Task<ProjectionRollout> rolloutOf(uint version)
        => (await theStore.Advanced.ProjectionRollouts.AllAsync()).Single(x => x.Version == version);

    // Version 2 is on its way, and the application with it stopped
    private async Task startWithVersion2()
    {
        Release1();
        await Append(_stream, new Counted(1));
        await CatchUp();
        deploy(2, 1);
        (await read()).WrittenBy.ShouldBe("release 1");
        await theStore.Advanced.ProjectionRollouts.StopWatchingAsync();
        (await rolloutOf(2)).State.ShouldBe(ProjectionRolloutState.Building);
    }

    [Theory]
    [InlineData(WhicheverIsServed)]
    [InlineData(2u)]
    [InlineData(1u)]
    public async Task it_starts_and_waits_until_the_other_one_is_done(uint prior)
    {
        await startWithVersion2();

        deploy(3, prior);
        (await theStore.Advanced.ProjectionRollouts.FindConflictsAsync()).ShouldBeEmpty();
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            daemon.CurrentAgents().Select(x => x.Name.Identity).ShouldBe(["Tally:All"]);

            // Everything goes on as it was
            await Append(_stream, new Counted(2));
            await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(20));
            var tally = await read();
            (tally.Total, tally.WrittenBy).ShouldBe((3, "release 3"));

            var waiting = await rolloutOf(3);
            (waiting.State, waiting.WaitsForVersion).ShouldBe((ProjectionRolloutState.Held, 2u));
            var paused = await rolloutOf(2);
            (paused.State, paused.IsPaused).ShouldBe((ProjectionRolloutState.Building, true));
            await daemon.StopAllAsync();
        }

        (await List($"select name from {SchemaName}.mt_event_progression where name like 'Tally:V3%'")).ShouldBeEmpty();
        await theStore.Advanced.ProjectionRollouts.StopWatchingAsync();

        // The release with version 2 comes back and completes it
        deploy(2, 1);
        (await read()).Total.ShouldBe(3);
        await promote(2);

        deploy(3, prior == 1 ? 2 : prior);
        (await read()).WrittenBy.ShouldBe("release 2");
        await promote(3);
    }

    [Theory]
    [InlineData(WhicheverIsServed)]
    [InlineData(2u)]
    [InlineData(1u)]
    public async Task it_takes_the_place_of_one_that_is_given_up_without_a_restart(uint prior)
    {
        await startWithVersion2();
        deploy(3, prior);
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await theStore.Advanced.ProjectionRollouts.AbandonAsync("Tally", 2);
        await theStore.Advanced.ProjectionRollouts.RefreshAsync();
        await daemon.StartAllAsync();
        await Until(theStore, "Tally", 3, ProjectionRolloutState.Promoted);
        await daemon.StopAllAsync();
        (await rolloutOf(3)).PriorVersion.ShouldBe(1u);
        (await read()).Total.ShouldBe(1);
    }

    private async Task promote(uint version)
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await Until(theStore, "Tally", version, ProjectionRolloutState.Promoted);
        await daemon.StopAllAsync();
        await theStore.Advanced.ProjectionRollouts.StopWatchingAsync();
    }
}
