using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten.Events.Daemon.Switchover;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>
///     marten#6519: a composite projection with a table per member, and in each table a partition per tenant. What the switch
///     locks and how long it takes must not grow with the tenants, because everybody who reads the tables waits for it. The
///     partitions follow afterwards, a pair at a time, while the application reads and writes.
/// </summary>
/// <remarks>
///     MARTEN_SWITCH_TABLES, MARTEN_SWITCH_TENANTS and MARTEN_SWITCH_ROWS (in the first table) make it larger, to measure a
///     switch by hand. MARTEN_SWITCH_KEY_FIRST is there because the first of the two runs starts with cold caches.
/// </remarks>
public class many_partitions_and_several_tables: SchemaSwapContext
{
    private readonly ITestOutputHelper _output;
    private static int from(string variable, int otherwise) => int.TryParse(Environment.GetEnvironmentVariable(variable), out var number) ? number : otherwise;
    private readonly int _tables = from("MARTEN_SWITCH_TABLES", 4);
    private readonly int _tenants = from("MARTEN_SWITCH_TENANTS", 40);
    private readonly int _rows = from("MARTEN_SWITCH_ROWS", 0);

    public static TheoryData<bool> WithAndWithoutForeignKeys() => from("MARTEN_SWITCH_KEY_FIRST", 0) == 1 ? [true, false] : [false, true];

    public many_partitions_and_several_tables(ITestOutputHelper output) => _output = output;

    private SwitchoverGroup Group => new("Trips", 0,
        Enumerable.Range(0, _tables).Select(x => "Member" + x).Prepend("Trips").Select(x => new SwitchoverMember(x, 1)).ToList(),
        Enumerable.Range(0, _tables).Select(x => new SwitchoverTable("mt_doc_t" + x, Live, Shadow, Retired)).ToList());

    private static readonly SwitchoverSettings Options = new() { LockTimeout = 200.Milliseconds(), LockAttempts = 20, LockRetryDelay = 50.Milliseconds() };

    private async Task buildAsync(bool foreignKeys)
    {
        var store = SeparateStore(opts =>
        {
            opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async);
            opts.Projections.EnableSwitchover = true;
        });
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await ExecuteAsync($"create schema if not exists {Shadow}");

        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            for (var table = 0; table < _tables; table++)
            {
                var name = $"{schema}.mt_doc_t{table}";
                await ExecuteAsync(
                    $"create table {name} (tenant_id varchar not null, id int not null, source varchar, data jsonb, constraint pkey_t{table} primary key (tenant_id, id)) partition by list (tenant_id); " +
                    string.Concat(Enumerable.Range(0, 4).Select(x => $"create index t{table}_idx{x} on {name} ((data ->> 'f{x}')); ")));

                // A transaction for all of them would need more locks than there are
                foreach (var some in Enumerable.Range(0, _tenants).Chunk(50))
                {
                    var sql = new StringBuilder();
                    foreach (var tenant in some) sql.Append($"create table {name}_x{tenant} partition of {name} for values in ('x{tenant}'); ");
                    sql.Append($"insert into {name} select 'x' || t, n, '{source}', '{{\"f0\": 1}}' from unnest(array[{string.Join(",", some)}]) t, generate_series(1, 5) n;");
                    await ExecuteAsync(sql.ToString());
                }

                if (_rows > 0 && table == 0)
                {
                    await ExecuteAsync($"insert into {name} select 'x' || n % {_tenants}, 1000000 + n, '{source}', jsonb_build_object('f0', n, 'f1', md5(n::text), 'text', repeat(md5(n::text), 10)) from generate_series(1, {_rows}) n; analyze {name}");
                }
            }
        }

        if (foreignKeys)
        {
            // The live side only. A table outside of the projection that refers to one of its tables
            await ExecuteAsync(
                $"create table {Live}.outside (tenant_id varchar, id int primary key, trip int, constraint fk_trip foreign key (tenant_id, trip) references {Live}.mt_doc_t0 (tenant_id, id)); " +
                $"insert into {Live}.outside select 'x' || t, t, 1 from generate_series(0, {_tenants - 1}) t; " +
                $"insert into {Live}.outside select tenant_id, id, id from {Live}.mt_doc_t0 where id > 1000000");
        }

        foreach (var member in Group.Members)
        {
            await ExecuteAsync($"insert into {Live}.mt_event_progression (name, last_seq_id) values ('{member.Name}:All', 10), ('{member.Name}~copy:All', 10)");
        }

        await ExecuteAsync($"insert into {Live}.mt_projection_copies (projection_name, version, revision, data, tables) values ('Trips', 0, 5, '{{}}', '{Group.TablesToJson()}')");
    }

    [Theory]
    [MemberData(nameof(WithAndWithoutForeignKeys))]
    public async Task a_switch_under_traffic(bool foreignKeys)
    {
        await buildAsync(foreignKeys);
        using var stop = new CancellationTokenSource();
        var longest = TimeSpan.Zero;
        var statements = 0;

        // Every statement reads all tables of a tenant, so it finds the old ones or the new ones and never a mixture
        async Task trafficAsync(int number)
        {
            var random = new Random(number);
            await using var conn = await OpenAsync();
            while (!stop.IsCancellationRequested)
            {
                var tenant = "x" + random.Next(_tenants);
                var clock = Stopwatch.StartNew();
                var sources = await ScalarAsync<string>(conn, $"select string_agg(distinct source, ',') from ({Group.Tables.Select(x => $"select source, id from {x} where tenant_id = '{tenant}'").Join(" union all ")}) a where id <= 5");
                if (sources is not ("live" or "shadow")) throw new Exception($"Tenant {tenant} read from: {sources}");
                await ExecuteAsync(conn, $"insert into {Live}.mt_doc_t1 values ('{tenant}', {1000 + random.Next(100000)}, 'application', '{{}}') on conflict do nothing");
                Interlocked.Increment(ref statements);
                lock (stop) if (clock.Elapsed > longest) longest = clock.Elapsed;
            }
        }

        var traffic = Enumerable.Range(0, 4).Select(x => Task.Run(() => trafficAsync(x))).ToArray();
        await Task.Delay(300.Milliseconds());

        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "set search_path = ''");
        var findings = new SwitchFindings();
        long locks = 0;
        var clock = Stopwatch.StartNew();
        var (outcome, keys) = await new TableSwitch(Options, Live)
        {
            BeforeCommit = async (conn, tx) => locks = await ScalarAsync<long>(conn, "select count(*) from pg_catalog.pg_locks where pid = pg_catalog.pg_backend_pid()", tx)
        }.ExecuteAsync(connection, new TableSwitchRequest(Group, TablePlace.Shadow, 5, _ => "{}", [new LivePosition("Trips:All", 10)], null, 30.Seconds()), findings, default);
        var switched = clock.Elapsed;
        outcome.ShouldBe(SwitchOutcome.Switched, findings.Problems.Select(x => x.Message).Join("\n"));
        var longestUntilThen = longest;

        await TableSwitch.ValidateAsync(connection, keys, findings, default);
        clock.Restart();
        var left = await new PartitionFollower(Group.Tables, Options).FollowAsync(connection, 60.Seconds(), findings, default);
        var followed = clock.Elapsed;
        await stop.CancelAsync();
        await Task.WhenAll(traffic);

        _output.WriteLine($"{_tables} tables, {_tenants} tenants, {_rows} rows in the largest, foreign key {foreignKeys}: {locks} locks, switch {switched.TotalMilliseconds:N0} ms with its checks, " +
                          $"longest statement of the application {longestUntilThen.TotalMilliseconds:N0} ms during the switch and {longest.TotalMilliseconds:N0} ms in all, " +
                          $"{2 * _tables * _tenants} partitions followed in {followed.TotalMilliseconds:N0} ms, {statements} rounds of traffic");
        left.ShouldBe(0);
        findings.Notices.ShouldBeEmpty();

        foreach (var table in Group.Tables)
        {
            (await ListAsync($"select distinct source from {table} where id <= 5")).ShouldBe(["shadow"]);
            foreach (var schema in new[] { Live, Retired })
            {
                (await ScalarAsync<long>($"select count(*) from pg_inherits i join pg_class c on c.oid = i.inhrelid where i.inhparent = '{schema}.{table.Name}'::regclass and c.relnamespace = '{schema}'::regnamespace")).ShouldBe(_tenants);
            }
        }

        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Shadow}'::regnamespace")).ShouldBe(0);

        // Everything outside of the tables themselves, whatever the number of tenants
        if (!foreignKeys)
        {
            locks.ShouldBeLessThan(20 * _tables + 60);
            return;
        }

        (await ScalarAsync<bool>($"select convalidated from pg_constraint where conname = 'fk_trip' and conrelid = '{Live}.outside'::regclass and confrelid = '{Live}.mt_doc_t0'::regclass")).ShouldBeTrue();
        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync($"insert into {Live}.outside values ('x0', 999999, 999999)"))).SqlState.ShouldBe(PostgresErrorCodes.ForeignKeyViolation);
    }
}
