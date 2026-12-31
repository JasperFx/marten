using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>
///     marten#6519: a switch that moves only the parents of partitioned tables needs two locks for a table instead of two
///     for each partition. The partitions stay attached and follow afterwards, one by one. These facts state what readers,
///     writers and prepared statements see in the meantime, in plain SQL: nothing here is a Marten feature.
/// </summary>
public class the_parents_move_and_the_partitions_follow: SchemaSwapContext
{
    private static readonly string[] Tenants = ["blue", "green", "red"];

    // Weasel adds a default partition to a list of declared ones. In the order the catalog queries return them
    private static readonly string[] Partitions = ["blue", "default", "green", "red"];

    private static void partitioned(StoreOptions opts)
    {
        opts.Schema.For<SwapDoc>().Index(x => x.Name)
            .MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue").AddPartition("green", "green"));
    }

    // The same document id for every tenant in both tables, with the table's name in Source
    private async Task<Guid> buildAsync()
    {
        var id = Guid.NewGuid();
        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            var store = StoreWithDocumentsIn(schema, partitioned);
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            foreach (var tenant in Tenants)
            {
                await using var session = store.LightweightSession(tenant);
                session.Store(new SwapDoc { Id = id, Source = source, Name = tenant, Number = 1 });
                await session.SaveChangesAsync();
            }
        }

        return id;
    }

    private string MoveParents => $"alter table {Live}.{DocTable} set schema {Retired}; alter table {Shadow}.{DocTable} set schema {Live}";

    private Task switchParentsAsync() => ExecuteAsync($"begin; {MoveParents}; commit");

    private Task<List<string>> waitingToFollowAsync() => ListAsync(
        $"select c.relname::text from pg_inherits i join pg_class c on c.oid = i.inhrelid where i.inhparent = '{Live}.{DocTable}'::regclass and c.relnamespace = '{Shadow}'::regnamespace order by 1");

    // One partition of each side in a transaction of its own, given up after 200 ms and tried again at the end
    private async Task followAsync(int atMost = int.MaxValue, int attempts = 50)
    {
        for (var i = 0; i < attempts && atMost > 0; i++)
        {
            foreach (var partition in await waitingToFollowAsync())
            {
                try
                {
                    await ExecuteAsync($"begin; set local lock_timeout = 200; alter table {Live}.{partition} set schema {Retired}; alter table {Shadow}.{partition} set schema {Live}; commit");
                    if (--atMost == 0) return;
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    // Somebody reads this one. The others go first
                }
            }

            if ((await waitingToFollowAsync()).Count == 0) return;
        }
    }

    private async Task everythingShouldBeInPlaceAsync()
    {
        (await waitingToFollowAsync()).ShouldBeEmpty();
        foreach (var schema in new[] { Live, Retired })
        {
            (await ListAsync($"select n.nspname || '.' || c.relname from pg_partition_tree('{schema}.{DocTable}') t join pg_class c on c.oid = t.relid join pg_namespace n on n.oid = c.relnamespace order by 1"))
                .ShouldBe(new[] { DocTable }.Concat(Partitions.Select(x => $"{DocTable}_{x}")).Select(x => $"{schema}.{x}"));
        }

        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Shadow}'::regnamespace")).ShouldBe(0);
    }

    // With the tenant, which PostgreSQL prunes to one partition, and without, which reads them all
    private string ReadTenant => $"select data ->> 'Source' from {Live}.{DocTable} where tenant_id = $2 and id = $1";
    private string ReadAll => $"select string_agg(distinct data ->> 'Source', ',') from {Live}.{DocTable} where id = $1 and $2 <> ''";

    private static NpgsqlCommand With(NpgsqlConnection conn, string sql, Guid id, string tenant, NpgsqlTransaction tx = null)
    {
        var command = new NpgsqlCommand(sql, conn, tx);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = tenant });
        return command;
    }

    private static async Task<string> ReadAsync(NpgsqlConnection conn, string sql, Guid id, string tenant = "red", NpgsqlTransaction tx = null)
    {
        await using var command = With(conn, sql, id, tenant, tx);
        return (string)await command.ExecuteScalarAsync();
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("force_generic_plan")]
    [InlineData("force_custom_plan")]
    public async Task an_automatically_prepared_statement_reads_the_new_table_at_every_step(string planCacheMode)
    {
        var id = await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: true));
        await ExecuteAsync(conn, $"set plan_cache_mode = {planCacheMode}");

        async Task shouldReadAsync(string expected)
        {
            foreach (var tenant in Tenants) (await ReadAsync(conn, ReadTenant, id, tenant)).ShouldBe(expected);
            (await ReadAsync(conn, ReadAll, id)).ShouldBe(expected);
        }

        const string prepared = "select name || ' ' || prepare_time from pg_prepared_statements where statement like '%Source%' and statement not like '%pg_prepared%' order by 1";
        for (var i = 0; i < 8; i++) await shouldReadAsync("live");
        var before = await ListAsync(conn, prepared);
        before.Count.ShouldBe(2);

        await switchParentsAsync();
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");

        await followAsync(atMost: 1);
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");

        await followAsync();
        await everythingShouldBeInPlaceAsync();
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");

        // The same server side statements all along: planned again, not prepared again
        (await ListAsync(conn, prepared)).ShouldBe(before);
    }

    [Fact]
    public async Task an_explicitly_prepared_command_writes_to_the_new_table_at_every_step()
    {
        var id = await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: false));
        await using var write = With(conn, $"update {Live}.{DocTable} set mt_dotnet_type = coalesce(mt_dotnet_type, '') || '+' where id = $1 and tenant_id = $2", id, "red");
        await write.PrepareAsync();

        await switchParentsAsync();
        (await write.ExecuteNonQueryAsync()).ShouldBe(1);
        await followAsync();
        (await write.ExecuteNonQueryAsync()).ShouldBe(1);

        (await ScalarAsync<string>($"select mt_dotnet_type from {Live}.{DocTable} where tenant_id = 'red'")).ShouldEndWith("++");
        (await ScalarAsync<string>($"select mt_dotnet_type from {Retired}.{DocTable} where tenant_id = 'red'")).ShouldNotEndWith("+");
    }

    [Fact]
    public async Task marten_reads_the_new_table_every_way_at_every_step()
    {
        var id = await buildAsync();
        var store = SingleConnectionStore(partitioned);

        async Task shouldReadAsync(string expected)
        {
            await using var session = store.QuerySession("red");
            var batch = session.CreateBatchQuery();
            var batched = batch.Load<SwapDoc>(id);
            await batch.Execute();
            new[]
            {
                (await session.LoadAsync<SwapDoc>(id)).Source,
                (await session.Query<SwapDoc>().Where(x => x.Name == "red").SingleAsync()).Source,
                (await session.QueryAsync(new SwapDocById { Id = id })).Source,
                (await batched).Source
            }.ShouldAllBe(x => x == expected);
        }

        for (var i = 0; i < 8; i++) await shouldReadAsync("live");
        await switchParentsAsync();
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");
        await followAsync(atMost: 1);
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");
        await followAsync();
        for (var i = 0; i < 8; i++) await shouldReadAsync("shadow");
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    [InlineData(IsolationLevel.RepeatableRead, false)]
    [InlineData(IsolationLevel.RepeatableRead, true)]
    [InlineData(IsolationLevel.Serializable, false)]
    [InlineData(IsolationLevel.Serializable, true)]
    public async Task a_statement_that_waits_for_the_switch_or_for_a_partition_reads_the_new_table(IsolationLevel level, bool autoPrepare)
    {
        var id = await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare));
        for (var i = 0; i < 8; i++) (await ReadAsync(conn, ReadTenant, id)).ShouldBe("live");

        // Both steps, with the transaction left open while the reader arrives
        foreach (var step in new[]
                 {
                     MoveParents,
                     $"alter table {Live}.{DocTable}_red set schema {Retired}; alter table {Shadow}.{DocTable}_red set schema {Live}"
                 })
        {
            await using var moving = await OpenAsync();
            await using var movingTx = await moving.BeginTransactionAsync();
            await ExecuteAsync(moving, step, movingTx);

            await using var tx = await conn.BeginTransactionAsync(level);
            var waiting = ReadAsync(conn, ReadTenant, id, tx: tx);
            await WaitUntilBlockedByAsync(moving.ProcessID);
            await movingTx.CommitAsync();

            (await waiting).ShouldBe("shadow");
            await tx.CommitAsync();
        }
    }

    [Fact]
    public async Task a_transaction_that_has_read_through_the_parent_stops_the_switch_until_it_ends()
    {
        var id = await buildAsync();
        await using var reader = await OpenAsync();
        await using var tx = await reader.BeginTransactionAsync();
        (await ReadAsync(reader, ReadTenant, id, tx: tx)).ShouldBe("live");

        var refused = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync($"begin; set local lock_timeout = 200; {MoveParents}; commit"));
        refused.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);

        (await ReadAsync(reader, ReadTenant, id, tx: tx)).ShouldBe("live");
        await tx.CommitAsync();
        await switchParentsAsync();
        (await ReadAsync(reader, ReadTenant, id)).ShouldBe("shadow");
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    public async Task a_transaction_that_has_read_a_partition_only_holds_up_that_one(IsolationLevel level)
    {
        var id = await buildAsync();
        await switchParentsAsync();

        await using var reader = await OpenAsync();
        await using var tx = await reader.BeginTransactionAsync(level);
        (await ReadAsync(reader, ReadTenant, id, tx: tx)).ShouldBe("shadow");

        await followAsync(attempts: 2);
        (await waitingToFollowAsync()).ShouldBe([$"{DocTable}_red"]);

        // It goes on, also with the partitions that have moved under it
        foreach (var tenant in Tenants) (await ReadAsync(reader, ReadTenant, id, tenant, tx)).ShouldBe("shadow");
        await tx.CommitAsync();

        await followAsync();
        await everythingShouldBeInPlaceAsync();
    }

    [Fact]
    public async Task a_vacuum_of_a_partition_is_not_in_the_way_of_the_switch()
    {
        await buildAsync();
        await using var vacuum = await OpenAsync();
        await using var tx = await vacuum.BeginTransactionAsync();
        await ExecuteAsync(vacuum, $"lock table {Live}.{DocTable}_red in share update exclusive mode", tx);

        await ExecuteAsync($"begin; set local lock_timeout = 200; {MoveParents}; commit");
        await followAsync(attempts: 2);
        (await waitingToFollowAsync()).ShouldBe([$"{DocTable}_red"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_crash_while_the_partitions_follow_leaves_something_that_works_and_can_be_finished(bool insideOne)
    {
        var id = await buildAsync();
        await switchParentsAsync();
        await followAsync(atMost: 1);

        if (insideOne)
        {
            await using var dying = await OpenAsync();
            await using var tx = await dying.BeginTransactionAsync();
            await ExecuteAsync(dying, $"alter table {Live}.{DocTable}_green set schema {Retired}", tx);
            await ExecuteAsync($"select pg_terminate_backend({dying.ProcessID})");
            await Should.ThrowAsync<Exception>(() => ExecuteAsync(dying, $"alter table {Shadow}.{DocTable}_green set schema {Live}", tx));
        }

        (await waitingToFollowAsync()).ShouldBe([$"{DocTable}_default", $"{DocTable}_green", $"{DocTable}_red"]);

        // What Marten makes of it: it reads and writes the new table, sees no drift, and its migration changes nothing
        var store = StoreWithDocumentsIn(Live, partitioned);
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        foreach (var tenant in Tenants)
        {
            await using var session = store.LightweightSession(tenant);
            var doc = await session.LoadAsync<SwapDoc>(id);
            doc.Source.ShouldBe("shadow");
            doc.Name = "written halfway";
            session.Store(doc);
            await session.SaveChangesAsync();
        }

        await followAsync();
        await everythingShouldBeInPlaceAsync();
        (await ScalarAsync<long>($"select count(*) from {Live}.{DocTable} where data ->> 'Name' = 'written halfway'")).ShouldBe(3);
        (await ScalarAsync<long>($"select count(*) from {Retired}.{DocTable} where data ->> 'Name' = 'written halfway'")).ShouldBe(0);
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task until_it_has_followed_a_partition_asked_for_by_its_own_name_is_the_old_one()
    {
        await buildAsync();
        await switchParentsAsync();
        (await ScalarAsync<string>($"select data ->> 'Source' from {Live}.{DocTable}_red")).ShouldBe("live");
        await followAsync();
        (await ScalarAsync<string>($"select data ->> 'Source' from {Live}.{DocTable}_red")).ShouldBe("shadow");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task readers_and_writers_all_the_way_through_see_the_old_table_and_then_the_new_one(bool autoPrepare)
    {
        var id = await buildAsync();
        var builder = new NpgsqlConnectionStringBuilder(ConnectionSource.ComplianceConnectionString)
        {
            MaxAutoPrepare = autoPrepare ? 20 : 0, AutoPrepareMinUsages = 2, ApplicationName = "swap" + Guid.NewGuid().ToString("N")[..8]
        };

        using var stop = new CancellationTokenSource();
        var written = new ConcurrentBag<(Guid Id, bool AfterSwitch)>();
        var switched = false;
        var reads = 0;

        async Task readAsync(string tenant)
        {
            await using var conn = await OpenAsync(builder.ConnectionString);
            var seen = "live";
            while (!stop.IsCancellationRequested)
            {
                var after = Volatile.Read(ref switched);
                var source = await ReadAsync(conn, ReadTenant, id, tenant);
                if (after || seen == "shadow") source.ShouldBe("shadow");
                source.ShouldNotBeNull();
                seen = source;
                Interlocked.Increment(ref reads);
            }

            seen.ShouldBe("shadow");
        }

        async Task writeAsync(string tenant)
        {
            await using var conn = await OpenAsync(builder.ConnectionString);
            while (!stop.IsCancellationRequested)
            {
                var after = Volatile.Read(ref switched);
                var added = Guid.NewGuid();
                await using var command = With(conn, $"insert into {Live}.{DocTable} (tenant_id, id, data) values ($2, $1, '{{\"Source\": \"written\"}}')", added, tenant);
                (await command.ExecuteNonQueryAsync()).ShouldBe(1);
                written.Add((added, after));
            }
        }

        var clients = Tenants.SelectMany(x => new[] { Task.Run(() => readAsync(x)), Task.Run(() => readAsync(x)), Task.Run(() => writeAsync(x)) }).ToArray();
        await Task.Delay(1000);
        await switchParentsAsync();
        Volatile.Write(ref switched, true);
        await Task.Delay(500);
        await followAsync();
        await everythingShouldBeInPlaceAsync();
        await Task.Delay(500);
        await stop.CancelAsync();
        await Task.WhenAll(clients);

        reads.ShouldBeGreaterThan(100);
        written.Count(x => x.AfterSwitch).ShouldBeGreaterThan(20);

        // Every acknowledged write is in one of the two tables, and in the new one when it began after the switch
        async Task<HashSet<Guid>> idsIn(string schema) =>
            (await ListAsync($"select id::text from {schema}.{DocTable} where data ->> 'Source' = 'written'")).Select(Guid.Parse).ToHashSet();
        var inNew = await idsIn(Live);
        var inOld = await idsIn(Retired);
        inNew.Overlaps(inOld).ShouldBeFalse();
        written.Select(x => x.Id).Where(x => !inNew.Contains(x) && !inOld.Contains(x)).ShouldBeEmpty();
        written.Where(x => x.AfterSwitch).Select(x => x.Id).Where(x => !inNew.Contains(x)).ShouldBeEmpty();
    }
}
