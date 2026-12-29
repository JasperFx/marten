using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Events.Projections.Flattened;
using Npgsql;
using Shouldly;

namespace EventSourcingTests.Projections.Flattened;

// #6521: one set of events that uses every kind of flat table mapping, for the tests that compare the ways a
// flat table projection can write the same events: one statement per event, combined by row, and the SQL rebuild.

public enum LedgerKind
{
    Cash,
    Credit,
    Savings
}

// Maps every column, so it creates the row
public record LedgerOpened(string Name, int Units, decimal Amount, LedgerKind Kind, Guid Owner, bool Active);

// Each of these maps some columns, so it only changes a row that is there
public record LedgerCredited(int Units, decimal Amount);

public record LedgerDebited(int Units, decimal Amount);

public record LedgerRenamed(string Name);

public record LedgerUnitsCounted(int Units);

public record LedgerAdjusted(int? Units);

// Maps every column as well, with additions where LedgerOpened sets
public record LedgerRestated(string Name, int Units, decimal Amount, LedgerKind Kind, Guid Owner, bool Active);

// Maps only the owner, which some of the tests put a unique index on
public record LedgerTransferred(Guid Owner);

public record LedgerClosed;

public class LedgerProjection: FlatTableProjection
{
    public LedgerProjection(string tableName): base(tableName, SchemaNameSource.DocumentSchema)
    {
        Name = tableName;

        Table.AddColumn<Guid>("id").AsPrimaryKey();

        // The column of an enum is declared, as its type cannot be derived
        Table.AddColumn<int>("kind");

        Project<LedgerOpened>(map =>
        {
            map.Map(x => x.Name);
            map.Map(x => x.Units);
            map.Map(x => x.Amount);
            map.Map(x => x.Kind, "kind");
            map.Map(x => x.Owner);
            map.Map(x => x.Active);
            map.SetValue("status", "open");
            map.Increment("events");
            map.SetValue("credits", 0);
        });

        Project<LedgerCredited>(map =>
        {
            map.Increment(x => x.Units);
            map.Increment(x => x.Amount);
            map.Increment("events");
            map.Increment("credits");
        });

        Project<LedgerDebited>(map =>
        {
            map.Decrement(x => x.Units);
            map.Decrement(x => x.Amount);
            map.Increment("events");
            map.Decrement("credits");
        });

        Project<LedgerRenamed>(map =>
        {
            map.Map(x => x.Name);
            map.SetValue("status", "renamed");
        });

        Project<LedgerUnitsCounted>(map =>
        {
            map.Map(x => x.Units);
            map.Increment("events");
        });

        Project<LedgerAdjusted>(map =>
        {
            // Adding a null leaves the column null until something sets it again
            map.Increment(x => x.Units);
        });

        Project<LedgerRestated>(map =>
        {
            map.Map(x => x.Name);
            map.Increment(x => x.Units);
            map.Decrement(x => x.Amount);
            map.Map(x => x.Kind, "kind");
            map.Map(x => x.Owner);
            map.Map(x => x.Active);
            map.SetValue("status", "restated");

            // Starts a new row at 0, takes 1 from a row that is there
            map.Decrement("events");
            map.Increment("credits");
        });

        Project<LedgerTransferred>(map => map.Map(x => x.Owner));

        Delete<LedgerClosed>();
    }
}

public static class Ledgers
{
    /// <summary>
    ///     A stream's worth of events in a random order: events that cannot create the row before the one that
    ///     does, deletions in the middle, more than one event that maps every column
    /// </summary>
    public static List<object> RandomEvents(Random random, int count)
    {
        var events = new List<object>();
        for (var i = 0; i < count; i++)
        {
            events.Add(random.Next(0, 20) switch
            {
                < 4 => opened(random),
                < 8 => new LedgerCredited(random.Next(1, 50), random.Next(1, 5000) / 100m),
                < 11 => new LedgerDebited(random.Next(1, 50), random.Next(1, 5000) / 100m),
                < 13 => new LedgerRenamed("renamed " + random.Next(1000)),
                < 15 => new LedgerUnitsCounted(random.Next(1, 500)),
                < 16 => new LedgerAdjusted(random.Next(0, 3) == 0 ? null : random.Next(1, 10)),
                < 19 => new LedgerRestated("restated " + random.Next(1000), random.Next(1, 50),
                    random.Next(1, 5000) / 100m, (LedgerKind)random.Next(0, 3), Guid.NewGuid(),
                    random.Next(0, 2) == 0),
                _ => new LedgerClosed()
            });
        }

        return events;
    }

    private static LedgerOpened opened(Random random)
    {
        return new LedgerOpened("ledger " + random.Next(1000), random.Next(1, 500), random.Next(1, 100000) / 100m,
            (LedgerKind)random.Next(0, 3), Guid.NewGuid(), random.Next(0, 2) == 0);
    }

    /// <summary>
    ///     The rows of a ledger table as text, ordered by their key
    /// </summary>
    public static async Task<List<string>> ReadRowsAsync(string schema, string table)
    {
        await using var conn = new NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        var rows = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select id, name, units, amount, kind, owner, active, status, events, credits from {schema}.{table} order by id";

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(values.Select(x => x is DBNull ? "null" : Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)).Join("|"));
        }

        return rows;
    }

    public static async Task ShouldHaveTheSameRowsAsync(string schema, string expectedTable, string actualTable)
    {
        var expected = await ReadRowsAsync(schema, expectedTable);
        var actual = await ReadRowsAsync(schema, actualTable);

        actual.Count.ShouldBe(expected.Count, $"{actualTable} has another number of rows than {expectedTable}");

        for (var i = 0; i < expected.Count; i++)
        {
            actual[i].ShouldBe(expected[i]);
        }
    }

    private static string Join(this IEnumerable<string> values, string separator)
    {
        return string.Join(separator, values);
    }
}
