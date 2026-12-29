using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public record SwapCounted;

public class SwapCounter
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public partial class SwapCounterProjection: SingleStreamProjection<SwapCounter, Guid>
{
    public void Apply(SwapCounted e, SwapCounter counter) => counter.Count++;
}

/// <summary>Questions 1 and 8 of marten#6519: what the swap waits for, and who waits for the swap.</summary>
public class the_lock_of_a_swap: SchemaSwapContext
{
    private string Swap =>
        $"alter table {Live}.{DocTable} set schema {Retired}; alter table {Shadow}.{DocTable} set schema {Live}";

    [Fact]
    public async Task an_open_transaction_that_has_read_the_table_stops_the_swap_until_it_ends()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);
        await using var session = await store.LightweightSerializableSessionAsync();
        (await session.LoadAsync<SwapDoc>(id)).Source.ShouldBe("live");

        var attempt = $"begin; set local lock_timeout = '100ms'; {Swap}; commit;";
        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(attempt))).SqlState
            .ShouldBe(PostgresErrorCodes.LockNotAvailable);

        // The session is idle: it is the open transaction that holds the lock, not a running query
        await session.DisposeAsync();
        await ExecuteAsync(attempt);
    }

    [Fact]
    public async Task readers_queue_behind_a_swap_that_is_itself_waiting_and_go_on_when_it_gives_up()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);
        await using (var warmup = store.QuerySession()) await warmup.LoadAsync<SwapDoc>(id);

        // A long report
        await using var report = await OpenAsync();
        await using var reportTx = await report.BeginTransactionAsync();
        await ScalarAsync<long>(report, $"select count(*) from {Live}.{DocTable}", reportTx);

        await using var swapper = await OpenAsync();
        var pid = await ScalarAsync<int>(swapper, "select pg_backend_pid()");
        var attempt = ExecuteAsync(swapper, $"begin; set local lock_timeout = '1500ms'; {Swap}; commit;");

        await using var session = store.QuerySession();
        await Task.Delay(100);
        var reader = session.LoadAsync<SwapDoc>(id);
        await WaitUntilBlockedByAsync(pid);

        (await Should.ThrowAsync<PostgresException>(() => attempt)).SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        (await reader).Source.ShouldBe("live");
        await reportTx.CommitAsync();
    }

    [Fact]
    public async Task a_weaker_lock_first_keeps_other_ddl_and_vacuum_away_and_stops_no_reader_or_writer()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);

        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await ExecuteAsync(conn, $"lock table {Live}.{DocTable} in share update exclusive mode", tx);

        // Reads and writes go on
        await using (var session = store.LightweightSession())
        {
            (await session.LoadAsync<SwapDoc>(id)).Source.ShouldBe("live");
            session.Store(new SwapDoc { Id = id, Source = "live, written meanwhile" });
            await session.SaveChangesAsync();
        }

        // VACUUM does not
        await using (var vacuum = await OpenAsync(ConnectionSource.ConnectionString + ";Options=-c lock_timeout=100ms"))
        {
            (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(vacuum, $"vacuum {Live}.{DocTable}")))
                .SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        }

        // A failed attempt at the exclusive lock inside a savepoint gives back that lock only
        await using (var report = await OpenAsync())
        await using (var reportTx = await report.BeginTransactionAsync())
        {
            await ScalarAsync<long>(report, $"select count(*) from {Live}.{DocTable}", reportTx);
            await tx.SaveAsync("attempt");
            await ExecuteAsync(conn, "set local lock_timeout = '100ms'", tx);
            (await Should.ThrowAsync<PostgresException>(() =>
                ExecuteAsync(conn, $"lock table {Live}.{DocTable} in access exclusive mode", tx))).SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            await tx.RollbackAsync("attempt");
        }

        (await ScalarAsync<string>(conn, $"select string_agg(mode, ',') from pg_locks where pid = pg_backend_pid() and relation = '{Live}.{DocTable}'::regclass", tx))
            .ShouldBe("ShareUpdateExclusiveLock");

        await ExecuteAsync(conn, Swap, tx);
        await tx.CommitAsync();
        await using var after = store.QuerySession();
        (await after.LoadAsync<SwapDoc>(id)).Source.ShouldBe("shadow");
    }

    [Fact]
    public async Task two_tables_locked_in_the_opposite_order_of_a_reader_deadlock_and_the_lock_timeout_makes_the_swap_the_victim()
    {
        await BuildLiveAndShadowAsync();
        await ExecuteAsync($"create table {Live}.other (id int)");

        await using var reader = await OpenAsync();
        await using var readerTx = await reader.BeginTransactionAsync();
        await ScalarAsync<long>(reader, $"select count(*) from {Live}.{DocTable}", readerTx);

        await using var swapper = await OpenAsync();
        await using var swapTx = await swapper.BeginTransactionAsync();
        await ExecuteAsync(swapper, $"set local lock_timeout = '300ms'; lock table {Live}.other in access exclusive mode", swapTx);
        var swapPid = await ScalarAsync<int>(swapper, "select pg_backend_pid()", swapTx);

        var second = ScalarAsync<long>(reader, $"select count(*) from {Live}.other", readerTx);
        await WaitUntilBlockedByAsync(swapPid);

        // Shorter than deadlock_timeout (1s), so the reader is never the one that is cancelled
        (await Should.ThrowAsync<PostgresException>(() =>
            ExecuteAsync(swapper, $"lock table {Live}.{DocTable} in access exclusive mode", swapTx))).SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        await swapTx.RollbackAsync();

        (await second).ShouldBe(0);
    }

    [Fact]
    public async Task a_daemon_batch_that_missed_the_pause_writes_nothing_to_the_new_table()
    {
        const string counters = "mt_doc_swapcounter";
        var recorder = new BatchRecorder();
        void project(StoreOptions opts, string schema)
        {
            opts.Projections.Add<SwapCounterProjection>(ProjectionLifecycle.Async);
            opts.Schema.For<SwapCounter>().DatabaseSchemaName(schema);
            opts.Logger(recorder);
        }

        var store = SeparateStore(opts => project(opts, Live));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await SeparateStore(opts => project(opts, Shadow)).Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var stream = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(stream, new SwapCounted(), new SwapCounted());
            await session.SaveChangesAsync();
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        // The copy stops one event short of the live shard, and the swap records that
        await ExecuteAsync($"insert into {Shadow}.{counters} select * from {Live}.{counters}");
        var shard = await ScalarAsync<string>($"select name from {Live}.mt_event_progression where name like 'SwapCounter%'");
        await using (var swap = await BeginSwapAsync(counters))
        {
            await ExecuteAsync(swap.Connection, $"update {Live}.mt_event_progression set last_seq_id = 1 where name = '{shard}'", swap.Transaction);
            await swap.Transaction.CommitAsync();
        }

        recorder.Clear();
        await using (var session = store.LightweightSession())
        {
            session.Events.Append(stream, new SwapCounted());
            await session.SaveChangesAsync();
        }

        // The running agent still believes it is at 2
        var failure = await recorder.WaitForAsync(x => x.Any(sql => sql.Contains("mt_event_progression set last_seq_id") ), 30.Seconds());
        await daemon.StopAllAsync();

        (await ScalarAsync<long>($"select last_seq_id from {Live}.mt_event_progression where name = '{shard}'")).ShouldBe(1);
        (await ScalarAsync<string>($"select data ->> 'Count' from {Live}.{counters}")).ShouldBe("2");

        // The batch updates its progression before it writes a document. A swap that takes the table first and the
        // progression row second therefore locks the two in the opposite order.
        var progression = Array.FindIndex(failure, x => x.Contains("mt_event_progression set last_seq_id"));
        var document = Array.FindIndex(failure, x => x.Contains(counters));
        progression.ShouldBeLessThan(document);
    }

    private sealed class BatchRecorder: IMartenLogger, IMartenSessionLogger
    {
        private readonly List<string[]> _batches = [];

        public void Clear()
        {
            lock (_batches) _batches.Clear();
        }

        public async Task<string[]> WaitForAsync(Func<string[], bool> match, TimeSpan timeout)
        {
            var giveUp = DateTime.UtcNow.Add(timeout);
            while (DateTime.UtcNow < giveUp)
            {
                lock (_batches)
                {
                    if (_batches.FirstOrDefault(match) is { } found) return found;
                }

                await Task.Delay(25);
            }

            throw new TimeoutException("No such batch");
        }

        public IMartenSessionLogger StartSession(IQuerySession session) => this;
        public void SchemaChange(string sql) { }
        public void LogSuccess(NpgsqlCommand command) { }
        public void LogFailure(NpgsqlCommand command, Exception ex) { }
        public void LogSuccess(NpgsqlBatch batch) => record(batch);
        public void LogFailure(NpgsqlBatch batch, Exception ex) => record(batch);
        public void LogFailure(Exception ex, string message) { }
        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit) { }
        public void OnBeforeExecute(NpgsqlCommand command) { }
        public void OnBeforeExecute(NpgsqlBatch batch) { }

        private void record(NpgsqlBatch batch)
        {
            lock (_batches) _batches.Add(batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(x => x.CommandText).ToArray());
        }
    }
}
