using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using Marten;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

// marten#6270 regression: an async composite projection with no saved progress, started over events that already
// exist, catches up through the single-pass composite replay in CatchUp mode, which rightly raises no side effects
// for those historical events (#4729). When the replay finished, the shard went on in CatchUp instead of returning
// to Continuous, so RaiseSideEffects stopped publishing for every event appended afterwards, silently, until the
// shard restarted. The documents were still projected correctly.
public class composite_side_effects_resume_after_startup_replay: DaemonContext
{
    public composite_side_effects_resume_after_startup_replay(ITestOutputHelper output): base(output)
    {
    }

    [Fact]
    public async Task side_effects_fire_for_events_appended_after_the_startup_replay()
    {
        var outbox = new RecordingMessageOutbox();

        StoreOptions(opts =>
        {
            opts.Events.MessageOutbox = outbox;

            opts.Projections.CompositeProjectionFor("StartupReplayComposite", c =>
            {
                c.Add<CsCounterProjection>(stageNumber: 1);
                c.Add<CsNoticeProjection>(stageNumber: 2);
            });
        }, true);

        await theStore.Advanced.Clean.DeleteAllDocumentsAsync(TestContext.Current.CancellationToken);
        await theStore.Advanced.Clean.DeleteAllEventDataAsync(TestContext.Current.CancellationToken);

        // Events exist before the daemon starts, and the composite has no progress yet
        await appendStreamsAsync(5);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        (await theSession.Query<CsNotice>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(5);

        // Appended once the startup replay has finished: these must raise side effects
        var appendedAfterStartup = await appendStreamsAsync(3);
        await daemon.WaitForNonStaleData(30.Seconds());

        (await theSession.Query<CsNotice>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(8);

        var noticed = outbox.PublishedMessages.OfType<CsNoticed>().Select(x => x.Id).ToList();
        noticed.Where(appendedAfterStartup.Contains).Distinct().Count().ShouldBe(3);

        await daemon.StopAllAsync();
    }

    private async Task<List<Guid>> appendStreamsAsync(int count)
    {
        var ids = new List<Guid>();
        await using var session = theStore.LightweightSession();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            session.Events.StartStream<CsCounter>(id, new CsLeg(), new CsLeg());
        }

        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return ids;
    }
}
