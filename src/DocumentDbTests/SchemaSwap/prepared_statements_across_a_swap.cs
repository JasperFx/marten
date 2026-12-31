using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Services;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>Question 1 of marten#6519: which table does a statement read that was prepared, or is waiting, when a swap commits?</summary>
public class prepared_statements_across_a_swap: SchemaSwapContext
{
    public enum Preparation { None, Automatic, Explicit }

    private string ReadSource => $"select data ->> 'Source' from {Live}.{DocTable} where id = $1";

    private static NpgsqlCommand With(NpgsqlConnection conn, string sql, Guid id, NpgsqlTransaction tx = null)
    {
        var command = new NpgsqlCommand(sql, conn, tx);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return command;
    }

    private static async Task<string> ReadAsync(NpgsqlConnection conn, string sql, Guid id, NpgsqlTransaction tx = null)
    {
        await using var command = With(conn, sql, id, tx);
        return (string)await command.ExecuteScalarAsync();
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("force_generic_plan")]
    [InlineData("force_custom_plan")]
    public async Task an_automatically_prepared_statement_reads_the_new_table(string planCacheMode)
    {
        var id = await BuildLiveAndShadowAsync();

        await using var conn = await OpenAsync(SingleConnection(autoPrepare: true));
        await ExecuteAsync(conn, $"set plan_cache_mode = {planCacheMode}");

        // More than five, after which "auto" may settle on a generic plan
        for (var i = 0; i < 8; i++) (await ReadAsync(conn, ReadSource, id)).ShouldBe("live");

        var prepared = $"select name || ' ' || prepare_time from pg_prepared_statements where statement like '%Source%{Live}.%' and statement not like '%pg_prepared%'";
        var before = (await ListAsync(conn, prepared)).ShouldHaveSingleItem();

        await SwapAsync();

        (await ReadAsync(conn, ReadSource, id)).ShouldBe("shadow");

        // The same server side statement: it was planned again, not prepared again
        (await ListAsync(conn, prepared)).ShouldHaveSingleItem().ShouldBe(before);
    }

    [Fact]
    public async Task an_explicitly_prepared_command_reads_and_writes_the_new_table()
    {
        var id = await BuildLiveAndShadowAsync();

        await using var conn = await OpenAsync(SingleConnection(autoPrepare: false));
        await using var read = With(conn, ReadSource, id);
        await using var write = With(conn, $"update {Live}.{DocTable} set mt_dotnet_type = 'touched' where id = $1", id);
        await read.PrepareAsync();
        await write.PrepareAsync();
        (await read.ExecuteScalarAsync()).ShouldBe("live");

        await SwapAsync();

        (await read.ExecuteScalarAsync()).ShouldBe("shadow");
        (await write.ExecuteNonQueryAsync()).ShouldBe(1);

        (await ScalarAsync<string>($"select mt_dotnet_type from {Live}.{DocTable}")).ShouldBe("touched");
        (await ScalarAsync<string>($"select mt_dotnet_type from {Retired}.{DocTable}")).ShouldNotBe("touched");
    }

    [Fact]
    public async Task marten_queries_prepared_before_the_swap_read_the_new_table()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = SingleConnectionStore();

        async Task<string[]> readEveryWay()
        {
            await using var session = store.QuerySession();
            var batch = session.CreateBatchQuery();
            var batched = batch.Load<SwapDoc>(id);
            var loaded = (await session.LoadAsync<SwapDoc>(id)).Source;
            var many = (await session.LoadManyAsync<SwapDoc>(id)).Single().Source;
            var linq = (await session.Query<SwapDoc>().Where(x => x.Name == "Swap").SingleAsync()).Source;
            var compiled = (await session.QueryAsync(new SwapDocById { Id = id })).Source;
            await batch.Execute();
            return [loaded, many, linq, compiled, (await batched).Source];
        }

        for (var i = 0; i < 4; i++) (await readEveryWay()).Distinct().ShouldBe(["live"]);

        long preparedCount;
        int pid;
        await using (var conn = store.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync();
            pid = await ScalarAsync<int>(conn, "select pg_backend_pid()");
            preparedCount = await ScalarAsync<long>(conn,
                $"select count(*) from pg_prepared_statements where statement like '%{Live}.{DocTable}%'");
        }

        // Load, load many, LINQ, compiled. The batched load is the same text as the plain one.
        preparedCount.ShouldBeGreaterThanOrEqualTo(4);

        await SwapAsync();

        (await readEveryWay()).Distinct().ShouldBe(["shadow"]);

        await using (var conn = store.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync();
            (await ScalarAsync<int>(conn, "select pg_backend_pid()")).ShouldBe(pid);
        }
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, Preparation.None)]
    [InlineData(IsolationLevel.ReadCommitted, Preparation.Automatic)]
    [InlineData(IsolationLevel.ReadCommitted, Preparation.Explicit)]
    [InlineData(IsolationLevel.RepeatableRead, Preparation.None)]
    [InlineData(IsolationLevel.RepeatableRead, Preparation.Automatic)]
    [InlineData(IsolationLevel.RepeatableRead, Preparation.Explicit)]
    [InlineData(IsolationLevel.Serializable, Preparation.None)]
    [InlineData(IsolationLevel.Serializable, Preparation.Automatic)]
    [InlineData(IsolationLevel.Serializable, Preparation.Explicit)]
    public async Task a_statement_waiting_on_the_lock_runs_against_the_new_table(IsolationLevel level, Preparation preparation)
    {
        var id = await BuildLiveAndShadowAsync();

        await using var conn = await OpenAsync(SingleConnection(preparation == Preparation.Automatic));
        await using var read = With(conn, ReadSource, id);
        if (preparation == Preparation.Explicit) await read.PrepareAsync();
        for (var i = 0; i < 3; i++) (await read.ExecuteScalarAsync()).ShouldBe("live");

        await using var swap = await BeginSwapAsync();

        await using var tx = await conn.BeginTransactionAsync(level);
        read.Transaction = tx;
        var waiting = read.ExecuteScalarAsync();
        await WaitUntilBlockedByAsync(swap.Pid);
        await swap.Transaction.CommitAsync();

        (await waiting).ShouldBe("shadow");
        await tx.CommitAsync();
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, "written by the swap")]
    [InlineData(IsolationLevel.RepeatableRead, "shadow")]
    [InlineData(IsolationLevel.Serializable, "shadow")]
    public async Task above_read_committed_a_waiting_statement_does_not_see_rows_the_swap_wrote(IsolationLevel level, string expected)
    {
        var id = await BuildLiveAndShadowAsync();
        await using var conn = await OpenAsync();

        await using var swap = await BeginSwapAsync();
        await ExecuteAsync(swap.Connection,
            $"update {Live}.{DocTable} set data = jsonb_set(data, '{{Source}}', '\"written by the swap\"')", swap.Transaction);

        await using var tx = await conn.BeginTransactionAsync(level);
        await using var read = With(conn, ReadSource, id, tx);
        var waiting = read.ExecuteScalarAsync();
        await WaitUntilBlockedByAsync(swap.Pid);
        await swap.Transaction.CommitAsync();

        // The transaction's snapshot was taken before it started to wait, and is used on the new table afterwards
        (await waiting).ShouldBe(expected);
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    [InlineData(IsolationLevel.RepeatableRead, false)]
    [InlineData(IsolationLevel.Serializable, false)]
    public async Task a_snapshot_older_than_the_copy_finds_the_new_table_empty_and_gets_no_error(IsolationLevel level, bool found)
    {
        var id = await BuildLiveAndShadowAsync();
        await ExecuteAsync($"create table {Shadow}.keep as select * from {Shadow}.{DocTable}; truncate {Shadow}.{DocTable}");

        // The transaction starts while the copy is still being built. It has not touched the live table, so it holds
        // no lock on it and the swap does not wait for it.
        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync(level);
        var pid = await ScalarAsync<int>(conn, "select pg_backend_pid()", tx);

        await ExecuteAsync($"insert into {Shadow}.{DocTable} select * from {Shadow}.keep");

        // The swap could know: pg_stat_activity shows a snapshot that cannot see the transaction that wrote the copy.
        // An idle read committed transaction can be listed as well, so waiting for these is safe but not exact.
        var tooOld = await ScalarAsync<bool>(
            $"select exists (select 1 from pg_stat_activity where pid = {pid} and backend_xmin::text::bigint <= (select max(xmin::text::bigint) from {Shadow}.{DocTable}))");
        if (!found) tooOld.ShouldBeTrue();

        await SwapAsync();

        (await ReadAsync(conn, ReadSource, id, tx)).ShouldBe(found ? "shadow" : null);
    }

    [Fact]
    public async Task a_serializable_marten_session_older_than_the_copy_loads_null_for_a_document_that_always_existed()
    {
        var id = await BuildLiveAndShadowAsync();
        await ExecuteAsync($"create table {Shadow}.keep as select * from {Shadow}.{DocTable}; truncate {Shadow}.{DocTable}");
        var store = SingleConnectionStore();

        await using var session = await store.LightweightSerializableSessionAsync();
        (await session.QueryAsync<int>("select 1")).Single().ShouldBe(1);

        await ExecuteAsync($"insert into {Shadow}.{DocTable} select * from {Shadow}.keep");
        await SwapAsync();

        (await session.LoadAsync<SwapDoc>(id)).ShouldBeNull();
    }

    [Fact]
    public async Task marten_queries_waiting_on_the_lock_read_the_new_table()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);

        // Warm everything up, so no schema check is part of what waits
        await using (var warmup = store.QuerySession())
        {
            await warmup.LoadAsync<SwapDoc>(id);
            await warmup.QueryAsync(new SwapDocById { Id = id });
        }

        await using var swap = await BeginSwapAsync();

        async Task<string> run(Func<IQuerySession, Task<SwapDoc>> query)
        {
            await using var session = store.QuerySession();
            return (await query(session)).Source;
        }

        var waiting = Task.WhenAll(
            run(s => s.LoadAsync<SwapDoc>(id)),
            run(s => s.Query<SwapDoc>().Where(x => x.Name == "Swap").SingleAsync()),
            run(s => s.QueryAsync(new SwapDocById { Id = id })));

        await WaitUntilBlockedByAsync(swap.Pid, 3);
        await swap.Transaction.CommitAsync();

        (await waiting).ShouldBe(["shadow", "shadow", "shadow"]);
    }

    [Fact]
    public async Task a_marten_write_waiting_on_the_lock_lands_in_the_new_table()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);
        await using (var warmup = store.QuerySession()) await warmup.LoadAsync<SwapDoc>(id);

        await using var swap = await BeginSwapAsync();

        await using var session = store.LightweightSession();
        session.Store(new SwapDoc { Id = id, Source = "late writer" });
        var saving = session.SaveChangesAsync();
        await WaitUntilBlockedByAsync(swap.Pid);
        await swap.Transaction.CommitAsync();
        await saving;

        (await ScalarAsync<string>($"select data ->> 'Source' from {Live}.{DocTable}")).ShouldBe("late writer");
        (await ScalarAsync<string>($"select data ->> 'Source' from {Retired}.{DocTable}")).ShouldBe("live");
    }
}
