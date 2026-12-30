using System.Diagnostics;
using JasperFx;
using Marten;
using Npgsql;
using Shouldly;

namespace MultiHostTests.SchemaSwap;

public class ReplicaSwapDoc
{
    public Guid Id { get; set; }
    public string Source { get; set; } = "";
}

/// <summary>
///     Question 6 of marten#6519: what the swap of a document table (<c>ALTER TABLE ... SET SCHEMA</c>, see
///     DocumentDbTests/SchemaSwap) does to the readers of a hot standby when it is replayed there.
/// </summary>
public class replicas_across_a_swap: MultiHostConfigurationContext, IAsyncLifetime
{
    private const string Table = "mt_doc_replicaswapdoc";
    private const string Servers = "Database=marten_testing;Username=user;password=password;Command Timeout=30;Pooling=false;Include Error Detail=true";
    private readonly Guid theId = Guid.NewGuid();

    private string Live => SchemaName;
    private string Shadow => SchemaName + "_shadow";
    private string Retired => SchemaName + "_retired";

    private string Swap => $"alter table {Live}.{Table} set schema {Retired}; alter table {Shadow}.{Table} set schema {Live};";
    private string ReadSource => $"select data ->> 'Source' from {Live}.{Table}";

    public async ValueTask InitializeAsync()
    {
        await using var primary = await primaryAsync();
        await executeAsync(primary, $"drop schema if exists {Shadow} cascade; drop schema if exists {Retired} cascade; create schema {Retired}");

        StoreOptions(opts => opts.AutoCreateSchemaObjects = AutoCreate.All);
        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            await using var store = new DocumentStore(new StoreOptions
            {
                DatabaseSchemaName = Live, AutoCreateSchemaObjects = AutoCreate.All
            }.WithDocumentsIn(schema, "Host=localhost;Port=5440;" + Servers));
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var session = store.LightweightSession();
            session.Store(new ReplicaSwapDoc { Id = theId, Source = source });
            await session.SaveChangesAsync();
        }

        await waitForReplayAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using (var standby = await standbyAsync())
        {
            await executeAsync(standby, "alter system reset max_standby_streaming_delay");
            await executeAsync(standby, "alter system reset hot_standby_feedback");
            await executeAsync(standby, "select pg_reload_conf()");
        }

        await using (var primary = await primaryAsync())
        {
            await executeAsync(primary, "set synchronous_commit = local");
            await executeAsync(primary, "alter system reset synchronous_standby_names");
            await executeAsync(primary, "select pg_reload_conf()");
        }

        Dispose();
    }

    [Fact]
    public async Task queries_on_the_replica_read_the_new_table_once_the_swap_is_replayed()
    {
        await using var standby = await standbyAsync();
        await using var prepared = new NpgsqlCommand(ReadSource, standby);
        await prepared.PrepareAsync();
        (await prepared.ExecuteScalarAsync()).ShouldBe("live");

        await using (var session = theStore.QuerySession())
        {
            (await session.LoadAsync<ReplicaSwapDoc>(theId))!.Source.ShouldBe("live");
        }

        await swapAsync();
        await waitForReplayAsync();

        (await prepared.ExecuteScalarAsync()).ShouldBe("shadow");
        await using (var session = theStore.QuerySession())
        {
            (await session.LoadAsync<ReplicaSwapDoc>(theId))!.Source.ShouldBe("shadow");
        }
    }

    [Theory]
    [InlineData("off")]
    [InlineData("on")]
    public async Task a_long_query_on_the_replica_holds_up_replay_and_new_readers_and_is_then_cancelled(string feedback)
    {
        await configureStandbyAsync(feedback);
        await using var reportConnection = await standbyAsync();
        var report = Should.ThrowAsync<PostgresException>(() =>
            scalarAsync<long>(reportConnection, $"select count(*) from (select pg_sleep(60) from {Live}.{Table} limit 1) t"));
        await waitForReportAsync();

        // The primary knows nothing about it: no lock timeout can fire there
        var clock = Stopwatch.StartNew();
        await swapAsync();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5));

        // Everybody who asks the replica for the table now waits for replay, which waits for the report
        await Task.Delay(300);
        await using var readerConnection = await standbyAsync();
        var waited = Stopwatch.StartNew();
        (await scalarAsync<string>(readerConnection, ReadSource)).ShouldBe("shadow");
        waited.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(1));

        var ex = await report;
        ex.SqlState.ShouldBe("40001");
        ex.MessageText.ShouldBe("canceling statement due to conflict with recovery");
        ex.Detail.ShouldBe("User was holding a relation lock for too long.");
    }

    [Fact]
    public async Task an_idle_transaction_on_the_replica_that_has_read_the_table_loses_its_connection()
    {
        await configureStandbyAsync("off");
        await using var idle = await standbyAsync();
        await using var tx = await idle.BeginTransactionAsync();
        await scalarAsync<string>(idle, ReadSource);

        await swapAsync();
        await waitForReplayAsync();

        var ex = await Should.ThrowAsync<PostgresException>(() => scalarAsync<string>(idle, ReadSource));
        ex.MessageText.ShouldBe("terminating connection due to conflict with recovery");
        idle.FullState.ShouldNotBe(System.Data.ConnectionState.Open);
    }

    [Theory]
    [InlineData("remote_apply", true)]
    [InlineData("on", false)]
    public async Task with_synchronous_commit_remote_apply_the_readers_of_the_primary_wait_for_the_replica_too(
        string synchronousCommit, bool primaryWaits)
    {
        await configureStandbyAsync("off");
        await using (var primary = await primaryAsync())
        {
            await executeAsync(primary, "alter system set synchronous_standby_names = '*'");
            await executeAsync(primary, "select pg_reload_conf()");
            await waitForAsync(primary, "select exists (select 1 from pg_stat_replication where sync_state = 'sync')");
        }

        await using var reportConnection = await standbyAsync();
        var report = Should.ThrowAsync<PostgresException>(() =>
            scalarAsync<long>(reportConnection, $"select count(*) from (select pg_sleep(60) from {Live}.{Table} limit 1) t"));
        await waitForReportAsync();

        var swapping = swapAsync($"set local synchronous_commit = {synchronousCommit};");
        await Task.Delay(300);

        await using var reader = await primaryAsync();
        var waited = Stopwatch.StartNew();
        (await scalarAsync<string>(reader, ReadSource)).ShouldBe("shadow");
        (waited.Elapsed > TimeSpan.FromSeconds(1)).ShouldBe(primaryWaits);

        await swapping;
        await report;
    }

    private async Task swapAsync(string first = "")
    {
        await using var primary = await primaryAsync();
        await executeAsync(primary, $"begin; {first} {Swap} commit;");
    }

    private async Task configureStandbyAsync(string feedback)
    {
        await using var standby = await standbyAsync();

        // 30 seconds by default
        await executeAsync(standby, "alter system set max_standby_streaming_delay = '2s'");
        await executeAsync(standby, $"alter system set hot_standby_feedback = {feedback}");
        await executeAsync(standby, "select pg_reload_conf()");
        await waitForAsync(standby, "select current_setting('max_standby_streaming_delay') = '2s'");
    }

    private async Task waitForReportAsync()
    {
        await using var standby = await standbyAsync();
        await waitForAsync(standby, "select exists (select 1 from pg_stat_activity where wait_event = 'PgSleep')");
    }

    private async Task waitForReplayAsync()
    {
        await using var primary = await primaryAsync();
        await using var standby = await standbyAsync();
        var lsn = await scalarAsync<string>(primary, "select pg_current_wal_lsn()::text");
        await waitForAsync(standby, $"select pg_last_wal_replay_lsn() >= '{lsn}'::pg_lsn");
    }

    private static async Task waitForAsync(NpgsqlConnection conn, string condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await scalarAsync<bool>(conn, condition))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException(condition);
            await Task.Delay(20);
        }
    }

    private static Task<NpgsqlConnection> primaryAsync() => openAsync("Host=localhost;Port=5440;" + Servers);
    private static Task<NpgsqlConnection> standbyAsync() => openAsync("Host=localhost;Port=5441;" + Servers);

    private static async Task<NpgsqlConnection> openAsync(string connectionString)
    {
        var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task executeAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> scalarAsync<T>(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}

internal static class ReplicaSwapStoreOptions
{
    public static StoreOptions WithDocumentsIn(this StoreOptions options, string schema, string connectionString)
    {
        options.Connection(connectionString);
        options.Schema.For<ReplicaSwapDoc>().DatabaseSchemaName(schema);
        return options;
    }
}
