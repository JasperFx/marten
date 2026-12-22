using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests;

/// <summary>
/// #6004: read-your-writes. <c>session.LastAppendedPosition</c> says where a commit's events are, and
/// <c>store.WaitForProjectionsAsync</c> waits for named projections to process that position, and nothing past
/// it, by polling <c>mt_event_progression</c>.
/// </summary>
public class read_your_writes: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 30.Seconds();

    private void configure(EventAppendMode mode = EventAppendMode.Rich, Action<StoreOptions>? more = null)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Projections.Add<RywTallyProjection>(ProjectionLifecycle.Async);
            more?.Invoke(opts);
        });
    }

    private async Task<EventStorePosition> appendAsync(int count, bool fail = false)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(),
            Enumerable.Range(0, count).Select(i => (object)new RywCounted(fail && i == count - 1)).ToArray());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        return session.LastAppendedPosition.ShouldNotBeNull();
    }

    private async Task<long> highestSequenceAsync()
    {
        return await scalarAsync($"select coalesce(max(seq_id), 0) from {SchemaName}.mt_events");
    }

    private async Task<long> scalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    // Reached from the progression row, a busy store, a sequence gap, a timeout, a rebuilding shard and a refused type
    // moved to the shared ReadYourWritesCompliance (jasperfx#1470). What stays: the append-mode theory, waiting by the
    // projection class (and the doc sample), a pause seen by a node that runs no daemon (the shared copy can also see
    // it through its own running daemon), and the position's text round trip.

    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task the_session_records_the_highest_sequence_a_commit_appended(EventAppendMode mode)
    {
        configure(mode);

        await using var session = theStore.LightweightSession();
        session.LastAppendedPosition.ShouldBeNull();

        // Documents only: nothing appended, so no position
        session.Store(new RywNote { Id = Guid.NewGuid() });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        session.LastAppendedPosition.ShouldBeNull();

        session.Events.StartStream(Guid.NewGuid(), new RywCounted(false), new RywCounted(false));
        session.Events.StartStream(Guid.NewGuid(), new RywCounted(false));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var first = session.LastAppendedPosition.ShouldNotBeNull();
        first.Sequence.ShouldBe(await highestSequenceAsync());
        first.DatabaseIdentifier.ShouldBe(theStore.Storage.Database.Identifier);
        first.TenantId.ShouldBe(session.TenantId);

        session.Events.StartStream(Guid.NewGuid(), new RywCounted(false));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var second = session.LastAppendedPosition.ShouldNotBeNull();
        second.Sequence.ShouldBe(await highestSequenceAsync());
        second.Sequence.ShouldBeGreaterThan(first.Sequence);

        // Another commit with no events keeps the last position
        session.Store(new RywNote { Id = Guid.NewGuid() });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        session.LastAppendedPosition.ShouldBe(second);
    }

    [Fact]
    public async Task wait_by_projection_class_or_by_name()
    {
        configure();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        var store = theStore;

        #region sample_read_your_writes

        await using var session = store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new RywCounted(false));
        await session.SaveChangesAsync();

        // Where this commit's events are: database, tenant and sequence
        var position = session.LastAppendedPosition!;

        var result = await store.WaitForProjectionsAsync(position, [typeof(RywTally)], 5.Seconds());
        if (result.Reached)
        {
            var tally = await session.LoadAsync<RywTally>("tally");
        }
        else
        {
            // Timed out, or the projection is paused or rebuilding. The write succeeded either way,
            // and result.Shards says how far each shard got
        }

        #endregion

        result.Reached.ShouldBeTrue(result.ToString());

        (await theStore.WaitForProjectionsAsync(position, [typeof(RywTallyProjection)], Generous,
            TestContext.Current.CancellationToken)).Reached.ShouldBeTrue();

        (await theStore.WaitForProjectionsAsync(position, [RywTallyProjection.ProjectionName], Generous,
            TestContext.Current.CancellationToken)).Reached.ShouldBeTrue();
    }

    [Fact]
    public async Task a_paused_projection_returns_at_once_on_any_node()
    {
        configure(more: opts =>
        {
            opts.Projections.Errors.SkipApplyErrors = false;
            opts.Events.EnableExtendedProgressionTracking = true;
        });

        // The projection has to have a progression row for the pause to be recorded on
        var good = await appendAsync(2);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        (await theStore.WaitForProjectionsAsync(good, [typeof(RywTally)], Generous,
            TestContext.Current.CancellationToken)).Reached.ShouldBeTrue();

        var position = await appendAsync(1, fail: true);

        // The other node can only see the pause through the progression row
        var otherNode = SeparateStore(opts =>
        {
            opts.Projections.Add<RywTallyProjection>(ProjectionLifecycle.Async);
            opts.Events.EnableExtendedProgressionTracking = true;
        });

        var result = await otherNode.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous,
            TestContext.Current.CancellationToken);

        result.Status.ShouldBe(ProjectionWaitStatus.Paused, result.ToString());
        result.Shards.Single().Paused.ShouldBeTrue();
        result.Elapsed.ShouldBeLessThan(Generous);
    }

    [Fact]
    public void the_position_travels_as_text()
    {
        #region sample_event_store_position_as_header

        var position = new EventStorePosition("main", "tenant-a", 1234);

        // "main/tenant-a/1234", safe to put in a header
        var header = position.ToString();

        var back = EventStorePosition.Parse(header);

        #endregion

        back.ShouldBe(position);
    }
}

public record RywCounted(bool Fail);

public class RywNote
{
    public Guid Id { get; set; }
}

public class RywTally
{
    public string Id { get; set; } = "tally";
    public int Count { get; set; }
}

public partial class RywTallyProjection: MultiStreamProjection<RywTally, string>
{
    public const string ProjectionName = "RywTally";

    public RywTallyProjection()
    {
        Name = ProjectionName;
        Identity<RywCounted>(_ => "tally");
    }

    public void Apply(RywCounted e, RywTally tally)
    {
        if (e.Fail) throw new InvalidOperationException("RywCounted asked to fail");
        tally.Count++;
    }
}
