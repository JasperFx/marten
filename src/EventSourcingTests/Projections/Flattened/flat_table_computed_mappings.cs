using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections.Flattened;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace EventSourcingTests.Projections.Flattened;

public enum TripKind
{
    Short,
    Long
}

public record TripCarrier(string Name, decimal? Discount);

public record TripStarted(
    string Code,
    int Miles,
    int Extra,
    decimal Price,
    int? Bonus,
    TripKind Kind,
    TripCarrier Carrier);

public record TripExtended(int Miles);

public record TripCancelled(string Code);

/// <summary>
///     A mapping such as <c>Map(x => x.Miles * 2)</c> is an expression over the event, not a member of it. Only the
///     member was read, so the column silently held <c>Miles</c>.
/// </summary>
public class flat_table_computed_mappings: OneOffConfigurationsContext
{
    public class TripProjection: FlatTableProjection
    {
        private readonly int _factor;

        public TripProjection(int factor): base("trips", SchemaNameSource.DocumentSchema)
        {
            _factor = factor;
            Name = "trips";
            Table.AddColumn<string>("code").AsPrimaryKey();

            // The column of an enum is declared, as its type cannot be derived
            Table.AddColumn<string>("longer_kind");

            Project<TripStarted>(map =>
            {
                map.Map(x => x.Miles);
                map.Map(x => x.Miles * 2, "doubled");
                map.Map(x => x.Miles + x.Extra, "both");
                map.Map(x => x.Miles * _factor, "by_factor");
                map.Map(x => x.Miles > 5, "is_far");
                map.Map(x => x.Bonus ?? 7, "bonus");
                map.Map(x => x.Bonus.Value * 2, "bonus_doubled");
                map.Map(x => (int)x.Price, "whole_price");
                map.Map(x => x.Carrier.Name.Trim(), "carrier");
                map.Map(x => x.Carrier.Name, "carrier_as_is");
                map.Map(x => x.Kind == TripKind.Short ? TripKind.Long : x.Kind, "longer_kind");
                map.Map(x => "fixed", "literal");
                map.Increment(x => x.Miles * 10, "total");
            }, x => x.Code.Trim());

            Project<TripExtended>(map => map.Increment(x => x.Miles * 10, "total"), x => "T" + 1);

            Delete<TripCancelled>(x => x.Code.Trim());
        }
    }

    private void useTrips(int factor = 3)
    {
        StoreOptions(opts =>
        {
            opts.Advanced.DuplicatedFieldEnumStorage = EnumStorage.AsString;
            opts.Projections.Add(new TripProjection(factor), ProjectionLifecycle.Inline);
        });
    }

    private async Task append(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), events);
        await session.SaveChangesAsync();
    }

    private async Task<Dictionary<string, object>> tripRow(string code)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select * from {SchemaName}.trips where code = $1", conn);
        cmd.Parameters.AddWithValue(code);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, reader.GetValue);
    }

    [Fact]
    public async Task the_column_holds_the_value_of_the_expression()
    {
        useTrips();
        await append(new TripStarted(" T1 ", 10, 4, 2.7m, 5, TripKind.Short, new TripCarrier(" Acme ", null)));

        var row = await tripRow("T1");
        row.ShouldNotBeNull();
        row["miles"].ShouldBe(10);
        row["doubled"].ShouldBe(20);
        row["both"].ShouldBe(14);
        row["by_factor"].ShouldBe(30);
        row["is_far"].ShouldBe(true);
        row["bonus"].ShouldBe(5);
        row["bonus_doubled"].ShouldBe(10);

        // C# cuts the fraction off, and a cast in PostgreSQL would round it
        row["whole_price"].ShouldBe(2);
        row["carrier"].ShouldBe("Acme");
        row["carrier_as_is"].ShouldBe(" Acme ");
        row["longer_kind"].ShouldBe("Long");
        row["literal"].ShouldBe("fixed");
        row["total"].ShouldBe(100);
    }

    [Fact]
    public async Task a_null_on_the_way_is_a_null_in_the_column()
    {
        // As for x => x.Carrier.Name. The expression by itself would throw and stop the projection
        useTrips();
        await append(new TripStarted("T1", 10, 4, 2.7m, null, TripKind.Long, null));

        var row = await tripRow("T1");
        row["bonus"].ShouldBe(7);
        row["bonus_doubled"].ShouldBe(DBNull.Value);
        row["carrier"].ShouldBe(DBNull.Value);
        row["carrier_as_is"].ShouldBe(DBNull.Value);
        row["doubled"].ShouldBe(20);
    }

    [Fact]
    public async Task increments_and_keys_use_the_expression()
    {
        useTrips();
        await append(new TripStarted("T1", 10, 4, 2.7m, 5, TripKind.Short, null));
        await append(new TripExtended(1), new TripExtended(2));

        (await tripRow("T1"))["total"].ShouldBe(130);

        await append(new TripCancelled(" T1"));
        (await tripRow("T1")).ShouldBeNull();
    }

    public record Lap(string Name, int Miles);

    // One silent case by itself, so that nothing else in the projection can fail first
    public class LapProjection: FlatTableProjection
    {
        public LapProjection(): base("laps", SchemaNameSource.DocumentSchema)
        {
            Name = "laps";
            Table.AddColumn<Guid>("id").AsPrimaryKey();
            Project<Lap>(map =>
            {
                map.Map(x => x.Miles * 2);
                map.Map(x => x.Name.Trim());
            });
        }
    }

    [Fact]
    public async Task without_a_column_name_the_column_keeps_the_name_of_the_member()
    {
        StoreOptions(opts => opts.Projections.Add<LapProjection>(ProjectionLifecycle.Inline));
        await append(new Lap(" first ", 10));

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select miles, name from {SchemaName}.laps", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(20);
        reader.GetString(1).ShouldBe("first");
    }

    [Fact]
    public async Task a_rebuild_applies_the_events_because_sql_cannot_run_the_expression()
    {
        var laps = new LapProjection();
        StoreOptions(opts => opts.Projections.Add(laps, ProjectionLifecycle.Async));
        await append(new Lap(" first ", 10));

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("laps", CancellationToken.None);

        laps.SqlRebuildRangesWritten.ShouldBe(0);
        laps.TryBuildSqlRebuild(theStore, new ShardName("laps"), out _, out var reason).ShouldBeFalse();
        reason.ShouldContain("computed");

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select miles from {SchemaName}.laps", conn);
        (await cmd.ExecuteScalarAsync()).ShouldBe(20);
    }
}
