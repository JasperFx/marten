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
///     #6521: a flat table with a unique index or a foreign key. The events a constraint can notice are written in
///     their order, and everything else is combined by row. A page ends as one statement per event would end it:
///     with the same rows, or with the same violation for the same value.
/// </summary>
public class flat_table_constraint_order: OneOffConfigurationsContext
{
    private static IEvent eventFor(Guid streamId, object data)
    {
        var e = (IEvent)Activator.CreateInstance(typeof(Event<>).MakeGenericType(data.GetType()), data)!;
        e.StreamId = streamId;
        return e;
    }

    private static LedgerOpened opened(string name, Guid owner, LedgerKind kind = LedgerKind.Cash) =>
        new(name, 1, 1m, kind, owner, true);

    // The same projection twice: one that combines, and one that writes one statement per event
    private async Task<(LedgerProjection Combined, LedgerProjection Single)> twoLedgers(
        Action<LedgerProjection> configure)
    {
        var combined = new LedgerProjection("ledger_combined");
        var single = new LedgerProjection("ledger_single") { UseBatchedWrites = false };
        configure(combined);
        configure(single);

        StoreOptions(opts =>
        {
            opts.Projections.Add(combined, ProjectionLifecycle.Inline);
            opts.Projections.Add(single, ProjectionLifecycle.Inline);

            // Npgsql hides the value a violation is about without this
            opts.Connection(ConnectionSource.ConnectionString + ";Include Error Detail=true");
        });

        await createKinds();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        return (combined, single);
    }

    private static void uniqueOwner(LedgerProjection projection)
    {
        projection.Table.Indexes.Add(new IndexDefinition($"ix_{projection.Table.Identifier.Name}_owner")
        {
            Columns = ["owner"], IsUnique = true
        });
    }

    // One page in a transaction of its own. The violation is what PostgreSQL says about it, with the value and
    // without the name of the table.
    private async Task<(int Statements, string Violation)> write(FlatTableProjection projection,
        IReadOnlyList<IEvent> events)
    {
        await using var session = theStore.LightweightSession();
        await ((IJasperFxProjection<IDocumentOperations>)projection).ApplyAsync(session, events,
            CancellationToken.None);

        var statements = session.PendingChanges.Operations().Count();

        try
        {
            await session.SaveChangesAsync();
            return (statements, null);
        }
        catch (Exception e)
        {
            for (var inner = e; inner != null; inner = inner.InnerException)
            {
                if (inner is PostgresException postgres)
                {
                    return (statements,
                        $"{postgres.SqlState} {postgres.Detail}".Replace(projection.Table.Identifier.Name, "table"));
                }
            }

            throw;
        }
    }

    private async Task<(int Statements, string Violation)> writeBoth(LedgerProjection combined,
        LedgerProjection single, params IEvent[] events)
    {
        var expected = await write(single, events);
        var actual = await write(combined, events);

        actual.Violation.ShouldBe(expected.Violation);
        await Ledgers.ShouldHaveTheSameRowsAsync(SchemaName, "ledger_single", "ledger_combined");

        return actual;
    }

    [Fact]
    public async Task rows_that_are_created_next_to_each_other_share_a_statement()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        var events = ids.Select((id, i) => eventFor(id, opened("ledger " + i, Guid.NewGuid()))).ToList();
        for (var round = 0; round < 4; round++)
        {
            events.AddRange(ids.Select((id, i) => eventFor(id, new LedgerCredited(i, round))));
        }

        // The additions are part of the rows they follow
        (await writeBoth(combined, single, events.ToArray())).ShouldBe((1, null));

        // On rows that are there: one UPDATE, and one INSERT for the rows that are written again
        var changes = new List<IEvent>();
        for (var i = 0; i < ids.Length; i++)
        {
            changes.Add(eventFor(ids[i], new LedgerCredited(i, 1m)));
            if (i % 5 == 0) changes.Add(eventFor(ids[i], opened("again", Guid.NewGuid())));
            changes.Add(eventFor(ids[i], new LedgerCredited(i, 2m)));
        }

        // The rows that are only added to, and what was added to the others before they were written again
        (await writeBoth(combined, single, changes.ToArray())).ShouldBe((2, null));
    }

    [Fact]
    public async Task a_value_that_is_taken_is_refused_at_the_same_event()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var taken = Guid.NewGuid();
        var takenLater = Guid.NewGuid();
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var violation = (await writeBoth(combined, single,
            eventFor(a, opened("a", takenLater)),
            eventFor(b, opened("b", taken)),
            eventFor(c, opened("c", taken)),
            eventFor(d, opened("d", takenLater)))).Violation;

        // The third event is refused, and not the fourth
        violation.ShouldBe($"23505 Key (owner)=({taken}) already exists.");
    }

    [Fact]
    public async Task a_value_that_is_taken_only_for_a_while_is_still_refused()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var owner = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        // The last event for b would have hidden it
        (await writeBoth(combined, single,
            eventFor(a, opened("a", owner)),
            eventFor(b, opened("b", owner)),
            eventFor(b, opened("b", Guid.NewGuid())))).Violation.ShouldStartWith("23505");

        (await writeBoth(combined, single,
            eventFor(a, opened("a", owner)),
            eventFor(b, opened("b", owner)),
            eventFor(b, new LedgerClosed()))).Violation.ShouldStartWith("23505");

        // The value is given away only after the other row took it
        (await writeBoth(combined, single,
            eventFor(a, opened("a", owner)),
            eventFor(b, opened("b", owner)),
            eventFor(a, new LedgerClosed()))).Violation.ShouldStartWith("23505");
    }

    [Fact]
    public async Task a_value_that_is_given_away_can_be_taken_by_another_row_in_the_same_page()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var (x, y, z) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        (await writeBoth(combined, single, eventFor(a, opened("a", x)), eventFor(b, opened("b", y))))
            .Violation.ShouldBeNull();

        // Deleted, taken by another row, and the deleted row comes back with another value
        (await writeBoth(combined, single,
            eventFor(a, new LedgerCredited(1, 1m)),
            eventFor(a, new LedgerClosed()),
            eventFor(c, opened("c", x)),
            eventFor(c, new LedgerCredited(1, 1m)),
            eventFor(a, opened("a", z)))).Violation.ShouldBeNull();

        // Created, deleted, and created again by another row
        var w = Guid.NewGuid();
        (await writeBoth(combined, single,
            eventFor(d, opened("d", w)),
            eventFor(d, new LedgerClosed()),
            eventFor(b, opened("b", w)),
            eventFor(d, opened("d", y)))).Violation.ShouldBeNull();
    }

    [Fact]
    public async Task updates_of_a_unique_column_pass_a_value_along_in_their_order()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var owners = ids.Select(_ => Guid.NewGuid()).ToArray();

        await writeBoth(combined, single, ids.Select((id, i) => eventFor(id, opened("l" + i, owners[i]))).ToArray());

        // Each row takes the value the row before it just gave away. In any other order it is still taken.
        var free = Guid.NewGuid();
        var passed = ids.Select((id, i) => eventFor(id, new LedgerTransferred(i == 0 ? free : owners[i - 1])))
            .ToArray();
        (await writeBoth(combined, single, passed)).ShouldBe((20, null));

        // And the same with events that write the whole row, which share a statement
        var back = ids.Reverse().Select((id, i) => eventFor(id,
            opened("again", i == 0 ? Guid.NewGuid() : owners[ids.Length - i - 1]))).ToArray();
        (await writeBoth(combined, single, back)).ShouldBe((1, null));
    }

    [Fact]
    public async Task event_types_that_create_a_row_in_different_ways_share_a_statement()
    {
        var (combined, single) = await twoLedgers(uniqueOwner);

        var ids = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();

        // The first page creates half of the rows, and the second changes those and creates the others. One event
        // type sets the columns, the other adds to them, and the additions that follow make a third way.
        for (var round = 1; round <= 2; round++)
        {
            var page = ids.Take(15 * round).SelectMany((id, i) => (object[])((i % 3) switch
            {
                0 => [opened("opened", Guid.NewGuid())],
                1 => [new LedgerRestated("restated", 5, 2m, LedgerKind.Credit, Guid.NewGuid(), false)],
                _ =>
                [
                    new LedgerRestated("restated", 5, 2m, LedgerKind.Credit, Guid.NewGuid(), false),
                    new LedgerUnitsCounted(i)
                ]
            }), eventFor).ToArray();

            (await writeBoth(combined, single, page)).ShouldBe((1, null));
        }
    }

    [Theory]
    [InlineData(1, "owner")]
    [InlineData(2, "owner")]
    [InlineData(3, "owner")]
    [InlineData(4, "expression")]
    [InlineData(5, "expression")]
    [InlineData(6, "partial")]
    [InlineData(7, "partial")]
    [InlineData(8, "foreign key")]
    [InlineData(9, "foreign key")]
    public async Task random_pages_end_as_one_statement_per_event_ends_them(int seed, string constraint)
    {
        var (combined, single) = await twoLedgers(projection =>
        {
            var table = projection.Table;
            var index = new IndexDefinition($"ix_{table.Identifier.Name}") { IsUnique = true };
            switch (constraint)
            {
                case "owner":
                    index.Columns = ["owner"];
                    table.Indexes.Add(index);
                    break;
                case "expression":
                    index.Columns = ["lower(name)", "kind"];
                    table.Indexes.Add(index);
                    break;
                case "partial":
                    // Additions decide whether a row is in the index
                    index.Columns = ["owner"];
                    index.Predicate = "credits > 0";
                    table.Indexes.Add(index);
                    break;
                default:
                    table.ForeignKeys.Add(kindForeignKey(table));
                    break;
            }
        });

        combined.WhyNotBatched.ShouldNotBeNull();

        var random = new Random(seed);
        var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();

        // Few enough for rows to pass a value to each other, and enough for some pages to succeed
        var owners = Enumerable.Range(0, 25).Select(_ => Guid.NewGuid()).ToArray();

        var written = 0;
        var refused = 0;
        for (var i = 0; i < 150; i++)
        {
            var page = Enumerable.Range(0, random.Next(2, 14)).Select(_ =>
            {
                var data = random.Next(0, 6) == 0
                    ? new LedgerTransferred(owners[random.Next(owners.Length)])
                    : withValuesFrom(owners, random, Ledgers.RandomEvents(random, 1).Single());

                return eventFor(ids[random.Next(ids.Length)], data);
            }).ToArray();

            if ((await writeBoth(combined, single, page)).Violation == null) written++;
            else refused++;
        }

        // Otherwise the test shows nothing
        written.ShouldBeGreaterThan(10);
        refused.ShouldBeGreaterThan(10);
    }

    private static object withValuesFrom(Guid[] owners, Random random, object data)
    {
        // Kind 2 is not in the table the foreign key refers to
        var kind = random.Next(0, 12) == 0 ? LedgerKind.Savings : (LedgerKind)random.Next(0, 2);
        var owner = owners[random.Next(owners.Length)];
        var name = (random.Next(0, 2) == 0 ? "NAME " : "name ") + random.Next(0, 20);

        return data switch
        {
            LedgerOpened e => e with { Owner = owner, Kind = kind, Name = name },
            LedgerRestated e => e with { Owner = owner, Kind = kind, Name = name },
            LedgerRenamed e => e with { Name = name },
            _ => data
        };
    }

    // The table the foreign key refers to, which is not Marten's
    private async Task createKinds()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(
                $"create schema if not exists {SchemaName}; drop table if exists {SchemaName}.ledger_kinds cascade; create table {SchemaName}.ledger_kinds (id int primary key); insert into {SchemaName}.ledger_kinds values (0), (1)")
            .ExecuteNonQueryAsync();
    }

    private ForeignKey kindForeignKey(Table table) =>
        new($"fk_{table.Identifier.Name}_kind")
        {
            LinkedTable = new PostgresqlObjectName(SchemaName, "ledger_kinds"),
            ColumnNames = ["kind"],
            LinkedNames = ["id"]
        };

    [Fact]
    public async Task a_foreign_key_checks_every_value_and_lets_rows_share_a_statement()
    {
        var (combined, single) = await twoLedgers(x => x.Table.ForeignKeys.Add(kindForeignKey(x.Table)));

        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        (await writeBoth(combined, single,
                ids.Select(id => eventFor(id, opened("x", Guid.NewGuid(), LedgerKind.Credit))).ToArray()))
            .ShouldBe((1, null));

        // The wrong value is replaced by a later event, and is refused all the same
        (await writeBoth(combined, single,
                eventFor(ids[0], opened("x", Guid.NewGuid(), LedgerKind.Savings)),
                eventFor(ids[0], opened("x", Guid.NewGuid()))))
            .Violation.ShouldBe("23503 Key (kind)=(2) is not present in table \"ledger_kinds\".");
    }

    [Fact]
    public async Task a_row_that_refers_to_a_row_of_the_same_page()
    {
        // The owner of a ledger is another ledger
        var (combined, single) = await twoLedgers(projection => projection.Table.ForeignKeys.Add(
            new ForeignKey($"fk_{projection.Table.Identifier.Name}_owner")
            {
                LinkedTable = new PostgresqlObjectName(SchemaName, projection.Table.Identifier.Name),
                ColumnNames = ["owner"],
                LinkedNames = ["id"]
            }));

        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // Before the row it refers to is there. One statement for both would only look at its end.
        (await writeBoth(combined, single, eventFor(b, opened("b", a)), eventFor(a, opened("a", a))))
            .Violation.ShouldStartWith("23503");

        (await writeBoth(combined, single, eventFor(a, opened("a", a)), eventFor(b, opened("b", a)),
            eventFor(c, opened("c", b)), eventFor(a, new LedgerCredited(1, 1m)))).Violation.ShouldBeNull();

        // While a row still refers to it, and after
        (await writeBoth(combined, single, eventFor(b, new LedgerClosed()), eventFor(c, new LedgerClosed())))
            .Violation.ShouldStartWith("23503");
        (await writeBoth(combined, single, eventFor(c, new LedgerClosed()), eventFor(b, new LedgerClosed())))
            .Violation.ShouldBeNull();
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    public async Task a_timestamp_key_is_compared_as_PostgreSQL_stores_it(int seed)
    {
        var combined = new GaugeProjection("gauge_combined");
        var single = new GaugeProjection("gauge_single") { UseBatchedWrites = false };

        StoreOptions(opts =>
        {
            opts.Projections.Add(combined, ProjectionLifecycle.Inline);
            opts.Projections.Add(single, ProjectionLifecycle.Inline);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        combined.WhyNotBatched.ShouldBeNull();

        // PostgreSQL holds microseconds, so several of these are one row. Before 2000 it rounds the other way.
        // The largest value is infinity, and not the row of the value just below it.
        var random = new Random(seed);
        var keys = new[] { new DateTime(2026, 1, 1), new DateTime(2000, 1, 1), new DateTime(1970, 1, 1) }
            .SelectMany(x => Enumerable.Range(-14, 28).Select(i => new DateTimeOffset(x.AddTicks(i), TimeSpan.Zero)))
            .ToArray();

        for (var round = 0; round < 20; round++)
        {
            var pool = round % 5 == 4 ? keys.Append(DateTimeOffset.MaxValue).ToArray() : keys;
            var page = Enumerable.Range(0, 60).Select(_ =>
            {
                var at = pool[random.Next(pool.Length)];
                object data = random.Next(0, 6) switch
                {
                    0 => new GaugeSet(at, "set " + random.Next(100), random.Next(100)),
                    1 => new GaugeRemoved(at),
                    _ => new GaugeRead(at, random.Next(100))
                };
                return eventFor(Guid.NewGuid(), data);
            }).ToArray();

            (await write(single, page)).Violation.ShouldBeNull();
            var (statements, violation) = await write(combined, page);
            violation.ShouldBeNull();
            if (round % 5 != 4) statements.ShouldBeLessThan(6);

            var expected = await readGauges("gauge_single");
            expected.ShouldNotBeEmpty();
            (await readGauges("gauge_combined")).ShouldBe(expected);
        }
    }

    private async Task<List<string>> readGauges(string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var reader = await conn
            .CreateCommand($"select t::text from {SchemaName}.{table} t order by at").ExecuteReaderAsync();

        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }
}

public record GaugeSet(DateTimeOffset At, string Label, int Total);

public record GaugeRead(DateTimeOffset At, int Total);

public record GaugeRemoved(DateTimeOffset At);

public class GaugeProjection: FlatTableProjection
{
    public GaugeProjection(string tableName): base(tableName, SchemaNameSource.DocumentSchema)
    {
        Name = tableName;
        Table.AddColumn<DateTimeOffset>("at").AsPrimaryKey();

        Project<GaugeSet>(map =>
        {
            map.Map(x => x.Label);
            map.Map(x => x.Total);
            map.SetValue("reads", 0);
        }, x => x.At);

        Project<GaugeRead>(map =>
        {
            map.Increment(x => x.Total);
            map.Increment("reads");
        }, x => x.At);

        Delete<GaugeRemoved>(x => x.At);
    }
}
