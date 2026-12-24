using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Storage;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: one tenant that can't be built doesn't have to keep the new version from taking over for the others
/// </summary>
public class going_on_without_a_tenant: HandoverContext
{
    private const string Stuck = "stuck";

    private DocumentStore node(uint version, uint? prior = null) => Node(version, prior, opts =>
    {
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Events.UseTenantPartitionedEvents = true;
        opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        opts.Projections.Errors.SkipApplyErrors = false;
    });

    private async Task<int> read(DocumentStore store, string tenant)
    {
        await using var session = store.QuerySession(tenant);
        return (await session.LoadAsync<Tally>(Stream))?.Total ?? 0;
    }

    private static async Task<ProjectionRollout> until(DocumentStore store, Func<ProjectionRollout, bool> condition)
    {
        ProjectionRollout rollout = null;
        for (var i = 0; i < 300; i++)
        {
            rollout = (await store.Advanced.ProjectionRollouts.AllAsync()).Single(x => x.Version == 2);
            if (condition(rollout)) return rollout;
            await Task.Delay(100);
        }

        throw new TimeoutException($"Still {rollout}: {string.Join("; ", rollout!.WaitingFor)} {string.Join("; ", rollout.Exemptions)}");
    }

    [Fact]
    public async Task the_others_get_the_new_version()
    {
        var token = TestContext.Current.CancellationToken;
        var writer = node(1);
        foreach (var tenant in new[] { "fine", Stuck })
        {
            await writer.Advanced.AddMartenManagedTenantsAsync(token, tenant);
            await Append(writer, 10, tenant);
        }

        // Which the first version is past already when the code changes
        await using (var session = writer.LightweightSession(Stuck))
        {
            session.Events.Append(Stream, new Counted(99));
            await session.SaveChangesAsync(token);
        }

        await Append(writer, 5, Stuck);
        await CatchUp(writer);

        BreaksOn = 99;
        var both = node(2, 1);
        var rollouts = both.Advanced.ProjectionRollouts;
        using (await Run(both))
        {
            // Only that one is in the way, once the other one is done
            var waiting = await until(both, x => x.WaitingFor.Any(y =>
                y.Detail?.StartsWith("1 of 2 shards: Ledger:V2:All:stuck (") == true && y.Detail.Contains("not running")));
            waiting.State.ShouldBe(ProjectionRolloutState.Building);
            waiting.WaitingFor.ShouldHaveSingleItem();

            (await rollouts.ExemptAsync("Ledger", 2, Stuck, null, token)).ShouldBeTrue();
            var promoted = await until(both, x => x.State == ProjectionRolloutState.Promoted && x.Exemptions.Any(y => y.Behind > 0));
            promoted.Exemptions.ShouldHaveSingleItem().TenantId.ShouldBe(Stuck);

            // Nothing changes for this one, and the other one has gone over
            await Append(writer, 5, Stuck);
            await Append(writer, 5, "fine");
            await EveryEventHadItsSideEffectsOnce();
            (await read(both, Stuck)).ShouldBe(119);
            (await Numbers($"select seq from {Schema}.ledger where tenant = '{Stuck}' and version = 2")).ShouldBeEmpty();
            (await Numbers($"select seq from {Schema}.ledger where tenant = 'fine' and version = 2")).Length.ShouldBe(5);
        }

        await both.DisposeAsync();

        // The next release serves what there is
        var alone = node(2);
        using (await Run(alone))
        {
            await Append(writer, 5, "fine");
            await Append(writer, 5, Stuck);
            await until(alone, x => x.State == ProjectionRolloutState.Retired);
            (await read(alone, Stuck)).ShouldBeLessThan(119);
        }

        (await alone.Advanced.ProjectionRollouts.AllAsync(token)).Single().Exemptions.ShouldHaveSingleItem();
        await alone.DisposeAsync();

        // Until somebody corrects the code
        BreaksOn = null;
        var corrected = node(2);
        using var last = await Run(corrected);
        for (var i = 0; i < 300 && (await corrected.Advanced.ProjectionRollouts.AllAsync(token)).Count > 0; i++) await Task.Delay(100, token);

        // Nothing is left to say about this version
        (await corrected.Advanced.ProjectionRollouts.AllAsync(token)).ShouldBeEmpty();
        await EveryEventHadItsSideEffectsOnce();
        (await read(corrected, Stuck)).ShouldBe(124);
        (await Numbers($"select seq from {Schema}.ledger where tenant = '{Stuck}' and version = 2")).Length.ShouldBe(5);
    }
}
