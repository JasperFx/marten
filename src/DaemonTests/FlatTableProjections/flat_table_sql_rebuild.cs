using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Projections.Flattened;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections.Flattened;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.FlatTableProjections;

/// <summary>
///     #6521: a flat table projection is rebuilt in SQL, range by range of the event sequence, where its mappings
///     can be expressed that way. The table then holds what applying every event in its order would have written.
/// </summary>
public class flat_table_sql_rebuild: OneOffConfigurationsContext
{
    // Rebuilt in SQL, in small ranges so that a row's events fall into several of them
    private readonly LedgerProjection _sql = new("ledger_sql") { SqlRebuildRangeSize = 37 };

    // Rebuilt as before: every event through the projection, one statement each
    private readonly LedgerProjection _events = new("ledger_events")
    {
        UseSqlRebuild = false, UseBatchedWrites = false
    };

    private void twoLedgers(Action<StoreOptions> configure = null)
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(_sql, ProjectionLifecycle.Async);
            opts.Projections.Add(_events, ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
    }

    private async Task appendRandomEvents(int seed, params string[] tenants)
    {
        var random = new Random(seed);
        var streams = Enumerable.Range(0, 60).Select(i => (Id: Guid.NewGuid(), Tenant: tenants.Length == 0 ? null : tenants[i % tenants.Length]))
            .ToArray();

        for (var round = 0; round < 6; round++)
        {
            foreach (var group in streams.GroupBy(x => x.Tenant))
            {
                await using var session = group.Key == null
                    ? theStore.LightweightSession()
                    : theStore.LightweightSession(group.Key);

                foreach (var stream in group.Where(_ => random.Next(0, 3) != 0))
                {
                    session.Events.Append(stream.Id, Ledgers.RandomEvents(random, random.Next(1, 7)).ToArray());
                }

                await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }
    }

    private async Task rebuildBoth()
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();

        await daemon.RebuildProjectionAsync("ledger_sql", TestContext.Current.CancellationToken);
        await daemon.RebuildProjectionAsync("ledger_events", TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    public async Task the_sql_rebuild_writes_what_the_event_by_event_rebuild_writes(int seed)
    {
        twoLedgers();
        await appendRandomEvents(seed);

        await rebuildBoth();

        _sql.LastSqlRebuildFallbackReason.ShouldBeNull();
        _sql.SqlRebuildRangesWritten.ShouldBeGreaterThan(3);
        _events.SqlRebuildRangesWritten.ShouldBe(0);

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_events")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");

        // And again, over the rows of the first rebuild: the rebuild empties the table first
        await rebuildBoth();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task a_projection_that_starts_behind_catches_up_in_sql_and_then_follows_the_events()
    {
        twoLedgers();
        await appendRandomEvents(31);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        _sql.SqlRebuildRangesWritten.ShouldBeGreaterThan(3);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");

        // From here on the events arrive in pages, and each page is combined by row
        await appendRandomEvents(32);
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task with_conjoined_tenancy_the_events_of_every_tenant_are_rebuilt()
    {
        twoLedgers(opts => opts.Events.TenancyStyle = TenancyStyle.Conjoined);
        await appendRandomEvents(41, "north", "south");

        await rebuildBoth();

        _sql.LastSqlRebuildFallbackReason.ShouldBeNull();
        _sql.SqlRebuildRangesWritten.ShouldBeGreaterThan(3);

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_events")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task with_conjoined_tenancy_the_daemon_writes_the_rows_of_every_tenant()
    {
        twoLedgers(opts => opts.Events.TenancyStyle = TenancyStyle.Conjoined);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await appendRandomEvents(42, "north", "south");
        await daemon.WaitForNonStaleData(TimeSpan.FromSeconds(60));

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_events")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task a_rebuild_of_a_composite_empties_the_flat_table_in_it()
    {
        var member = new LedgerProjection("ledger_member");
        StoreOptions(opts =>
        {
            opts.Projections.Add(_events, ProjectionLifecycle.Async);
            opts.Projections.CompositeProjectionFor("ledgers", x => x.Add(member));
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // Marten does not create the table of a member of a composite
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await using var create = conn.CreateCommand();
            create.CommandText =
                $"create table {SchemaName}.ledger_member (like {SchemaName}.ledger_events); alter table {SchemaName}.ledger_member add constraint pkey_ledger_member_id primary key (id)";
            await create.ExecuteNonQueryAsync();
        }

        await appendRandomEvents(27);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("ledger_events", TestContext.Current.CancellationToken);

        for (var i = 0; i < 2; i++)
        {
            await daemon.RebuildProjectionAsync("ledgers", TestContext.Current.CancellationToken);
            await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_member");
        }
    }

    [Fact]
    public async Task with_conjoined_tenancy_a_rebuild_of_one_tenant_is_refused()
    {
        twoLedgers(opts => opts.Events.TenancyStyle = TenancyStyle.Conjoined);
        await appendRandomEvents(26, "blue", "green");
        await rebuildBoth();

        var before = await Ledgers.ReadRowsAsync(SchemaName, "ledger_sql");
        before.ShouldNotBeEmpty();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        foreach (var projection in new[] { "ledger_sql", "ledger_events" })
        {
            var ex = await Should.ThrowAsync<NotSupportedException>(() =>
                daemon.RebuildProjectionAsync(projection, "blue", TestContext.Current.CancellationToken));

            ex.Message.ShouldContain("Rebuild the projection store-wide");
        }

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_sql")).ShouldBe(before);
    }

    [Fact]
    public async Task a_serializer_that_stores_members_under_other_names_is_noticed_and_the_events_are_applied_instead()
    {
        // Marten is not told about the naming policy, so it reads the members under the names of the .NET members
        twoLedgers(opts => opts.UseSystemTextJsonForSerialization(configure: json =>
        {
            json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper;
        }));

        await appendRandomEvents(51);
        await rebuildBoth();

        _sql.LastSqlRebuildFallbackReason.ShouldNotBeNull();
        _sql.LastSqlRebuildFallbackReason.ShouldContain("reads as");
        _sql.SqlRebuildRangesWritten.ShouldBe(0);

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_events")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task a_range_that_fails_stops_the_rebuild_and_the_next_one_applies_the_events()
    {
        twoLedgers(opts => opts.Projections.RebuildErrors.SkipSerializationErrors = true);
        await appendRandomEvents(71);

        // An event that neither SQL nor the serializer can read, beyond the events that are compared before
        // the rebuild starts
        await using (var conn = theStore.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"update {SchemaName}.mt_events set data = jsonb_set(data, '{{Units}}', '\"many\"') where seq_id = (select min(seq_id) from {SchemaName}.mt_events where type = 'ledger_credited' and seq_id > 650)";
            (await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();

        await Should.ThrowAsync<Exception>(() =>
            daemon.RebuildProjectionAsync("ledger_sql", TestContext.Current.CancellationToken));

        _sql.SqlRebuildFailure.ShouldNotBeNull();
        _sql.SqlRebuildFailure.ShouldStartWith("the SQL rebuild failed for the events");

        var written = _sql.SqlRebuildRangesWritten;
        written.ShouldBeGreaterThan(3);

        // From here on the projection is rebuilt through the events, which skip the one that cannot be read
        _sql.TryBuildSqlRebuild(theStore, new ShardName("ledger_sql", ShardName.All, 1), out _, out var reason)
            .ShouldBeFalse();
        reason.ShouldBe(_sql.SqlRebuildFailure);

        await daemon.RebuildProjectionAsync("ledger_sql", TestContext.Current.CancellationToken);
        await daemon.RebuildProjectionAsync("ledger_events", TestContext.Current.CancellationToken);

        _sql.SqlRebuildRangesWritten.ShouldBe(written);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_events", "ledger_sql");
    }

    [Fact]
    public async Task mappings_that_cannot_be_expressed_in_sql_say_why_and_are_rebuilt_event_by_event()
    {
        var meters = new MeterProjection("meter_rebuilt");
        var upcast = new LedgerProjection("ledger_upcast");

        StoreOptions(opts =>
        {
            opts.Projections.Add(meters, ProjectionLifecycle.Async);
            opts.Projections.Add(upcast, ProjectionLifecycle.Async);
            opts.Projections.Add(_events, ProjectionLifecycle.Async);

            // Events stored as "ledger_started" are read as LedgerOpened
            opts.Events.Upcast<LedgerStarted, LedgerOpened>("ledger_started",
                old => new LedgerOpened(old.Name, 0, 0, LedgerKind.Cash, Guid.Empty, true));
        });

        var shard = new ShardName("x", ShardName.All, 1);

        meters.TryBuildSqlRebuild(theStore, shard, out _, out var reason).ShouldBeFalse();
        reason.ShouldBe(
            "the column reading is added to and is a double precision. Only an integer or a numeric without a scale adds up to the same value in any order");

        upcast.TryBuildSqlRebuild(theStore, shard, out _, out reason).ShouldBeFalse();
        reason.ShouldBe(
            "EventSourcingTests.Projections.Flattened.LedgerOpened is read from events stored under another event type name");

        _events.TryBuildSqlRebuild(theStore, shard, out _, out reason).ShouldBeFalse();
        reason.ShouldBe("UseSqlRebuild is false");

        var id = Guid.NewGuid();
        theSession.Events.StartStream(id, new MeterStarted(1.5, 2.25m, DateTimeOffset.UtcNow), new MeterRead(0.5, 1m));
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("meter_rebuilt", TestContext.Current.CancellationToken);

        meters.SqlRebuildRangesWritten.ShouldBe(0);

        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"select reading from {SchemaName}.meter_rebuilt where id = $1";
        cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = id });
        ((double)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).ShouldBe(2.0);
    }

    [Fact]
    public async Task times_are_read_from_the_stored_event_as_they_are_written_from_the_event()
    {
        var sql = new ClockProjection("clock_sql");
        var events = new ClockProjection("clock_events") { UseSqlRebuild = false };

        StoreOptions(opts =>
        {
            opts.Projections.Add(sql, ProjectionLifecycle.Async);
            opts.Projections.Add(events, ProjectionLifecycle.Async);
        });

        // A .NET time has one more digit than PostgreSQL keeps. Npgsql drops it, counting from the year 2000.
        var times = new System.Collections.Generic.List<DateTimeOffset>
        {
            DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue,
            new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(9999985),
            new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(15),
            new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567),
            new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero).AddTicks(1234565),
            new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero).AddTicks(9999999)
        };

        var random = new Random(61);
        var from = new DateTimeOffset(1950, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        var to = new DateTimeOffset(2050, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        for (var i = 0; i < 300; i++)
        {
            times.Add(new DateTimeOffset(random.NextInt64(from, to), TimeSpan.Zero));
        }

        for (var i = 0; i < times.Count; i++)
        {
            theSession.Events.StartStream(Guid.NewGuid(),
                new ClockStruck(times[i], i % 3 == 0 ? null : times[(i + 1) % times.Count]));
        }

        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("clock_sql", TestContext.Current.CancellationToken);
        await daemon.RebuildProjectionAsync("clock_events", TestContext.Current.CancellationToken);

        sql.LastSqlRebuildFallbackReason.ShouldBeNull();
        sql.SqlRebuildRangesWritten.ShouldBeGreaterThan(0);

        var expected = await readClocks("clock_events");
        expected.Count.ShouldBe(times.Count);
        (await readClocks("clock_sql")).ShouldBe(expected);
    }

    private async Task<System.Collections.Generic.List<string>> readClocks(string table)
    {
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select id::text || '|' || at::text || '|' || coalesce(until::text, 'null') from {SchemaName}.{table} order by id";

        var rows = new System.Collections.Generic.List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    [Fact]
    public async Task the_statements_of_a_range()
    {
        var projection = new FlatTableProjection("counted", SchemaNameSource.DocumentSchema);
        projection.Table.AddColumn<Guid>("id").AsPrimaryKey();
        projection.Project<LedgerOpened>(map =>
        {
            map.Map(x => x.Name);
            map.Increment("events");
        });
        projection.Project<LedgerRenamed>(map => map.Map(x => x.Name));
        projection.Delete<LedgerClosed>();

        StoreOptions(opts => opts.Projections.Add(projection, ProjectionLifecycle.Async));

        projection.TryBuildSqlRebuild(theStore, new ShardName("counted", ShardName.All, 1), out var rebuild,
            out var reason).ShouldBeTrue(reason);

        var schema = SchemaName;
        var source =
            $"WITH src AS (SELECT d.stream_id AS k, d.seq_id AS seq, d.type AS typ, CASE d.type WHEN 'ledger_opened' THEN (d.data ->> 'Name') WHEN 'ledger_renamed' THEN (d.data ->> 'Name') END AS s0, CASE d.type WHEN 'ledger_opened' THEN 1 END AS a1, CASE d.type WHEN 'ledger_opened' THEN 1 END AS n1 FROM {schema}.mt_events AS d WHERE d.seq_id > :floor AND d.seq_id <= :ceiling AND d.type IN ('ledger_closed', 'ledger_opened', 'ledger_renamed'):filters)";

        var live = source +
                   ", w AS (SELECT src.*, max(seq) FILTER (WHERE typ IN ('ledger_closed')) OVER (PARTITION BY k) AS last_del FROM src)" +
                   ", live AS (SELECT w.*, min(seq) FILTER (WHERE typ IN ('ledger_opened')) OVER (PARTITION BY k) AS first_full, max(seq) FILTER (WHERE typ IN ('ledger_opened', 'ledger_renamed')) OVER (PARTITION BY k) AS ls0 FROM w WHERE last_del IS NULL OR seq > last_del)";

        rebuild!.Statements.Count.ShouldBe(3);

        rebuild.Statements[0].ShouldBe(source +
                                       $" DELETE FROM {schema}.counted USING (SELECT DISTINCT k FROM src WHERE typ IN ('ledger_closed')) AS gone WHERE counted.id = gone.k");

        rebuild.Statements[1].ShouldBe(live +
                                       $" UPDATE {schema}.counted SET name = CASE WHEN agg.ls0 IS NOT NULL THEN agg.sv0 ELSE counted.name END, events = CASE WHEN agg.ac1 = 0 THEN counted.events WHEN agg.an1 THEN NULL ELSE counted.events + agg.av1 END FROM (SELECT k, max(ls0) AS ls0, (array_agg(s0) FILTER (WHERE seq = ls0))[1] AS sv0, sum(a1) FILTER (WHERE typ IN ('ledger_opened') AND true) AS av1, coalesce(bool_or(a1 IS NULL) FILTER (WHERE typ IN ('ledger_opened') AND true), false) AS an1, count(*) FILTER (WHERE typ IN ('ledger_opened') AND true) AS ac1 FROM live GROUP BY k) AS agg WHERE counted.id = agg.k");

        rebuild.Statements[2].ShouldBe(live +
                                       $" INSERT INTO {schema}.counted (id, name, events) SELECT agg.k, agg.sv0, CASE WHEN agg.ac1 = 0 THEN CAST(agg.nv1 AS integer) WHEN agg.an1 THEN NULL ELSE CAST(agg.nv1 AS integer) + agg.av1 END FROM (SELECT k, (array_agg(s0) FILTER (WHERE seq = ls0))[1] AS sv0, (array_agg(n1) FILTER (WHERE seq = first_full))[1] AS nv1, sum(a1) FILTER (WHERE typ IN ('ledger_opened') AND seq > first_full) AS av1, coalesce(bool_or(a1 IS NULL) FILTER (WHERE typ IN ('ledger_opened') AND seq > first_full), false) AS an1, count(*) FILTER (WHERE typ IN ('ledger_opened') AND seq > first_full) AS ac1 FROM live WHERE first_full IS NOT NULL AND seq >= first_full GROUP BY k) AS agg ON CONFLICT ON CONSTRAINT pkey_counted_id DO NOTHING");
    }
}

public record LedgerStarted(string Name);

public record ClockStruck(DateTimeOffset At, DateTimeOffset? Until);

public class ClockProjection: FlatTableProjection
{
    public ClockProjection(string tableName): base(tableName, SchemaNameSource.DocumentSchema)
    {
        Name = tableName;

        Table.AddColumn<Guid>("id").AsPrimaryKey();

        Project<ClockStruck>(map =>
        {
            map.Map(x => x.At);
            map.Map(x => x.Until);
        });
    }
}
