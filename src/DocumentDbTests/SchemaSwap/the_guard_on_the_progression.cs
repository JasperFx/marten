using System;
using System.Data;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Daemon.Switchover;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>
///     marten#6519: the trigger that keeps a writer who doesn't know of a switch from moving a projection's position. The
///     writers here are plain SQL, because that is what a node on an older version looks like from the database.
/// </summary>
public class the_guard_on_the_progression: SchemaSwapContext
{
    private const string Shard = "Trip:All";
    private const string Update = "update {0}.mt_event_progression set last_seq_id = 20, last_updated = transaction_timestamp() where name = '{1}' and last_seq_id = 10";

    private string Rows => $"{Live}.mt_event_progression";

    private async Task<DocumentStore> guardedStoreAsync(Action<StoreOptions> configure = null)
    {
        var store = SeparateStore(opts =>
        {
            opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async);
            opts.Projections.EnableSwitchover = true;
            configure?.Invoke(opts);
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        return store;
    }

    private Task insertAsync(string shard, long position)
        => ExecuteAsync($"insert into {Rows} (name, last_seq_id) values ('{shard}', {position})");

    // What a switch does to the bookkeeping, and nothing else of it
    private string raise(string projection = "Trip", int version = 1) =>
        $"insert into {Live}.mt_projection_generations as g (projection_name, version, generation) values ('{projection}', {version}, 1) " +
        $"on conflict (projection_name, version) do update set generation = g.generation + 1; " +
        $"update {Rows} set last_updated = transaction_timestamp() where name like '{projection}:%'";

    private Task<long> positionAsync(string shard = Shard)
        => ScalarAsync<long>($"select last_seq_id from {Rows} where name = '{shard}'");

    private static async Task shouldBeRefusedAsync(Func<Task> write)
    {
        var refused = await Should.ThrowAsync<PostgresException>(write);
        refused.SqlState.ShouldBe(ProgressionGuard.SqlState);
        refused.Hint.ShouldContain(nameof(Marten.Events.Projections.ProjectionOptions.EnableSwitchover));
    }

    [Fact]
    public async Task before_the_first_switch_a_writer_that_names_nothing_gets_through()
    {
        await guardedStoreAsync();
        await insertAsync(Shard, 10);
        await ExecuteAsync(string.Format(Update, Live, Shard));
        (await positionAsync()).ShouldBe(20);

        // What an older version does on a shard's first commit
        await ExecuteAsync($"delete from {Rows} where name = '{Shard}'; insert into {Rows} (name, last_seq_id) values ('{Shard}', 5)");
        (await positionAsync()).ShouldBe(5);
    }

    [Fact]
    public async Task after_a_switch_and_after_going_back_it_is_refused()
    {
        await guardedStoreAsync();
        await insertAsync(Shard, 10);

        // Forward, and back: the generation goes on to 2 and never returns to 0
        for (var generation = 1; generation <= 2; generation++)
        {
            await ExecuteAsync(raise());
            await shouldBeRefusedAsync(() => ExecuteAsync(string.Format(Update, Live, Shard)));
            await shouldBeRefusedAsync(() => ExecuteAsync($"delete from {Rows} where name = '{Shard}'"));
            await shouldBeRefusedAsync(() => ExecuteAsync($"insert into {Rows} (name, last_seq_id) values ('Trip:All:new_tenant', 5)"));
            await shouldBeRefusedAsync(() => ExecuteAsync($"select {Live}.mt_mark_event_progression('{Shard}', 30)"));
        }

        (await positionAsync()).ShouldBe(10);
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, ProgressionGuard.SqlState)]
    [InlineData(IsolationLevel.RepeatableRead, PostgresErrorCodes.SerializationFailure)]
    [InlineData(IsolationLevel.Serializable, PostgresErrorCodes.SerializationFailure)]
    public async Task a_batch_that_waits_for_the_row_while_the_switch_commits_is_refused(IsolationLevel isolation, string expected)
    {
        await guardedStoreAsync();
        await insertAsync(Shard, 10);

        await using var switching = await OpenAsync();
        await using var switchTx = await switching.BeginTransactionAsync();
        await ExecuteAsync(switching, raise(), switchTx);

        await using var batch = await OpenAsync();
        await using var batchTx = await batch.BeginTransactionAsync(isolation);
        var waiting = ExecuteAsync(batch,
            ProgressionGuard.NameGeneration(Shard, 0) + ";" + string.Format(Update, Live, Shard), batchTx);
        await WaitUntilBlockedByAsync(switching.ProcessID);
        await switchTx.CommitAsync();

        (await Should.ThrowAsync<PostgresException>(() => waiting)).SqlState.ShouldBe(expected);
        await batchTx.RollbackAsync();
        (await positionAsync()).ShouldBe(10);
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, ProgressionGuard.SqlState)]
    [InlineData(IsolationLevel.RepeatableRead, PostgresErrorCodes.SerializationFailure)]
    [InlineData(IsolationLevel.Serializable, PostgresErrorCodes.SerializationFailure)]
    public async Task so_is_a_first_commit_that_has_no_row_to_wait_for(IsolationLevel isolation, string expected)
    {
        await guardedStoreAsync();
        await ExecuteAsync($"insert into {Live}.mt_projection_generations (projection_name, version) values ('Trip', 1)");

        await using var switching = await OpenAsync();
        await using var switchTx = await switching.BeginTransactionAsync();
        await ExecuteAsync(switching, raise(), switchTx);

        await using var batch = await OpenAsync();
        await using var batchTx = await batch.BeginTransactionAsync(isolation);
        var waiting = ExecuteAsync(batch, $"insert into {Rows} (name, last_seq_id) values ('{Shard}', 5)", batchTx);
        await WaitUntilBlockedByAsync(switching.ProcessID);
        await switchTx.CommitAsync();

        (await Should.ThrowAsync<PostgresException>(() => waiting)).SqlState.ShouldBe(expected);
    }

    [Fact]
    public async Task a_switch_waits_for_a_first_commit_that_began_before_it()
    {
        await guardedStoreAsync();
        await ExecuteAsync($"insert into {Live}.mt_projection_generations (projection_name, version) values ('Trip', 1)");

        await using var batch = await OpenAsync();
        await using var batchTx = await batch.BeginTransactionAsync();
        await ExecuteAsync(batch, $"insert into {Rows} (name, last_seq_id) values ('{Shard}', 5)", batchTx);

        await using var switching = await OpenAsync();
        var switched = ExecuteAsync(switching, raise());
        await WaitUntilBlockedByAsync(batch.ProcessID);
        await batchTx.CommitAsync();
        await switched;
        (await positionAsync()).ShouldBe(5);
    }

    [Fact]
    public async Task what_one_shard_named_does_not_let_another_through()
    {
        await guardedStoreAsync();
        await insertAsync("Trip:All:t1", 10);
        await insertAsync("Trip:All:t2", 10);
        await ExecuteAsync(raise());

        await shouldBeRefusedAsync(() => ExecuteAsync(
            $"begin; {ProgressionGuard.NameGeneration("Trip:All:t1", 1)}; {string.Format(Update, Live, "Trip:All:t1")}; {string.Format(Update, Live, "Trip:All:t2")}; commit"));

        await ExecuteAsync(
            $"begin; {ProgressionGuard.NameGeneration("Trip:All:t1", 1)}; {string.Format(Update, Live, "Trip:All:t1")}; {ProgressionGuard.NameGeneration("Trip:All:t2", 1)}; {string.Format(Update, Live, "Trip:All:t2")}; commit");
        (await positionAsync("Trip:All:t2")).ShouldBe(20);
    }

    [Fact]
    public async Task only_the_switched_projection_and_version_are_guarded()
    {
        await guardedStoreAsync();
        foreach (var shard in new[] { Shard, "Trip:V2:All", "Trip~copy:All", "TripReport:All", "HighWaterMark" }) await insertAsync(shard, 10);
        await ExecuteAsync(raise(version: 2));

        await shouldBeRefusedAsync(() => ExecuteAsync(string.Format(Update, Live, "Trip:V2:All")));
        foreach (var shard in new[] { Shard, "Trip~copy:All", "TripReport:All", "HighWaterMark" })
        {
            await ExecuteAsync(string.Format(Update, Live, shard));
            (await positionAsync(shard)).ShouldBe(20);
        }
    }

    [Fact]
    public async Task writes_that_do_not_move_the_position_pass()
    {
        await guardedStoreAsync();
        await insertAsync(Shard, 10);
        await ExecuteAsync(raise());

        await ExecuteAsync($"update {Rows} set heartbeat = now(), agent_status = 'Paused', pause_reason = 'x' where name = '{Shard}'");

        // MartenDatabase.WriteExtendedProgressionAsync for a state with a failure: the insert carries a position
        await ExecuteAsync($"insert into {Rows} (name, last_seq_id, heartbeat) values ('{Shard}', 10, now()) on conflict (name) do update set heartbeat = excluded.heartbeat");
        await ExecuteAsync($"insert into {Rows} (name, last_seq_id, heartbeat) values ('Trip:All:new_tenant', 0, now()) on conflict (name) do update set heartbeat = excluded.heartbeat");
        (await positionAsync()).ShouldBe(10);
    }

    [Fact]
    public async Task marten_sees_no_drift_and_a_store_without_the_option_leaves_it_alone()
    {
        var store = await guardedStoreAsync();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await guardShouldBeInPlaceAsync(true);

        var without = SeparateStore(opts => opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async));
        await without.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await without.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await guardShouldBeInPlaceAsync(true);

        // Not silently: neither a disabled trigger nor a missing one passes for the guard
        await ExecuteAsync($"alter table {Rows} disable trigger {ProgressionGuard.TriggerName}");
        await guardShouldBeInPlaceAsync(false);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await guardShouldBeInPlaceAsync(true);
        await ExecuteAsync($"drop trigger {ProgressionGuard.TriggerName} on {Rows}");
        await guardShouldBeInPlaceAsync(false);
    }

    [Fact]
    public async Task a_store_without_the_option_gets_none_of_it()
    {
        var store = SeparateStore(opts => opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        (await ScalarAsync<long>($"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Live}' and c.relname like 'mt_projection_%' and c.relkind = 'r'"))
            .ShouldBe(await ScalarAsync<long>($"select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Live}' and c.relname = 'mt_projection_floors' and c.relkind = 'r'"));
        (await ScalarAsync<long>($"select count(*) from pg_trigger where tgrelid = '{Rows}'::regclass and not tgisinternal")).ShouldBe(0);
    }

    [Fact]
    public async Task what_somebody_asks_for_goes_through()
    {
        var store = await guardedStoreAsync();
        await insertAsync("SwapScore:All", 10);
        await ExecuteAsync(raise("SwapScore"));

        await ((IEventStore<IDocumentOperations, IQuerySession>)store).RewindSubscriptionProgressAsync((IEventDatabase)store.Storage.Database, "SwapScore", default, 4);
        (await positionAsync("SwapScore:All")).ShouldBe(4);
        await ((IEventDatabase)store.Storage.Database).DeleteProjectionProgressByShardNameAsync("SwapScore:All", default);
        (await positionAsync("SwapScore:All")).ShouldBe(0);

        await ExecuteAsync($"begin; {ProgressionGuard.NameAnyone()}; insert into {Rows} (name, last_seq_id) values ('SwapScore:All', 7); commit");
        await store.Advanced.Clean.DeleteAllEventDataAsync();
        (await ScalarAsync<long>($"select count(*) from {Rows}")).ShouldBe(0);
    }

    private async Task guardShouldBeInPlaceAsync(bool expected)
    {
        await using var conn = await OpenAsync();
        (await new ProgressionGuard(Live).IsInPlaceAsync(conn, null, default)).ShouldBe(expected);
    }
}
