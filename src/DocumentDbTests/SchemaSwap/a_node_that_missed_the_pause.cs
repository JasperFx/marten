using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Projections.Switchovers;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public record SwapScored;

public class SwapScore
{
    public Guid Id { get; set; }
    public int Points { get; set; }
}

/// <summary>What one event is worth says which version of the code wrote a document.</summary>
public partial class SwapScoreProjection: SingleStreamProjection<SwapScore, Guid>
{
    private readonly int _points;

    public SwapScoreProjection(int points)
    {
        _points = points;
        Name = "SwapScore";
    }

    public SwapScoreProjection(): this(1)
    {
    }

    public void Apply(SwapScored e, SwapScore score) => score.Points += _points;
}

/// <summary>
///     marten#6519: the switch happens with the copy at exactly the position of the live shard, so the position in the
///     progression row is the same before and after it. A node that never heard of the pause therefore still passes
///     the check on the position.
/// </summary>
public class a_node_that_missed_the_pause: SchemaSwapContext
{
    private const string Scores = "mt_doc_swapscore";

    // The gap: without the guard the position alone lets the old code write into the new table. The event it missed is
    // folded with the old code, and that is what stays
    [Fact]
    public Task without_the_guard_the_old_code_writes_into_the_new_table()
        => switchUnderARunningNodeAsync(guarded: false, otherCode: true, expectedPoints: "201", expectedPosition: 3);

    [Fact]
    public Task with_the_guard_it_writes_nothing()
        => switchUnderARunningNodeAsync(guarded: true, otherCode: true, expectedPoints: "200", expectedPosition: 2);

    // Its first batch is refused as well. It starts again by itself, because it runs what the copy was built with
    [Fact]
    public Task a_node_with_the_code_of_the_copy_goes_on_after_a_restart_of_the_shard()
        => switchUnderARunningNodeAsync(guarded: true, otherCode: false, expectedPoints: "201", expectedPosition: 3);

    private async Task switchUnderARunningNodeAsync(bool guarded, bool otherCode, string expectedPoints, long expectedPosition)
    {
        var store = SeparateStore(opts =>
        {
            project(opts, Live);
            opts.Projections.EnableSwitchover = guarded;
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await SeparateStore(opts => project(opts, Shadow)).Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var stream = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(stream, new SwapScored(), new SwapScored());
            await session.SaveChangesAsync();
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        (await pointsAsync()).ShouldBe("2");

        // The copy: the same two events, where the new code gives 100 for each. Its position is the live one, so the
        // swap changes no progression row
        await ExecuteAsync($"insert into {Shadow}.{Scores} select * from {Live}.{Scores}");
        await ExecuteAsync($"update {Shadow}.{Scores} set data = jsonb_set(data, '{{Points}}', '200')");
        await using (var swap = await BeginSwapAsync(Scores))
        {
            if (guarded)
            {
                await ExecuteAsync(swap.Connection, $"insert into {Live}.mt_projection_generations (projection_name, version, generation) values ('SwapScore', 1, 1)", swap.Transaction);
                await ExecuteAsync(swap.Connection,
                    $"insert into {Live}.mt_projection_copies (projection_name, version, revision, data, tables) values ('SwapScore', 1, 1, '{recordOf(store, otherCode).ToJson().Replace("'", "''")}', '[]')",
                    swap.Transaction);
            }

            await swap.Transaction.CommitAsync();
        }

        (await pointsAsync()).ShouldBe("200");

        // The daemon above runs on. It is the node that missed the pause, with the old code
        await using (var session = store.LightweightSession())
        {
            session.Events.Append(stream, new SwapScored());
            await session.SaveChangesAsync();
        }

        await waitForTheNextBatchAsync();
        await daemon.StopAllAsync();

        (await pointsAsync()).ShouldBe(expectedPoints);
        (await positionAsync()).ShouldBe(expectedPosition);
    }

    // What a switch leaves behind: the definition that the tables were built with
    private static ProjectionCopyRecord recordOf(DocumentStore store, bool otherCode)
    {
        var running = ((IEventStore)store).ProjectionDefinitions().Single(x => x.Name == "SwapScore");
        var components = otherCode ? running.Components.Append(new KeyValuePair<string, string>("option:test", "changed")) : running.Components;
        return new ProjectionCopyRecord
        {
            ProjectionName = "SwapScore", Version = 1, CopyId = Guid.NewGuid(), Revision = 1, State = ProjectionCopyState.Switched,
            Members = [], SwitchedAt = DateTimeOffset.UtcNow,
            Definition = new ProjectionDefinition(running.Name, running.Version, running.Scheme, running.Code, running.CodeNotes, components).ToJson()
        };
    }

    private static void project(StoreOptions opts, string schema)
    {
        opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async);
        opts.Schema.For<SwapScore>().DatabaseSchemaName(schema);
    }

    private Task<string> pointsAsync() => ScalarAsync<string>($"select data ->> 'Points' from {Live}.{Scores}");

    private Task<long> positionAsync() =>
        ScalarAsync<long>($"select last_seq_id from {Live}.mt_event_progression where name = 'SwapScore:All'");

    // Until the old node has committed its batch, or has had ten seconds to try
    private async Task waitForTheNextBatchAsync()
    {
        var giveUp = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < giveUp && await positionAsync() == 2) await Task.Delay(50);
    }
}
