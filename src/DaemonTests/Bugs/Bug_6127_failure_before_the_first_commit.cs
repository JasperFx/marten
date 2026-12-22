using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.Progress;
using Marten.Storage;
using Marten.Subscriptions;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.Bugs;

public record EarlyPauseWeighed(bool Poison);

public class EarlyFailingSubscription: SubscriptionBase
{
    public EarlyFailingSubscription()
    {
        Name = "EarlyFailing";
    }

    public bool Fails { get; set; } = true;

    public List<long> Processed { get; } = new();

    public override Task<IChangeListener> ProcessEventsAsync(EventRange page, ISubscriptionController controller,
        IDocumentOperations operations, CancellationToken cancellationToken)
    {
        if (Fails) throw new InvalidOperationException("Not today");

        Processed.AddRange(page.Events.Select(x => x.Sequence));
        return Task.FromResult(NullChangeListener.Instance);
    }
}

/// <summary>
///     marten#6127: a shard that fails before its first commit has no progression row, so its failure was written
///     nowhere. It now gets a row at the position it started from, which leaves where it starts next time alone.
///     The store-agnostic facts moved to the shared ExtendedProgressionCompliance (jasperfx#1470); the from-present
///     subscription facts stay here, because the shared registration cannot set a subscription's start position.
/// </summary>
public class Bug_6127_failure_before_the_first_commit: OneOffConfigurationsContext
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<ShardState?> progressionAsync(string shard)
    {
        return (await theStore.Storage.Database.AllProjectionProgress(Token)).SingleOrDefault(x => x.ShardName == shard);
    }

    private async Task<ShardState> waitForTheFailureAsync(string shard)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (true)
        {
            var state = await progressionAsync(shard);
            if (state?.Failure != null) return state;

            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, $"The failure of {shard} was never written");
            await Task.Delay(100.Milliseconds(), Token);
        }
    }

    [Fact]
    public async Task a_from_present_subscription_that_fails_before_its_first_commit_starts_from_present_after_a_restart()
    {
        var subscription = new EarlyFailingSubscription();
        subscription.Options.SubscribeFromPresent();

        StoreOptions(opts => opts.Events.Subscribe(subscription));
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), Token);

        // Started on an empty store, so "present" is 0 and the subscription has no row
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();

            await appendAsync(2);

            var state = await waitForTheFailureAsync("EarlyFailing:All");
            state.Sequence.ShouldBe(0);

            await daemon.StopAllAsync();
        }

        subscription.Fails = false;

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();

            await appendAsync(1);
            await theStore.WaitForNonStaleProjectionDataAsync(30.Seconds());

            await daemon.StopAllAsync();
        }

        // Only the event appended after the restart: it started from the present (2), not from the row at 0
        subscription.Processed.ShouldBe([3L]);
        (await progressionAsync("EarlyFailing:All")).ShouldNotBeNull().Sequence.ShouldBe(3);
    }

    [Fact]
    public async Task a_from_present_subscription_keeps_its_present_mark_when_it_fails_before_its_first_commit()
    {
        var subscription = new EarlyFailingSubscription();
        subscription.Options.SubscribeFromPresent();

        StoreOptions(opts => opts.Events.Subscribe(subscription));
        await theStore.Storage.Database.EnsureStorageExistsAsync(typeof(IEvent), Token);

        await appendAsync(3);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await appendAsync(1);

        var state = await waitForTheFailureAsync("EarlyFailing:All");
        state.Sequence.ShouldBe(3);

        await daemon.StopAllAsync();
    }

    private async Task appendAsync(int count)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), Enumerable.Range(0, count).Select(_ => (object)new EarlyPauseWeighed(false)).ToArray());
        await session.SaveChangesAsync(Token);
    }
}
