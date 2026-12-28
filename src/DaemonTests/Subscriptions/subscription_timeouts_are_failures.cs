#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Daemon.Coordination;
using Marten.Subscriptions;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace DaemonTests.Subscriptions;

/// <summary>
/// A subscription that calls another service will sooner or later see <see cref="HttpClient" /> time out, and
/// HttpClient reports its own timeout as a <see cref="TaskCanceledException" />. Nobody asked the shard to stop,
/// so that is a failure like any other: the shard has to report it, and the page has to be delivered again.
/// </summary>
/// <remarks>
/// marten#6056 / jasperfx#1549: JasperFx's <c>SubscriptionExecutionBase.executeRange</c> used to catch every
/// <see cref="OperationCanceledException" /> without looking at its own token, so the timeout was dropped: no log, no
/// pause, no progress. Fixed in JasperFx 3.40.0. That the shard pauses as a transient failure is the shared
/// <c>SubscriptionCompliance.a_timeout_inside_the_subscription_pauses_the_shard_as_a_transient_failure</c> fact
/// (marten#6501); what stays here is that Marten's own coordinator delivers the failed page again. Each case runs an
/// ordinary exception through the same steps as a control.
/// </remarks>
public class subscription_timeouts_are_failures: OneOffConfigurationsContext
{
    private const string ShardIdentity = "CallsRemoteService:All";

    public enum FailureKind
    {
        OrdinaryException,
        HttpClientTimeout
    }

    /// <summary>
    /// Fails its first page in the requested way, and handles every page after that.
    /// </summary>
    private sealed class CallsRemoteService: SubscriptionBase
    {
        private readonly FailureKind _kind;
        private readonly List<long> _handled = new();
        private int _attempts;

        public CallsRemoteService(FailureKind kind)
        {
            _kind = kind;
            Name = "CallsRemoteService";
        }

        public int Attempts => Volatile.Read(ref _attempts);

        public Exception? Thrown { get; private set; }

        public bool DaemonTokenWasCancelled { get; private set; }

        public long[] Handled
        {
            get
            {
                lock (_handled) return _handled.ToArray();
            }
        }

        public override async Task<IChangeListener> ProcessEventsAsync(EventRange page,
            ISubscriptionController controller, IDocumentOperations operations, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                try
                {
                    await failAsync(cancellationToken);
                }
                catch (Exception e)
                {
                    DaemonTokenWasCancelled = cancellationToken.IsCancellationRequested;
                    Thrown = e;
                    throw;
                }
            }

            lock (_handled) _handled.AddRange(page.Events.Select(x => x.Sequence));

            return NullChangeListener.Instance;
        }

        private async Task failAsync(CancellationToken cancellationToken)
        {
            if (_kind == FailureKind.OrdinaryException)
            {
                throw new InvalidOperationException("The remote service said no");
            }

            // Accepts the connection and never answers, so this is HttpClient's own timeout
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var client = new HttpClient { Timeout = 250.Milliseconds() };
            await client.GetAsync($"http://127.0.0.1:{port}/", cancellationToken);
        }
    }

    private async Task<CallsRemoteService> configureAsync(FailureKind kind)
    {
        var subscription = new CallsRemoteService(kind);

        StoreOptions(opts =>
        {
            opts.Projections.AsyncMode = DaemonMode.Solo;
            opts.Projections.LeadershipPollingTime = 100;
            opts.Projections.AgentPauseTime = 100.Milliseconds();
            opts.Projections.HealthCheckPollingTime = 250.Milliseconds();
            opts.Projections.Subscribe(subscription);
        });

        await theStore.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        return subscription;
    }

    private async Task appendFiveEventsAsync()
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(),
            Enumerable.Range(0, 5).Select(object (_) => new EventSourcingTests.Aggregation.AEvent()).ToArray());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<bool> waitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        return condition();
    }

    private static async Task theFirstPageHasFailedAsync(CallsRemoteService subscription, FailureKind kind)
    {
        (await waitUntilAsync(() => subscription.Thrown != null, 15.Seconds()))
            .ShouldBeTrue("The subscription was never handed its first page");

        // Guards the test itself: this must be the client's timeout, not the daemon shutting the shard down
        subscription.DaemonTokenWasCancelled.ShouldBeFalse();

        if (kind == FailureKind.HttpClientTimeout)
        {
            subscription.Thrown.ShouldBeOfType<TaskCanceledException>()
                .InnerException.ShouldBeOfType<TimeoutException>();
        }
    }

    [Theory]
    [InlineData(FailureKind.OrdinaryException)]
    [InlineData(FailureKind.HttpClientTimeout)]
    public async Task the_failed_page_is_delivered_again(FailureKind kind)
    {
        var subscription = await configureAsync(kind);
        await appendFiveEventsAsync();

        await using var coordinator =
            new ProjectionCoordinator(theStore, NullLogger<ProjectionCoordinator>.Instance);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            await theFirstPageHasFailedAsync(subscription, kind);

            // The page in flight when the call timed out, then one that arrives afterwards
            await appendFiveEventsAsync();
            await waitUntilAsync(() => subscription.Handled.Contains(10) && subscription.Handled.Contains(1), 10.Seconds());

            var progress = await theStore.Advanced.ProjectionProgressFor(new ShardName("CallsRemoteService", "All", 1),
                token: TestContext.Current.CancellationToken);
            var status = coordinator.DaemonForMainDatabase().StatusFor(ShardIdentity);

            subscription.Handled.Distinct().Order().ToArray().ShouldBe(
                Enumerable.Range(1, 10).Select(x => (long)x).ToArray(),
                $"Shard status is {status}, stored progress is {progress}, after {subscription.Attempts} page(s)");
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }
}
