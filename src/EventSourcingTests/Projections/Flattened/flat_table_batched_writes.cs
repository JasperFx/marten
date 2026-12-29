using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections.Flattened;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Xunit;

namespace EventSourcingTests.Projections.Flattened;

/// <summary>
///     #6521: a flat table projection combines the events of a unit of work, or of a daemon page, by the row they
///     write, and writes the rows that change in the same way with one statement. What ends up in the table is
///     what one statement per event, in the order of the events, would have written.
/// </summary>
public class flat_table_batched_writes: OneOffConfigurationsContext
{
    private readonly LedgerProjection _batched = new("ledger_batched");
    private readonly LedgerProjection _single = new("ledger_single") { UseBatchedWrites = false };

    private void twoLedgers()
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(_batched, ProjectionLifecycle.Inline);
            opts.Projections.Add(_single, ProjectionLifecycle.Inline);
        });
    }

    private static IEvent eventFor(Guid streamId, object data)
    {
        var e = (IEvent)Activator.CreateInstance(typeof(Event<>).MakeGenericType(data.GetType()), data)!;
        e.StreamId = streamId;
        return e;
    }

    private async Task<IReadOnlyList<string>> statementsFor(FlatTableProjection projection,
        IReadOnlyList<IEvent> events)
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var session = theStore.LightweightSession();
        await ((IJasperFxProjection<IDocumentOperations>)projection).ApplyAsync(session, events,
            CancellationToken.None);

        var statements = session.PendingChanges.Operations().Select(x => x switch
        {
            FlatTableRowsOperation rows => rows.Sql,
            _ => x.GetType().Name
        }).ToList();

        await session.SaveChangesAsync();

        return statements;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task combined_rows_are_what_one_statement_per_event_writes(int seed)
    {
        twoLedgers();

        _batched.WhyNotBatched.ShouldBeNull();
        _single.WhyNotBatched.ShouldNotBeNull();

        var random = new Random(seed);
        var streams = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();

        // Several units of work, each with events for several of the streams and several events for some
        for (var round = 0; round < 6; round++)
        {
            await using var session = theStore.LightweightSession();
            foreach (var stream in streams.Where(_ => random.Next(0, 3) != 0))
            {
                session.Events.Append(stream, Ledgers.RandomEvents(random, random.Next(1, 7)).ToArray());
            }

            await session.SaveChangesAsync();
        }

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_single")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_batched");
    }

    [Fact]
    public async Task a_projection_after_the_flat_table_in_the_same_unit_of_work_reads_its_own_result()
    {
        // The statements of a flat table return no result set, where the call of the upsert function returned
        // one. The snapshot after them reads the result of its own statement, with a revision to check.
        StoreOptions(opts =>
        {
            opts.Projections.Add(_batched, ProjectionLifecycle.Inline);
            opts.Projections.Add(_single, ProjectionLifecycle.Inline);
            opts.Projections.Snapshot<LedgerSummary>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new LedgerOpened("one", 1, 1m, LedgerKind.Cash, Guid.NewGuid(), true),
                new LedgerCredited(2, 2m));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new LedgerCredited(3, 3m));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new LedgerCredited(4, 4m), new LedgerClosed());
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        var summary = await query.LoadAsync<LedgerSummary>(id);
        summary.ShouldNotBeNull();
        summary.Credits.ShouldBe(3);
        summary.Version.ShouldBeGreaterThanOrEqualTo(4);

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched")).ShouldBeEmpty();
        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_single")).ShouldBeEmpty();
    }

    [Fact]
    public async Task several_events_for_one_row_are_one_statement()
    {
        twoLedgers();

        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var events = new[]
        {
            eventFor(id, new LedgerOpened("first", 10, 12.5m, LedgerKind.Credit, owner, true)),
            eventFor(id, new LedgerCredited(5, 2.25m)),
            eventFor(id, new LedgerCredited(7, 1m)),
            eventFor(id, new LedgerDebited(2, 0.75m)),
            eventFor(id, new LedgerRenamed("second"))
        };

        var statements = await statementsFor(_batched, events);

        statements.Count.ShouldBe(1);
        statements[0].ShouldStartWith($"INSERT INTO {SchemaName}.ledger_batched");

        var row = (await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched")).Single();
        row.ShouldBe($"{id}|second|20|15.00|1|{owner}|True|renamed|4|1");
    }

    [Fact]
    public async Task rows_that_change_in_the_same_way_share_one_statement()
    {
        twoLedgers();

        var ids = Enumerable.Range(0, 25).Select(_ => Guid.NewGuid()).ToArray();
        var opened = ids.Select((id, i) =>
            eventFor(id, new LedgerOpened("ledger " + i, i, i, LedgerKind.Cash, Guid.NewGuid(), false))).ToArray();

        (await statementsFor(_batched, opened)).Count.ShouldBe(1);
        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched")).Count.ShouldBe(25);

        // Events that only update: one UPDATE for the rows credited once or more, one for the rows renamed
        var changes = new List<IEvent>();
        for (var i = 0; i < ids.Length; i++)
        {
            if (i % 2 == 0)
            {
                changes.Add(eventFor(ids[i], new LedgerCredited(1, 1m)));
                if (i % 4 == 0) changes.Add(eventFor(ids[i], new LedgerCredited(2, 2m)));
            }
            else
            {
                changes.Add(eventFor(ids[i], new LedgerRenamed("renamed " + i)));
            }
        }

        var statements = await statementsFor(_batched, changes);
        statements.Count.ShouldBe(2);
        statements.ShouldAllBe(x => x.StartsWith($"UPDATE {SchemaName}.ledger_batched"));

        // The same events through the projection that writes one statement per event
        (await statementsFor(_single, opened.Concat(changes).ToArray())).Count.ShouldBe(opened.Length + changes.Count);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_batched");
    }

    [Fact]
    public async Task a_row_that_is_deleted_and_created_again_in_one_page()
    {
        twoLedgers();

        var kept = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var owner = Guid.NewGuid();

        var events = new[]
        {
            eventFor(kept, new LedgerOpened("one", 1, 1m, LedgerKind.Cash, owner, true)),
            eventFor(gone, new LedgerOpened("two", 2, 2m, LedgerKind.Cash, owner, true)),
            eventFor(kept, new LedgerCredited(5, 5m)),
            eventFor(kept, new LedgerClosed()),
            eventFor(gone, new LedgerClosed()),

            // Ignored: the row is gone, and this event cannot create it
            eventFor(kept, new LedgerCredited(100, 100m)),
            eventFor(kept, new LedgerOpened("again", 3, 3m, LedgerKind.Savings, owner, false)),
            eventFor(kept, new LedgerCredited(4, 4m))
        };

        var statements = await statementsFor(_batched, events);

        // One DELETE for both rows, one INSERT for the row that came back
        statements.Count.ShouldBe(2);
        statements[0].ShouldStartWith("delete from");
        statements[1].ShouldStartWith("INSERT INTO");

        var row = (await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched")).Single();
        row.ShouldBe($"{kept}|again|7|7|2|{owner}|False|open|2|1");

        await statementsFor(_single, events);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_batched");
    }

    [Fact]
    public async Task events_whose_result_depends_on_the_row_being_there_are_written_one_by_one()
    {
        twoLedgers();

        var existing = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        var owner = Guid.NewGuid();

        await statementsFor(_batched, [eventFor(existing, new LedgerOpened("old", 1, 1m, LedgerKind.Cash, owner, true))]);
        await statementsFor(_single, [eventFor(existing, new LedgerOpened("old", 1, 1m, LedgerKind.Cash, owner, true))]);

        // The count before the restatement changes a row that is there and does nothing to one that is not, and
        // the restatement adds to what it finds. No single statement says both.
        object[] data =
        [
            new LedgerUnitsCounted(50),
            new LedgerRestated("restated", 5, 1m, LedgerKind.Credit, owner, false)
        ];

        var events = data.Select(x => eventFor(existing, x)).Concat(data.Select(x => eventFor(fresh, x))).ToArray();

        var statements = await statementsFor(_batched, events);
        statements.ShouldAllBe(x => x == nameof(SqlOperation));
        statements.Count.ShouldBe(4);

        await statementsFor(_single, events);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_batched");

        var rows = await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched");
        rows.ShouldContain($"{existing}|restated|55|0|1|{owner}|False|restated|1|1");
        rows.ShouldContain($"{fresh}|restated|5|-1|1|{owner}|False|restated|0|1");
    }

    [Fact]
    public async Task many_rows_are_split_over_statements()
    {
        twoLedgers();

        var events = Enumerable.Range(0, 2500)
            .Select(i => eventFor(Guid.NewGuid(),
                new LedgerOpened("ledger " + i, i, i, LedgerKind.Cash, Guid.NewGuid(), false)))
            .ToArray();

        var statements = await statementsFor(_batched, events);

        // At most 1000 rows in a statement
        statements.Count.ShouldBe(3);

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_batched")).Count.ShouldBe(2500);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public async Task floating_point_and_scaled_columns_are_written_as_one_statement_per_event_writes_them(int seed)
    {
        var batched = new MeterProjection("meter_batched");
        var single = new MeterProjection("meter_single") { UseBatchedWrites = false };

        StoreOptions(opts =>
        {
            opts.Projections.Add(batched, ProjectionLifecycle.Inline);
            opts.Projections.Add(single, ProjectionLifecycle.Inline);
        });

        var random = new Random(seed);
        var streams = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();

        for (var round = 0; round < 5; round++)
        {
            await using var session = theStore.LightweightSession();
            foreach (var stream in streams)
            {
                var events = new List<object>();
                if (round == 0 || random.Next(0, 6) == 0)
                {
                    events.Add(new MeterStarted(random.NextDouble() * 10, random.Next(-2000, 2000) / 1000m,
                        DateTimeOffset.UtcNow));
                }

                for (var i = random.Next(0, 5); i > 0; i--)
                {
                    // Costs with more digits than the column keeps, of both signs
                    events.Add(new MeterRead(random.NextDouble() - 0.5, random.Next(-2000, 2000) / 1000m));
                }

                if (events.Count != 0) session.Events.Append(stream, events.ToArray());
            }

            await session.SaveChangesAsync();
        }

        var expected = await readMeters("meter_single");
        var actual = await readMeters("meter_batched");

        expected.ShouldNotBeEmpty();
        actual.ShouldBe(expected);
    }

    private async Task<List<string>> readMeters(string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        var rows = new List<string>();
        await using var cmd = conn.CreateCommand();

        // The reading as its bits, so that a difference in the last place shows
        cmd.CommandText =
            $"select id::text || '|' || float8send(reading)::text || '|' || cost::text || '|' || reads::text from {SchemaName}.{table} order by id";

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    [Fact]
    public async Task a_text_from_SetValue_on_a_column_that_is_not_text()
    {
        var projection = new FlagProjection();
        StoreOptions(opts => opts.Projections.Add(projection, ProjectionLifecycle.Inline));

        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var events = ids.SelectMany(id => new[]
        {
            eventFor(id, new FlagRaised("up")),
            eventFor(id, new FlagRaised("higher"))
        }).ToArray();

        (await statementsFor(projection, events)).Count.ShouldBe(1);

        var lowered = ids.SelectMany(id => new[]
        {
            eventFor(id, new FlagLowered()),
            eventFor(id, new FlagLowered())
        }).ToArray();

        (await statementsFor(projection, lowered)).Count.ShouldBe(1);

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select count(*) from {SchemaName}.flags where raised = false and name = 'higher' and lowered = 2";
        ((long)(await cmd.ExecuteScalarAsync())!).ShouldBe(2);
    }

    [Fact]
    public void what_keeps_a_projection_from_combining_rows()
    {
        var unique = new LedgerProjection("ledger_unique");
        unique.Table.Indexes.Add(new IndexDefinition("ix_ledger_unique_name") { Columns = ["name"], IsUnique = true });

        var timed = new TimedProjection();

        StoreOptions(opts =>
        {
            opts.Projections.Add(unique, ProjectionLifecycle.Inline);
            opts.Projections.Add(timed, ProjectionLifecycle.Inline);
            opts.Projections.Add(_batched, ProjectionLifecycle.Inline);
        });

        unique.WhyNotBatched.ShouldBe("the table has a unique index");
        timed.WhyNotBatched.ShouldStartWith("the primary key column is a timestamp");
        _batched.WhyNotBatched.ShouldBeNull();

        // The SQL rebuild writes a range row by row as well
        var shard = new ShardName("x", ShardName.All, 1);
        unique.TryBuildSqlRebuild(theStore, shard, out _, out var reason).ShouldBeFalse();
        reason.ShouldBe("the table has a unique index");

        _batched.TryBuildSqlRebuild(theStore, shard, out _, out reason).ShouldBeTrue(reason);
    }

    [Fact]
    public async Task a_table_with_a_unique_index_is_written_in_the_order_of_the_events()
    {
        var unique = new LedgerProjection("ledger_ordered");
        unique.Table.Indexes.Add(new IndexDefinition("ix_ledger_ordered_owner") { Columns = ["owner"], IsUnique = true });

        StoreOptions(opts =>
        {
            opts.Projections.Add(unique, ProjectionLifecycle.Inline);
            opts.Projections.Add(_single, ProjectionLifecycle.Inline);
        });

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var events = new[]
        {
            eventFor(first, new LedgerOpened("one", 1, 1m, LedgerKind.Cash, Guid.NewGuid(), true)),
            eventFor(first, new LedgerCredited(2, 2m)),
            eventFor(first, new LedgerCredited(3, 3m)),

            // The two rows are created in this order, by one statement. The other events change no column of
            // the index, so they are part of the row they follow.
            eventFor(second, new LedgerOpened("two", 1, 1m, LedgerKind.Cash, Guid.NewGuid(), true)),
            eventFor(first, new LedgerDebited(1, 1m)),
            eventFor(second, new LedgerRenamed("renamed")),
            eventFor(second, new LedgerRenamed("renamed again")),

            // The row is written again: a step of its own, after the first two
            eventFor(first, new LedgerOpened("one again", 1, 1m, LedgerKind.Cash, Guid.NewGuid(), true))
        };

        var statements = await statementsFor(unique, events);
        statements.Count.ShouldBe(2);
        statements[0].ShouldStartWith("INSERT INTO");
        statements[1].ShouldBe(nameof(SqlOperation));

        await statementsFor(_single, events);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_ordered");
    }

    [Theory]
    [InlineData(81)]
    [InlineData(82)]
    public async Task rows_written_in_the_order_of_the_events_are_what_one_statement_per_event_writes(int seed)
    {
        var unique = new LedgerProjection("ledger_ordered");
        unique.Table.Indexes.Add(new IndexDefinition("ix_ledger_ordered_owner") { Columns = ["owner"], IsUnique = true });

        StoreOptions(opts =>
        {
            opts.Projections.Add(unique, ProjectionLifecycle.Inline);
            opts.Projections.Add(_single, ProjectionLifecycle.Inline);
        });

        var random = new Random(seed);
        var streams = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();

        for (var round = 0; round < 6; round++)
        {
            await using var session = theStore.LightweightSession();
            foreach (var stream in streams.Where(_ => random.Next(0, 3) != 0))
            {
                session.Events.Append(stream, Ledgers.RandomEvents(random, random.Next(1, 7)).ToArray());
            }

            await session.SaveChangesAsync();
        }

        (await Ledgers.ReadRowsAsync(SchemaName, "ledger_single")).ShouldNotBeEmpty();
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_ordered");
    }
}

public class LedgerSummary: JasperFx.IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Credits { get; set; }

    public void Apply(LedgerCredited e) => Credits++;
}

public record MeterStarted(double Reading, decimal Cost, DateTimeOffset At);

public record MeterRead(double Reading, decimal Cost);

/// <summary>
///     A floating point column and a numeric column with a scale: columns where the sum of several values is not
///     what adding them one after another gives
/// </summary>
public class MeterProjection: FlatTableProjection
{
    public MeterProjection(string tableName): base(tableName, SchemaNameSource.DocumentSchema)
    {
        Name = tableName;

        Table.AddColumn<Guid>("id").AsPrimaryKey();
        Table.AddColumn("cost", "numeric(12,2)");

        Project<MeterStarted>(map =>
        {
            map.Map(x => x.Reading);
            map.Map(x => x.Cost, "cost");
            map.Map(x => x.At);
            map.Increment("reads");
        });

        Project<MeterRead>(map =>
        {
            map.Increment(x => x.Reading);
            map.Increment(x => x.Cost, "cost");
            map.Increment("reads");
        });
    }
}

public record FlagRaised(string Name);

public record FlagLowered;

public class FlagProjection: FlatTableProjection
{
    public FlagProjection(): base("flags", SchemaNameSource.DocumentSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();
        Table.AddColumn<bool>("raised");

        Project<FlagRaised>(map =>
        {
            map.Map(x => x.Name);
            map.SetValue("raised", "true");
            map.SetValue("lowered", 0);
        });

        Project<FlagLowered>(map =>
        {
            map.SetValue("raised", "false");
            map.Increment("lowered");
        });
    }
}

public record TimedReading(DateTimeOffset At, int Value);

public class TimedProjection: FlatTableProjection
{
    public TimedProjection(): base("timed_readings", SchemaNameSource.DocumentSchema)
    {
        // With a precision of its own, PostgreSQL rounds the key, and different values are one row
        Table.AddColumn("at", "timestamp(3) with time zone").AsPrimaryKey();

        Project<TimedReading>(map => map.Increment(x => x.Value), x => x.At);
    }
}
