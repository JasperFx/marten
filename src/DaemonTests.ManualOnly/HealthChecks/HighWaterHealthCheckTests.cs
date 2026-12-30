using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaemonTests.TestingSupport;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events.Aggregation;
using Marten.Events.Daemon;
using Marten.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using NSubstitute;
using Shouldly;
using Xunit;
using static Marten.Events.Daemon.HighWaterHealthCheckExtensions;

namespace DaemonTests.ManualOnly.HealthChecks;

public record HwFakeEvent();

public class HwFakeStream { public Guid Id { get; set; } }

public partial class HwFakeProjection: SingleStreamProjection<HwFakeStream, Guid>
{
    public void Apply(HwFakeEvent @event, HwFakeStream projection) { }
}

public class HighWaterHealthCheckTests: DaemonContext
{
    private FakeHealthCheckBuilderStub _builder = new();
    private readonly TimeProvider _timeProvider = Substitute.For<TimeProvider>();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly HighWaterStateTracker _tracker = new();

    public HighWaterHealthCheckTests(ITestOutputHelper output): base(output)
    {
        _output = output;
        _timeProvider.GetUtcNow().Returns(_now);
    }

    private HighWaterHealthCheck buildCheck(TimeSpan? staleThreshold = null, long minimumGap = 1,
        bool autoRestart = false, IProjectionCoordinator? coordinator = null,
        Func<IMartenDatabase, bool>? databaseFilter = null, bool includeExternallyManaged = false,
        Func<IServiceProvider, IMartenDatabase, bool>? scopedDatabaseFilter = null,
        Action<ServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        if (coordinator != null)
        {
            services.AddSingleton(coordinator);
        }

        configure?.Invoke(services);

        return new(theStore,
            new HighWaterHealthCheckSettings(staleThreshold ?? 30.Seconds(), minimumGap, autoRestart, databaseFilter,
                includeExternallyManaged, scopedDatabaseFilter), _timeProvider,
            _tracker, services.BuildServiceProvider());
    }

    private async Task appendEventsAsync(int count)
    {
        await using var session = theStore.LightweightSession();
        var stream = Guid.NewGuid();
        for (var i = 0; i < count; i++)
        {
            session.Events.Append(stream, new HwFakeEvent());
        }

        await session.SaveChangesAsync();
    }

    private Task seedHighWaterMarkAsync(long sequence) => seedProgressionRowAsync("HighWaterMark", sequence);

    // Seeds an arbitrary progression row (store-global "HighWaterMark" or a per-tenant
    // "HighWaterMark:<tenant>" row). A tenant's row is written only when its mark advances, so an old
    // last_updated is what a quiet tenant looks like (jasperfx#1582).
    private async Task seedProgressionRowAsync(string name, long sequence, DateTimeOffset? lastUpdated = null)
    {
        var stamp = lastUpdated is { } at ? $"'{at:O}'::timestamptz" : "now()";
        var sql =
            $"insert into {theStore.Events.DatabaseSchemaName}.mt_event_progression (name, last_seq_id, last_updated) " +
            $"values ('{name}', {sequence}, {stamp}) " +
            "on conflict (name) do update set last_seq_id = excluded.last_seq_id, last_updated = excluded.last_updated";
        await theSession.ExecuteAsync(new NpgsqlCommand(sql));
    }

    // A coordinator whose daemon runs one shard and last completed a poll cycle at the given time. jasperfx#1582:
    // that time, and not the row's last_updated, is what the per-tenant rows are judged by.
    private static IProjectionCoordinator runningDaemon(DateTimeOffset? lastPolledAt, int agents = 1)
    {
        var daemon = Substitute.For<IProjectionDaemon>();
        daemon.HighWaterLastPolledAt.Returns(lastPolledAt);
        daemon.CurrentAgents().Returns(Enumerable.Range(0, agents).Select(_ => Substitute.For<ISubscriptionAgent>())
            .ToArray());

        return new StubCoordinator(() => daemon);
    }

    private class StubCoordinator(Func<IProjectionDaemon> daemon): IProjectionCoordinator
    {
        public IProjectionDaemon DaemonForMainDatabase() => daemon();
        public ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier) => new(daemon());
        public ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync() => new([daemon()]);
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---- registration --------------------------------------------------------------------

    [Fact]
    public void registers_settings_timeprovider_tracker_and_check()
    {
        _builder = new();
        _builder.AddMartenHighWaterHealthCheck(30.Seconds());

        _builder.Services.ShouldContain(x => x.ServiceType == typeof(HighWaterHealthCheckSettings));
        _builder.Services.ShouldContain(x => x.ServiceType == typeof(TimeProvider));
        _builder.Services.ShouldContain(x => x.ServiceType == typeof(HighWaterStateTracker));

        var services = _builder.Services.BuildServiceProvider();
        services.GetServices<HealthCheckRegistration>()
            .ShouldContain(reg => reg.Name == nameof(HighWaterHealthCheck));
    }

    // ---- gating and the sequence-gap signal ----------------------------------------------

    // jasperfx#1532: the gates (no async projections, daemon mode), the sequence-gap signal (caught up, the grace
    // window, stuck past the threshold, a mark that moved) and the auto-restart are the shared HighWaterMarkHealthCheck's
    // now, pinned by ProjectionLagHealthCheckCompliance and JasperFx's unit tests. What stays here is Marten's own
    // reading of its rows: the per-tenant poll times, the heartbeat column it never reads, its database filters and
    // its ExternallyManaged opt-in.

    // ---- per-tenant poll-cycle signal (marten#4986, revised by marten#5174 and jasperfx#1582) ---

    // marten#5174: the ExtendedProgression `heartbeat` column is never written for high-water rows
    // (ExtendedProgressionWriter.OnNext drops HighWaterMark states outright), so the check no longer
    // reads it. For per-tenant rows the per-cycle signal is HighWaterLastPolledAt of the daemon in this process.
    // The same against a daemon that really runs: idle_tenants_and_the_high_water_health_check.

    [Fact]
    public async Task healthy_when_the_per_tenant_poll_is_fresh_even_though_the_mark_is_behind()
    {
        // A fresh poll cycle means the agent is alive, so a per-tenant mark sitting behind the latest
        // event is NOT unhealthy.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedProgressionRowAsync("HighWaterMark:acme", 1, _now.AddHours(-1));

        var result = await buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(-5))).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task unhealthy_when_the_per_tenant_poll_is_stale_even_though_the_mark_is_caught_up()
    {
        // A stale poll cycle means the loop stopped cycling. This trips even when the mark is fully
        // caught up — the case the store-global gap heuristic is blind to.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        var stats = await theStore.Advanced.FetchEventStoreStatistics(token: TestContext.Current.CancellationToken);
        await seedProgressionRowAsync("HighWaterMark:acme", stats.EventSequenceNumber, _now.AddSeconds(-90));

        var result = await buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(-90))).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task the_extended_progression_heartbeat_column_is_never_consulted()
    {
        // The pin for marten#5174. With ExtendedProgression on and a heartbeat that is *fresh*, a
        // store-global mark stuck behind the latest event must still be caught by the gap heuristic --
        // proving the check no longer defers to a column the daemon does not write. (Before this change
        // the fresh heartbeat short-circuited the whole assessment.)
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
            x.Events.EnableExtendedProgressionTracking = true;
        });
        await appendEventsAsync(20);
        await seedProgressionRowAsync("HighWaterMark", 1);
        await theSession.ExecuteAsync(new NpgsqlCommand(
            $"update {theStore.Events.DatabaseSchemaName}.mt_event_progression set heartbeat = '{_now:O}'::timestamptz where name = 'HighWaterMark'"));

        var check = buildCheck(30.Seconds());

        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Healthy);

        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Unhealthy);
    }

    // ---- database scoping (marten#4991) --------------------------------------------------

    [Fact]
    public async Task database_filter_excluding_the_database_reports_healthy_despite_stuck_mark()
    {
        // marten#4991: a predicate that excludes this node's non-owned databases must stop the check
        // from probing (and asserting on) them at all — even a hard-stuck mark stays Healthy.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedHighWaterMarkAsync(1);

        var check = buildCheck(30.Seconds(), databaseFilter: _ => false);

        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);

        // still Healthy well past the staleness threshold, because the database is never probed
        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task database_filter_including_the_database_still_detects_stuck_mark()
    {
        // The complementary case: a predicate that includes the database behaves exactly like no filter.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedHighWaterMarkAsync(1);

        var check = buildCheck(30.Seconds(), databaseFilter: _ => true);

        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);

        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    // ---- provider-aware database scoping (marten#5061) -----------------------------------

    // Stands in for the runtime-owned ownership state that the plain databaseFilter closure cannot
    // reach: on the reporter's system this is IWolverineRuntime.Agents.AllLocallyOwnedDatabaseIds(),
    // which changes as Wolverine rebalances agents over the node's lifetime.
    private sealed class FakeOwnershipRegistry
    {
        public bool OwnsEverything { get; set; }
    }

    [Fact]
    public async Task scoped_database_filter_excluding_the_database_reports_healthy_despite_stuck_mark()
    {
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedHighWaterMarkAsync(1);

        var check = buildCheck(30.Seconds(),
            scopedDatabaseFilter: (services, _) =>
                services.GetRequiredService<FakeOwnershipRegistry>().OwnsEverything,
            configure: services => services.AddSingleton(new FakeOwnershipRegistry { OwnsEverything = false }));

        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Healthy);

        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task scoped_database_filter_is_re_evaluated_on_every_probe()
    {
        // The whole point of marten#5061: ownership is runtime state. A node that does not own the
        // database at probe 1 but does at probe 2 must start asserting on it without re-registration.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedHighWaterMarkAsync(1);

        var ownership = new FakeOwnershipRegistry { OwnsEverything = false };
        var check = buildCheck(30.Seconds(),
            scopedDatabaseFilter: (services, _) =>
                services.GetRequiredService<FakeOwnershipRegistry>().OwnsEverything,
            configure: services => services.AddSingleton(ownership));

        // Not owned yet, and well past the staleness threshold: not our problem.
        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Healthy);

        // The agent gets assigned here. First probe under ownership establishes the stuck-mark
        // reading; the gap heuristic then needs a full staleness window at the same mark.
        ownership.OwnsEverything = true;
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Healthy);

        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(120));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status
            .ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public void scoped_overload_registers_the_settings_through_a_factory_carrying_the_filter()
    {
        _builder = new();
        _builder.AddMartenHighWaterHealthCheck(
            (_, database) => database.Identifier == "owned",
            staleThreshold: 30.Seconds(),
            includeExternallyManaged: true);

        var services = _builder.Services.BuildServiceProvider();
        var settings = services.GetRequiredService<HighWaterHealthCheckSettings>();

        settings.DatabaseFilter.ShouldBeNull();
        settings.ScopedDatabaseFilter.ShouldNotBeNull();
        settings.IncludeExternallyManaged.ShouldBeTrue();

        // The registration must be a factory, not a pre-built instance — that is what makes
        // overriding the settings a supported extension point (marten#5061 suggestion 3).
        _builder.Services.ShouldContain(x =>
            x.ServiceType == typeof(HighWaterHealthCheckSettings) && x.ImplementationFactory != null);

        services.GetServices<HealthCheckRegistration>()
            .ShouldContain(reg => reg.Name == nameof(HighWaterHealthCheck));
    }

    // ---- ExternallyManaged gate (marten#4991) --------------------------------------------

    [Fact]
    public async Task healthy_under_externally_managed_by_default_even_if_per_tenant_poll_stale()
    {
        // Default: ExternallyManaged (e.g. Wolverine-managed distribution) hosts no local daemon, so the
        // check stays a no-op and a stalled poll is not asserted.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.ExternallyManaged;
        });
        await appendEventsAsync(20);
        var stats = await theStore.Advanced.FetchEventStoreStatistics(token: TestContext.Current.CancellationToken);
        await seedProgressionRowAsync("HighWaterMark:acme", stats.EventSequenceNumber, _now.AddSeconds(-90));

        var result = await buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(-90))).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task unhealthy_under_externally_managed_when_opted_in_and_per_tenant_poll_stale()
    {
        // Opted in: assert under ExternallyManaged too — via the per-tenant poll-cycle signal.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.ExternallyManaged;
        });
        await appendEventsAsync(20);
        var stats = await theStore.Advanced.FetchEventStoreStatistics(token: TestContext.Current.CancellationToken);
        await seedProgressionRowAsync("HighWaterMark:acme", stats.EventSequenceNumber, _now.AddSeconds(-90));

        var result = await buildCheck(30.Seconds(), includeExternallyManaged: true,
                coordinator: runningDaemon(_now.AddSeconds(-90)))
            .CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task externally_managed_opted_in_does_not_use_the_store_global_gap_heuristic()
    {
        // Opted in, store-global row only. The gap heuristic must be suppressed under ExternallyManaged
        // because an external owner can legitimately pause the mark; it stays Healthy.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.ExternallyManaged;
        });
        await appendEventsAsync(20);
        await seedHighWaterMarkAsync(1);

        var check = buildCheck(30.Seconds(), includeExternallyManaged: true);

        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);

        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);
    }

    // ---- per-tenant high water (marten#4991) ---------------------------------------------

    [Fact]
    public async Task detects_a_stale_per_tenant_high_water_row()
    {
        // UseTenantPartitionedEvents persists HighWaterMark:<tenant> rows rather than a single
        // store-global HighWaterMark. The original check matched only "HighWaterMark" and was blind to
        // a stalled per-tenant agent; now a per-tenant row whose poll has stopped cycling is detected --
        // with no dependency on ExtendedProgression (marten#5174).
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedProgressionRowAsync("HighWaterMark:acme", 5, _now.AddSeconds(-90));

        var result = await buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(-90))).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task healthy_when_the_per_tenant_high_water_row_was_just_polled()
    {
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);
        await seedProgressionRowAsync("HighWaterMark:acme", 5, _now.AddSeconds(-5));

        var result = await buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(-5))).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_per_tenant_row_is_never_gap_assessed()
    {
        // There is no per-tenant highest-sequence to compute a meaningful gap against
        // (FetchHighestEventSequenceNumber is store-global), so the gap heuristic must never run for a
        // per-tenant row -- otherwise a tenant with no new events false-positives. Its poll cycle is
        // fresh, so it stays Healthy no matter how far behind the store-global sequence it sits.
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.Solo;
        });
        await appendEventsAsync(20);

        await seedProgressionRowAsync("HighWaterMark:acme", 1, _now);

        var check = buildCheck(30.Seconds(), coordinator: runningDaemon(_now));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);

        // The poll keeps cycling at the same mark; still healthy a full window later.
        _timeProvider.GetUtcNow().Returns(_now.AddSeconds(60));
        check = buildCheck(30.Seconds(), coordinator: runningDaemon(_now.AddSeconds(60)));
        (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);
    }

    // ---- which process judges the per-tenant rows (jasperfx#1582) -------------------------

    private async Task<HealthStatus> statusOfAnOldTenantRowAsync(IProjectionCoordinator? coordinator)
    {
        StoreOptions(x =>
        {
            x.Projections.Add(new HwFakeProjection(), ProjectionLifecycle.Async);
            x.Projections.AsyncMode = DaemonMode.HotCold;
        });
        await appendEventsAsync(5);
        await seedProgressionRowAsync("HighWaterMark:acme", 5, _now.AddHours(-1));

        var result = await buildCheck(30.Seconds(), coordinator: coordinator)
            .CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        return result.Status;
    }

    [Fact]
    public async Task a_process_without_a_coordinator_does_not_judge_a_per_tenant_row()
    {
        (await statusOfAnOldTenantRowAsync(null)).ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_daemon_without_agents_does_not_judge_a_per_tenant_row()
    {
        // A HotCold node that lost its lock keeps its daemon, whose loop stopped with its last agent
        (await statusOfAnOldTenantRowAsync(runningDaemon(_now.AddHours(-1), agents: 0))).ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_coordinator_that_runs_nothing_here_does_not_judge_a_per_tenant_row()
    {
        // Wolverine's coordinator never builds a daemon to answer, it throws a NotSupportedException
        var coordinator = new StubCoordinator(() => throw new NotSupportedException("not on this node"));

        (await statusOfAnOldTenantRowAsync(coordinator)).ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_daemon_that_never_completed_a_poll_is_judged_by_the_row()
    {
        (await statusOfAnOldTenantRowAsync(runningDaemon(null))).ShouldBe(HealthStatus.Unhealthy);
    }
}
