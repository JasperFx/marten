using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

public record NobodyCounts;

/// <summary>
///     marten#6420: every step between two versions on its own, and the kinds of events and tenants that are different
/// </summary>
public class handing_over_step_by_step: HandoverContext
{
    private const string ApplicationName = "marten-handover-step";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void asNode(StoreOptions opts) =>
        opts.Connection(ConnectionSource.ConnectionString + $";Application Name={ApplicationName}");

    // It never gets to say goodbye: its transactions are rolled back, and to the others it looks alive for a while
    private static async Task kill(DocumentStore node, IProjectionDaemon daemon)
    {
        await Sql($"select pg_terminate_backend(pid) from pg_stat_activity where application_name = '{ApplicationName}' and datname = current_database()");
        daemon.Dispose();
        NpgsqlConnection.ClearAllPools();
    }

    // What a version of Marten without epochs does to the progress
    private Task oldMarten(string shard, int events) => Sql(
        $"update {Schema}.mt_event_progression set last_seq_id = last_seq_id + {events} where name = '{shard}'");

    private async Task UntilNothing(string sql)
    {
        for (var i = 0; i < 200 && (await Lines(sql)).Length > 0; i++) await Task.Delay(100, Token);
        (await Lines(sql)).ShouldBeEmpty();
    }

    private async Task<ProjectionRolloutState?> state(uint version) =>
        (await Lines($"select state from {Schema}.mt_event_projection_rollouts where version = {version} and scope = ''"))
        .Select(x => (ProjectionRolloutState?)Enum.Parse<ProjectionRolloutState>(x)).SingleOrDefault();

    [Theory]
    [InlineData(ProjectionRolloutState.Building)]
    [InlineData(ProjectionRolloutState.CaughtUp)]
    [InlineData(ProjectionRolloutState.Promoted)]
    public async Task a_node_that_drops_out(ProjectionRolloutState when)
    {
        var writer = Node(1);
        await Append(writer, 50);
        await CatchUp(writer);

        var node = Node(2, 1, asNode);
        var daemon = await Run(node);
        await Append(writer, 20);
        await Until(node, "Ledger", 2, Enumerable.Range((int)when, 5).Select(x => (ProjectionRolloutState)x).ToArray());
        await Append(writer, 20);
        await kill(node, daemon);
        await Append(writer, 20);

        // The one that comes after it finishes what was started
        using var next = await Run(Node(2, 1));
        await Append(writer, 20);
        await EveryEventHadItsSideEffectsOnce();
        await Until(writer, "Ledger", 2, ProjectionRolloutState.Promoted);

        using var last = await Run(Node(2));
        await Append(writer, 20);
        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task ranges_without_anything_to_do_and_gaps_in_the_sequence()
    {
        static void impatient(StoreOptions opts) => opts.Projections.StaleSequenceThreshold = 500.Milliseconds();

        var writer = Node(1);

        async Task append()
        {
            await Append(writer, 3);

            // Numbers that were given out to a transaction that failed
            await Sql($"select nextval('{Schema}.mt_events_sequence') from generate_series(1, 5)");

            await using var session = writer.LightweightSession();
            session.Events.Append(Guid.NewGuid(), new NobodyCounts(), new NobodyCounts());
            await session.SaveChangesAsync(Token);
        }

        await append();
        using (await Run(Node(1, null, impatient)))
        {
            await append();
            await EveryEventHadItsSideEffectsOnce();
        }

        (uint, uint?)[] releases = [(2, 1), (2, null), (2, 1), (1, null), (2, 1), (2, null)];
        foreach (var (version, prior) in releases)
        {
            await append();
            var node = Node(version, prior, impatient);
            using var daemon = await Run(node);
            await append();
            await append();
            await EveryEventHadItsSideEffectsOnce();
            if (prior != null) await Until(node, "Ledger", version, ProjectionRolloutState.Promoted, ProjectionRolloutState.Retired);
        }

        (await PerformedBy(1)).Length.ShouldBeGreaterThan(0);
        (await PerformedBy(2)).Length.ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task tenants_that_come_halfway(bool partitioned)
    {
        void tenanted(StoreOptions opts)
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Policies.AllDocumentsAreMultiTenanted();
            if (!partitioned) return;

            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        }

        var writer = Node(1, null, tenanted);

        async Task arrive(string tenant, IProjectionDaemon daemon = null)
        {
            if (partitioned) await writer.Advanced.AddMartenManagedTenantsAsync(Token, tenant);
            await Append(writer, 10, tenant);

            // Which the coordinator does in an application
            if (daemon != null) await daemon.StartAllAsync();
        }

        await arrive("one");
        await arrive("two");
        await CatchUp(writer);

        var both = Node(2, 1, tenanted);
        using (var daemon = await Run(both))
        {
            await arrive("three", daemon);
            await Append(writer, 5, "one");
            await Until(both, "Ledger", 2, ProjectionRolloutState.Promoted);
            await arrive("four", daemon);
            await Append(writer, 5, "two");
            await EveryEventHadItsSideEffectsOnce();
        }

        // Each release sees tenants that the one before it never did
        using (var daemon = await Run(Node(2, null, tenanted)))
        {
            await arrive("five", daemon);
            await Append(writer, 5, "three");
            await EveryEventHadItsSideEffectsOnce();
        }

        using (var daemon = await Run(Node(1, null, tenanted)))
        {
            await arrive("six", daemon);
            await Append(writer, 5, "five");
            await EveryEventHadItsSideEffectsOnce();
        }

        using var last = await Run(Node(2, 1, tenanted));
        await arrive("seven", last);
        await Append(writer, 5, "six");
        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task a_node_that_knows_nothing_of_all_this_is_stopped_once_it_matters()
    {
        await Append(Node(1), 10);
        await CatchUp(Node(1));
        await oldMarten("Ledger:All", 1);
        await oldMarten("Ledger:All", -1);

        var both = Node(2, 1);
        await CatchUp(both);
        await CatchUp(both);
        (await Lines($"select name from {Schema}.mt_event_progression where side_effect_epoch is not null order by 1"))
            .ShouldBe(["Ledger:All", "Ledger:V2:All"]);

        foreach (var shard in new[] { "Ledger:All", "Ledger:V2:All" })
        {
            (await Should.ThrowAsync<PostgresException>(() => oldMarten(shard, 1))).ConstraintName
                .ShouldBe("ck_mt_event_progression_side_effects");
        }

        // Which is not a change of the schema
        await both.Storage.Database.AssertDatabaseMatchesConfigurationAsync(Token);
        await Append(both, 10);
        await CatchUp(both);
        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task three_releases_later_the_versions_in_between_are_retired()
    {
        await Append(Node(1), 10);
        await CatchUp(Node(1));

        foreach (var version in new uint[] { 2, 3, 4 })
        {
            var node = Node(version, version - 1);
            using var daemon = await Run(node);
            await Append(node, 5);
            await Until(node, "Ledger", version, ProjectionRolloutState.Promoted);
            await EveryEventHadItsSideEffectsOnce();
            await node.DisposeAsync();

            if (version > 2) (await state(version - 1)).ShouldBe(ProjectionRolloutState.Retired);
        }

        using var last = await Run(Node(4));
        await Append(Node(4), 5);
        await EveryEventHadItsSideEffectsOnce();
        await Until(Node(4), "Ledger", 4, ProjectionRolloutState.Retired);
    }

    [Fact]
    public async Task a_version_that_is_given_up_after_it_took_over()
    {
        var writer = Node(1);
        await Append(writer, 10);
        await CatchUp(writer);

        var both = Node(2, 1);
        using (await Run(both))
        {
            await Until(both, "Ledger", 2, ProjectionRolloutState.Promoted);
            await Append(writer, 10);
            await EveryEventHadItsSideEffectsOnce();
            (await PerformedBy(2)).Length.ShouldBeGreaterThan(0);

            (await both.Advanced.ProjectionRollouts.AbandonAsync("Ledger", 2, Token)).ShouldBeTrue();
            var before = (await PerformedBy(2)).Length;
            await Task.Delay(2.Seconds(), Token);
            await Append(writer, 10);
            await EveryEventHadItsSideEffectsOnce();
            (await PerformedBy(2)).Length.ShouldBe(before);

            // The prior version goes on as if nothing ever happened, also on a version of Marten without epochs
            await UntilNothing($"select name from {Schema}.mt_event_progression where name = 'Ledger:All' and side_effect_epoch is not null");
        }

        await oldMarten("Ledger:All", 1);
        await oldMarten("Ledger:All", -1);

        // Its place is free for the next one
        var next = Node(3, 1);
        using var daemon = await Run(next);
        await Until(next, "Ledger", 3, ProjectionRolloutState.Promoted);
        await Append(writer, 10);
        await EveryEventHadItsSideEffectsOnce();
        (await PerformedBy(3)).Length.ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task only_the_new_version_waits_for_a_release(bool empty)
    {
        var writer = Node(1);
        if (!empty)
        {
            await Append(writer, 10);
            await CatchUp(writer);
        }

        DocumentStore waiting() => Node(2, 1, opts =>
            opts.Projections.All.Single(x => x.Name == "Ledger" && x.Version == 2).Options.StartWhenReleased());

        var node = waiting();
        using var daemon = await Run(node);
        await Append(writer, 10);
        await EveryEventHadItsSideEffectsOnce();
        (await PerformedBy(2)).ShouldBeEmpty();
        (await Lines($"select name from {Schema}.mt_event_progression where name like 'Ledger%'")).ShouldBe(["Ledger:All"]);

        // Somebody else says so
        await waiting().Advanced.ProjectionRollouts.ReleaseAsync("Ledger", token: Token);
        using var released = await Run(waiting());
        await Until(node, "Ledger", 2, ProjectionRolloutState.Promoted);
        await Append(writer, 10);
        await EveryEventHadItsSideEffectsOnce();
        (await PerformedBy(2)).Length.ShouldBeGreaterThan(0);
    }
}
