using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Daemon.Switchover;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public class SwapItem
{
    public Guid Id { get; set; }
    public string Source { get; set; }
}

public class SwapOrder
{
    public Guid Id { get; set; }
    public Guid? ItemId { get; set; }
}

/// <summary>
///     marten#6519: the transaction in which a copy takes the place of the live tables, for a composite projection with two
///     members and a table each. The progression rows and the record are written by the test, so nothing runs here but the
///     switch and whoever is in its way.
/// </summary>
public class switching_a_group_of_tables: SchemaSwapContext
{
    private const string ItemTable = "mt_doc_swapitem";
    private const string OrderTable = "mt_doc_swaporder";
    private static readonly string[] Tenants = ["blue", "green", "red"];
    private static readonly string[] Members = ["Trips", "TripDay", "TripTotal"];

    private readonly SwitchoverSettings _options = new()
    {
        LockTimeout = 100.Milliseconds(), LockAttempts = 3, LockRetryDelay = 50.Milliseconds(), OlderTransactionTimeout = 200.Milliseconds()
    };

    private Guid _id;

    private SwitchoverGroup Group => new("Trips", 0, Members.Select(x => new SwitchoverMember(x, 1)).ToList(),
        new[] { DocTable, ItemTable }.Select(x => new SwitchoverTable(x, Live, Shadow, Retired)).ToList());

    private DocumentStore storeOn(string schema, bool partitioned) => StoreWithDocumentsIn(schema, opts =>
    {
        opts.Projections.Add(new SwapScoreProjection(1), ProjectionLifecycle.Async);
        opts.Projections.EnableSwitchover = true;
        opts.Schema.For<SwapItem>().DatabaseSchemaName(schema);
        opts.Schema.For<SwapOrder>().DatabaseSchemaName(Live);
        if (partitioned)
        {
            foreach (var part in new Action<StoreOptions>[]
                     {
                         o => o.Schema.For<SwapDoc>().MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue").AddPartition("green", "green")),
                         o => o.Schema.For<SwapItem>().MultiTenantedWithPartitioning(x => x.ByList().AddPartition("red", "red").AddPartition("blue", "blue").AddPartition("green", "green"))
                     }) part(opts);
        }
        else
        {
            opts.Schema.For<SwapDoc>().Index(x => x.Name);
        }
    });

    private async Task buildAsync(bool partitioned = false)
    {
        _id = Guid.NewGuid();
        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            var store = storeOn(schema, partitioned);
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            foreach (var tenant in partitioned ? Tenants : [JasperFx.StorageConstants.DefaultTenantId])
            {
                await using var session = store.LightweightSession(tenant);
                session.Store(new SwapDoc { Id = _id, Source = source, Name = tenant });
                session.Store(new SwapItem { Id = _id, Source = source });
                await session.SaveChangesAsync();
            }
        }

        foreach (var member in Members)
        {
            await ExecuteAsync($"insert into {Live}.mt_event_progression (name, last_seq_id) values ('{member}:All', 10), ('{member}~copy:All', 10)");
        }

        await ExecuteAsync($"insert into {Live}.mt_projection_copies (projection_name, version, revision, data, tables) values ('Trips', 0, 5, '{{\"state\": \"switching\"}}', '{Group.TablesToJson()}')");
    }

    private async Task<(SwitchOutcome Outcome, SwitchFindings Findings, IReadOnlyList<ReferencingKey> Keys)> switchAsync(TablePlace copyIsIn = TablePlace.Shadow,
        long revision = 5, long position = 10, Func<NpgsqlConnection, NpgsqlTransaction, Task> beforeCommit = null, double seconds = 10)
    {
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, "set search_path = ''");
        var findings = new SwitchFindings();
        var request = new TableSwitchRequest(Group, copyIsIn, revision, _ => "{\"state\": \"switched\"}", [new LivePosition("Trips:All", position)], null, TimeSpan.FromSeconds(seconds));
        var (outcome, keys) = await new TableSwitch(_options, Live) { BeforeCommit = beforeCommit }.ExecuteAsync(conn, request, findings, default);
        return (outcome, findings, keys);
    }

    private async Task<int> followAsync(SwitchFindings findings = null)
    {
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, "set search_path = ''");
        return await new PartitionFollower(Group.Tables, _options).FollowAsync(conn, 1.Seconds(), findings ?? new SwitchFindings(), default);
    }

    private static string codes(SwitchFindings findings) => findings.Problems.Select(x => x.Code).Distinct().Order().Join(",");

    private static void shouldHaveSwitched((SwitchOutcome Outcome, SwitchFindings Findings, IReadOnlyList<ReferencingKey> Keys) result)
        => result.Outcome.ShouldBe(SwitchOutcome.Switched, result.Findings.Problems.Select(x => x.Message).Join("\n"));

    // Both tables always change places together
    private async Task sourcesShouldBeAsync(string schema, string expected)
    {
        foreach (var table in new[] { DocTable, ItemTable })
        {
            (await ScalarAsync<string>($"select string_agg(distinct data ->> 'Source', ',') from {schema}.{table}")).ShouldBe(expected);
        }
    }

    private async Task nothingShouldHaveChangedAsync()
    {
        await sourcesShouldBeAsync(Live, "live");
        await sourcesShouldBeAsync(Shadow, "shadow");
        (await ScalarAsync<long>($"select revision from {Live}.mt_projection_copies")).ShouldBe(5);
        (await ScalarAsync<long>($"select coalesce(sum(generation), 0)::bigint from {Live}.mt_projection_generations")).ShouldBe(0);
        (await ScalarAsync<long>($"select count(*) from pg_class where relnamespace = '{Retired}'::regnamespace")).ShouldBe(0);
    }

    [Fact]
    public async Task forward_and_back()
    {
        await buildAsync();
        shouldHaveSwitched(await switchAsync());
        await sourcesShouldBeAsync(Live, "shadow");
        await sourcesShouldBeAsync(Retired, "live");
        (await ScalarAsync<string>($"select revision || ' ' || (data ->> 'state') from {Live}.mt_projection_copies")).ShouldBe("6 switched");
        (await ListAsync($"select projection_name || ' ' || version || ' ' || generation from {Live}.mt_projection_generations order by projection_name collate \"C\""))
            .ShouldBe(["TripDay 1 1", "TripTotal 1 1", "Trips 1 1"]);
        await storeOn(Live, false).Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        shouldHaveSwitched(await switchAsync(TablePlace.Retired, revision: 6));
        await sourcesShouldBeAsync(Live, "live");
        await sourcesShouldBeAsync(Shadow, "shadow");
        (await ListAsync($"select distinct generation::text from {Live}.mt_projection_generations")).ShouldBe(["2"]);
    }

    [Fact]
    public async Task a_member_that_was_switched_more_often_gives_all_of_them_its_number()
    {
        await buildAsync();
        await ExecuteAsync($"insert into {Live}.mt_projection_generations (projection_name, version, generation) values ('TripDay', 1, 7)");
        shouldHaveSwitched(await switchAsync());
        (await ListAsync($"select distinct generation::text from {Live}.mt_projection_generations")).ShouldBe(["8"]);
    }

    [Theory]
    [InlineData("create trigger t before update on {0}.mt_doc_swapdoc for each row execute function suppress_redundant_updates_trigger()", "trigger")]
    [InlineData("create view {0}.v as select id from {0}.mt_doc_swapitem", "view")]
    [InlineData("create view {1}.v as select id from {1}.mt_doc_swapitem", "view")]
    [InlineData("create function {0}.f() returns bigint language sql return (select count(*) from {0}.mt_doc_swapdoc)", "parsed-function")]
    [InlineData("create publication " + Publication + " for table {0}.mt_doc_swapdoc", "publication")]
    [InlineData("create publication " + Publication + " for tables in schema {0}", "publication")]
    [InlineData("create publication " + Publication + " for all tables", "publication")]
    [InlineData("alter table {0}.mt_doc_swaporder enable row level security; create policy p on {0}.mt_doc_swaporder using (exists (select 1 from {0}.mt_doc_swapdoc))", "policy")]
    [InlineData("alter table {0}.mt_doc_swapdoc add column extra text", "columns-differ")]
    [InlineData("alter table {0}.mt_doc_swapdoc enable row level security", "row-security-differs")]
    [InlineData("create table {2}.mt_doc_swapitem (id int)", "retired-schema-in-use")]
    [InlineData("alter table {1}.mt_doc_swapitem rename to something_else", "copy-table-missing")]
    [InlineData("drop trigger mt_guard_projection_progress on {0}.mt_event_progression", "guard-missing")]
    [InlineData("update {0}.mt_event_progression set last_seq_id = 9 where name = 'TripDay~copy:All'", "not-same-position")]
    [InlineData("update {0}.mt_event_progression set last_seq_id = 11 where name = 'TripTotal:All'", "not-same-position")]
    [InlineData("insert into {0}.mt_event_progression (name, last_seq_id) values ('TripDay:All:blue', 3)", "not-same-position")]
    [InlineData("insert into {0}.mt_parked_identities (projection_name, projection_version, shard_key, tenant_id, identity, identity_type, first_failing_seq, resume_after, failure_category) values ('TripTotal', 1, 'All', '*DEFAULT*', 'x', 'string', 1, 1, 'Other')", "parked-identities")]
    public async Task refused_with_the_live_tables_as_they_were(string sql, string code)
    {
        if (sql.Contains("for tables in schema")) await SkipBeforePostgreSql15Async();
        await buildAsync();
        await ExecuteAsync(string.Format(sql, Live, Shadow, Retired));
        try
        {
            var (outcome, findings, _) = await switchAsync();
            outcome.ShouldBe(SwitchOutcome.Refused);
            codes(findings).ShouldBe(code);
            (await ScalarAsync<long>($"select revision from {Live}.mt_projection_copies")).ShouldBe(5);
            await using var session = storeOn(Live, false).QuerySession();
            (await session.LoadAsync<SwapDoc>(_id)).Source.ShouldBe("live");
        }
        finally
        {
            await ExecuteAsync($"drop publication if exists {Publication}");
        }
    }

    [Fact]
    public async Task no_progress_is_the_same_as_position_zero()
    {
        await buildAsync();
        await ExecuteAsync($"insert into {Live}.mt_event_progression (name, last_seq_id) values ('Trips:All:blue', 0)");
        shouldHaveSwitched(await switchAsync());
    }

    [Theory]
    [InlineData("delete from {0}.mt_event_progression where name = 'TripDay:All'", 1)]
    [InlineData("update {0}.mt_event_progression set last_seq_id = 3 where name = 'TripDay:All'", 1)]
    [InlineData("delete from {0}.mt_event_progression where name in ('TripDay:All', 'TripTotal:All')", 2)]
    public async Task live_members_that_an_earlier_marten_left_behind_get_the_position_of_their_composite(string sql, int howMany)
    {
        await buildAsync();
        await ExecuteAsync(string.Format(sql, Live));
        var result = await switchAsync();
        shouldHaveSwitched(result);
        result.Findings.Notices.Where(x => x.Code == "member-positions-set").Select(x => (x.Shard, x.Member))
            .ShouldBe(new[] { ("TripDay:All", "TripDay"), ("TripTotal:All", "TripTotal") }.Take(howMany));
        (await ListAsync($"select name || ' ' || last_seq_id from {Live}.mt_event_progression where name not like '%~copy%' order by name collate \"C\""))
            .ShouldBe(["TripDay:All 10", "TripTotal:All 10", "Trips:All 10"]);

        // And there is nothing left to do on the way back
        result = await switchAsync(TablePlace.Retired, revision: 6);
        shouldHaveSwitched(result);
        result.Findings.Notices.ShouldNotContain(x => x.Code == "member-positions-set");
    }

    // A member of the copy without a row may never have stored anything, and its tables would go live empty
    [Theory]
    [InlineData("TripDay~copy:All")]
    [InlineData("TripTotal~copy:All")]
    [InlineData("Trips:All")]
    [InlineData("Trips~copy:All")]
    public async Task a_copy_without_the_position_of_a_member_and_a_composite_without_its_own_are_refused(string row)
    {
        await buildAsync();
        await ExecuteAsync($"delete from {Live}.mt_event_progression where name = '{row}'");
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("not-same-position");
        await nothingShouldHaveChangedAsync();
    }

    [Fact]
    public async Task somebody_who_holds_on_to_a_table_is_named_and_nothing_changes()
    {
        await buildAsync();
        await using var blocker = await OpenAsync(new NpgsqlConnectionStringBuilder(ConnectionSource.ComplianceConnectionString) { ApplicationName = "nightly-report" }.ConnectionString);
        await using var tx = await blocker.BeginTransactionAsync();
        await ExecuteAsync(blocker, $"lock table {Live}.{ItemTable} in access share mode", tx);

        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("lock-timeout");
        findings.Problems.ShouldContain(x => x.Message.Contains("nightly-report") && x.Message.Contains(blocker.ProcessID.ToString()));
        await tx.RollbackAsync();
        await nothingShouldHaveChangedAsync();
        shouldHaveSwitched(await switchAsync());
    }

    // No transaction holds on for long, but there is always one. Whoever comes while an attempt waits is behind it in the
    // queue, so an attempt has to give up soon, and its successors must not add up to one long pause
    [Fact]
    public async Task a_table_that_is_never_free_is_given_up_and_nobody_waits_longer_than_an_attempt()
    {
        await buildAsync();
        using var stop = new CancellationTokenSource();
        var longest = TimeSpan.Zero;
        async Task readAsync(int number)
        {
            var random = new Random(number);
            await using var conn = await OpenAsync();
            while (!stop.IsCancellationRequested)
            {
                await using var tx = await conn.BeginTransactionAsync();
                var clock = Stopwatch.StartNew();
                (await ScalarAsync<long>(conn, $"select count(*) from {Live}.{ItemTable}", tx)).ShouldBe(1);
                lock (stop) if (clock.Elapsed > longest) longest = clock.Elapsed;
                await Task.Delay(random.Next(300, 500));
                await tx.CommitAsync();
            }
        }

        var readers = Enumerable.Range(0, 8).Select(x => Task.Run(() => readAsync(x))).ToArray();
        await Task.Delay(500.Milliseconds());
        _options.LockAttempts = 10;

        // Every reader's transaction that began before the switch counts as older as soon as anything is written on the
        // server (see above). They end within half a second, and the switch waits for them as it does in an application
        await somethingIsWrittenAsync();
        _options.OlderTransactionTimeout = 2.Seconds();
        var switching = Stopwatch.StartNew();
        var (outcome, findings, _) = await switchAsync();
        switching.Stop();
        await stop.CancelAsync();
        await Task.WhenAll(readers);

        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("lock-timeout", findings.Problems.Select(x => x.Message).Join("\n"));
        switching.Elapsed.ShouldBeGreaterThan(1.Seconds());
        longest.ShouldBeLessThan(600.Milliseconds());
        await nothingShouldHaveChangedAsync();
        shouldHaveSwitched(await switchAsync());
    }

    // Any transaction on the server, in whichever database, moves the transaction ids on
    private static async Task somethingIsWrittenAsync()
        => await ScalarAsync<string>("select pg_catalog.pg_current_xact_id()::text");

    // At read committed the next statement would see the copy. But PostgreSQL doesn't show the isolation level, so a
    // transaction that only waits between two statements counts as well, once anything was written after it began
    [Fact]
    public async Task an_idle_transaction_counts_as_older_once_anything_was_written()
    {
        await buildAsync();
        await using var idle = await OpenAsync();
        await using var tx = await idle.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await ScalarAsync<long>(idle, "select count(*) from pg_class", tx);

        await somethingIsWrittenAsync();
        _options.OlderTransactionTimeout = TimeSpan.Zero;
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("old-snapshot");
        findings.Problems[0].Message.ShouldContain($"pid {idle.ProcessID}");
        findings.Problems[0].Message.ShouldContain("idle in transaction");
        await nothingShouldHaveChangedAsync();

        await tx.CommitAsync();
        shouldHaveSwitched(await switchAsync());
    }

    [Fact]
    public async Task an_older_snapshot_is_waited_for_and_then_named()
    {
        await buildAsync();
        await using var older = await OpenAsync();
        await using var tx = await older.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await ScalarAsync<long>(older, "select count(*) from pg_class", tx);

        // A copy whose rows this snapshot can't see
        await ExecuteAsync($"update {Shadow}.{DocTable} set data = data");
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("old-snapshot");
        findings.Problems[0].Message.ShouldContain(older.ProcessID.ToString());
        await nothingShouldHaveChangedAsync();

        _options.OlderTransactionTimeout = 10.Seconds();
        var switching = switchAsync();
        await Task.Delay(300);
        switching.IsCompleted.ShouldBeFalse();
        await tx.CommitAsync();
        shouldHaveSwitched(await switching);
    }

    // The options are upper limits. However large they are, each step leaves the next ones their part of the caller's time
    [Theory]
    [InlineData("repeatable read", "old-snapshot", 2.0)]
    [InlineData("read committed", "lock-timeout", 3.0)]
    public async Task a_step_that_runs_out_of_its_part_of_the_time_says_so(string isolation, string code, double atMost)
    {
        await buildAsync();
        _options.OlderTransactionTimeout = 10.Minutes();
        _options.LockAttempts = 10_000;

        // LOCK leaves a lock and no snapshot. After a query Npgsql leaves the portal open, and that keeps its snapshot, at
        // read committed too, until the next statement
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, $"begin isolation level {isolation}; " + (code == "old-snapshot" ? $"select 1 from {Live}.{DocTable}" : $"lock table {Live}.{DocTable} in access share mode"));
        await ExecuteAsync($"update {Shadow}.{DocTable} set data = data");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (outcome, findings, _) = await switchAsync(seconds: 3);
        var took = clock.Elapsed;
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe(code);
        took.ShouldBeInRange(TimeSpan.FromSeconds(atMost - 1), TimeSpan.FromSeconds(atMost));
        await nothingShouldHaveChangedAsync();
    }

    [Fact]
    public async Task one_process_switches_and_the_others_find_out()
    {
        await buildAsync();
        await using var other = await OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await ExecuteAsync(other, $"select 1 from {Live}.mt_projection_copies for update", tx);

        // Its transaction is older than anything written from here on, which on a busy server is always the case. It is
        // still busy, and the other process is told so at once, not after waiting for that transaction
        await somethingIsWrittenAsync();
        _options.OlderTransactionTimeout = 5.Seconds();
        var asking = Stopwatch.StartNew();
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Busy, findings.Problems.Select(x => x.Message).Join("\n"));
        asking.Elapsed.ShouldBeLessThan(2.Seconds());
        await tx.RollbackAsync();

        (await switchAsync(revision: 4)).Outcome.ShouldBe(SwitchOutcome.NotSwitching);
        await nothingShouldHaveChangedAsync();
    }

    [Fact]
    public async Task a_connection_that_breaks_before_the_commit_leaves_everything_as_it_was()
    {
        await buildAsync();
        await Should.ThrowAsync<Exception>(() => switchAsync(beforeCommit: (conn, _) => ExecuteAsync($"select pg_terminate_backend({conn.ProcessID})")));
        await nothingShouldHaveChangedAsync();
        shouldHaveSwitched(await switchAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task rights_go_with_the_name_and_not_with_the_table(bool partitioned)
    {
        await buildAsync(partitioned);
        var role = "swap_reader_" + Guid.NewGuid().ToString("N")[..8];
        await ExecuteAsync($"create role {role}; grant select on {Live}.{DocTable} to {role}; grant delete on {Shadow}.{DocTable} to {role}");
        if (partitioned) await ExecuteAsync($"grant update on {Live}.{DocTable}_red to {role}");
        try
        {
            shouldHaveSwitched(await switchAsync());
            (await ScalarAsync<bool>($"select has_table_privilege('{role}', '{Live}.{DocTable}', 'select')")).ShouldBeTrue();
            (await ScalarAsync<bool>($"select has_table_privilege('{role}', '{Live}.{DocTable}', 'delete')")).ShouldBeFalse();
            if (partitioned)
            {
                (await followAsync()).ShouldBe(0);
                (await ScalarAsync<bool>($"select has_table_privilege('{role}', '{Live}.{DocTable}_red', 'update')")).ShouldBeTrue();
            }
        }
        finally
        {
            await ExecuteAsync($"drop owned by {role}; drop role {role}");
        }
    }

    [Fact]
    public async Task a_foreign_key_from_outside_refers_to_the_new_table_afterwards()
    {
        await buildAsync();
        await ExecuteAsync($"insert into {Live}.{OrderTable} (id, data) values ('{_id}', '{{}}'); " +
                           $"alter table {Live}.{OrderTable} add constraint fk_item foreign key (id) references {Live}.{ItemTable} (id) on delete cascade");
        var result = await switchAsync();
        shouldHaveSwitched(result);
        result.Keys.Single().Name.ShouldBe("fk_item");

        const string where = "from pg_constraint where conname = 'fk_item'";
        (await ScalarAsync<string>($"select confrelid::regclass::text {where} and connamespace = '{Live}'::regnamespace")).ShouldBe($"{Live}.{ItemTable}");
        (await ScalarAsync<bool>($"select convalidated {where} and connamespace = '{Live}'::regnamespace")).ShouldBeFalse();

        await using var conn = await OpenAsync();
        await TableSwitch.ValidateAsync(conn, result.Keys, result.Findings, default);
        result.Findings.Notices.ShouldNotContain(x => x.Code == "foreign-key-not-validated");
        (await ScalarAsync<bool>($"select convalidated {where} and connamespace = '{Live}'::regnamespace")).ShouldBeTrue();
        (await ScalarAsync<string>($"select pg_get_constraintdef(oid) {where} and connamespace = '{Live}'::regnamespace")).ShouldEndWith("ON DELETE CASCADE");
    }

    [Fact]
    public async Task partitions_stay_attached_and_follow_one_by_one()
    {
        await buildAsync(partitioned: true);

        // Counted while the switch holds them: the two tables of each document, and no partition
        List<string> locked = [];
        shouldHaveSwitched(await switchAsync(beforeCommit: async (conn, _) => locked = await ListAsync(
            $"select c.relname::text from pg_locks l join pg_class c on c.oid = l.relation where l.pid = {conn.ProcessID} and l.mode = 'AccessExclusiveLock' and c.relkind in ('r', 'p') order by 1")));
        locked.ShouldBe([DocTable, DocTable, ItemTable, ItemTable]);
        await sourcesShouldBeAsync(Live, "shadow");
        await sourcesShouldBeAsync(Retired, "live");

        // Not back, and nothing else, before they have all arrived: three tenants and the default partition of each table
        (await switchAsync(TablePlace.Retired, revision: 6)).Findings.Problems.Single(x => x.Code == "partitions-to-follow").Count.ShouldBe(8);

        await using var reader = await OpenAsync();
        await using var tx = await reader.BeginTransactionAsync();
        await ScalarAsync<long>(reader, $"select count(*) from {Live}.{DocTable} where tenant_id = 'red'", tx);
        var findings = new SwitchFindings();
        (await followAsync(findings)).ShouldBe(2);
        findings.Notices.Single().Message.ShouldContain(reader.ProcessID.ToString());
        await tx.CommitAsync();

        // Two nodes at once don't get in each other's way
        (await Task.WhenAll(followAsync(), followAsync())).ShouldBe([0, 0]);
        await sourcesShouldBeAsync(Live, "shadow");
        await sourcesShouldBeAsync(Retired, "live");
        foreach (var (schema, source) in new[] { (Live, "shadow"), (Retired, "live") })
        {
            foreach (var tenant in Tenants)
            {
                (await ScalarAsync<string>($"select data ->> 'Source' from {schema}.{ItemTable}_{tenant}")).ShouldBe(source);
            }
        }

        await storeOn(Live, true).Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        shouldHaveSwitched(await switchAsync(TablePlace.Retired, revision: 6));
        (await followAsync()).ShouldBe(0);
        await sourcesShouldBeAsync(Live, "live");
    }

    [Fact]
    public async Task a_partition_that_only_one_side_has_is_a_reason_to_refuse()
    {
        await buildAsync(partitioned: true);
        await ExecuteAsync($"create table {Live}.{ItemTable}_white partition of {Live}.{ItemTable} for values in ('white')");
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("partitions-differ");
        findings.Problems[0].Message.ShouldContain("white");
    }

    [Fact]
    public async Task a_lock_table_that_would_fill_up_is_a_reason_to_refuse()
    {
        await buildAsync();
        _options.ShareOfTheLockTable = 0.00001;
        var (outcome, findings, _) = await switchAsync();
        outcome.ShouldBe(SwitchOutcome.Refused);
        codes(findings).ShouldBe("lock-table-too-small");
        await nothingShouldHaveChangedAsync();
    }
}
