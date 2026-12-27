using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace DocumentDbTests.Bugs;

public enum Bug6444Color
{
    Red,
    Green,
    Blue
}

public class Bug6444Doc
{
    public Guid Id { get; set; }
    public Bug6444Color Color { get; set; }
    public DateTime Moment { get; set; }
    public List<int> Numbers { get; set; } = new();
}

/// <summary>
/// #6444. A duplicated field's column is written by the binder on Store, and by UpdateSqlFragment() from the stored
/// JSON when the column is added to a table that has rows (and in the refresh after a patch). Each case here adds the
/// duplicated field to a table with a row in it, then stores a second document with the same values, and expects the
/// backfilled column to equal the stored one.
/// </summary>
public partial class duplicated_field_regressions
{
    private static string berlin()
    {
        // The DateTime case depends on the session's time zone, which is UTC on CI
        return new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString) { Timezone = "Europe/Berlin" }
            .ConnectionString;
    }

    private async Task backfilledColumnShouldMatchStoredColumn(Action<StoreOptions> configure,
        Action<StoreOptions> duplicate, string column)
    {
        var before = SeparateStore(opts =>
        {
            opts.Connection(berlin());
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            configure(opts);
            opts.Schema.For<Bug6444Doc>();
        });
        await before.Advanced.Clean.CompletelyRemoveAsync(typeof(Bug6444Doc));

        var backfilled = new Bug6444Doc
        {
            Id = Guid.NewGuid(),
            Color = Bug6444Color.Green,
            Moment = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc),
            Numbers = [1, 2, 3]
        };

        await using (var session = before.LightweightSession())
        {
            session.Store(backfilled);
            await session.SaveChangesAsync();
        }

        var after = SeparateStore(opts =>
        {
            opts.Connection(berlin());
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            configure(opts);
            duplicate(opts);
        });
        await after.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var stored = new Bug6444Doc
        {
            Id = Guid.NewGuid(), Color = backfilled.Color, Moment = backfilled.Moment, Numbers = backfilled.Numbers
        };

        await using (var session = after.LightweightSession())
        {
            session.Store(stored);
            await session.SaveChangesAsync();
        }

        await using var conn = new NpgsqlConnection(berlin());
        await conn.OpenAsync();

        async Task<string> columnFor(Guid id)
        {
            var cmd = conn.CreateCommand($"select {column}::text from {SchemaName}.mt_doc_bug6444doc where id = :id");
            cmd.AddNamedParameter("id", id);
            return (string)(await cmd.ExecuteScalarAsync());
        }

        (await columnFor(backfilled.Id)).ShouldBe(await columnFor(stored.Id));
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6444_backfill_agrees_with_store.enum_serialized_as_integer_duplicated_as_string")]
    public Task enum_serialized_as_integer_duplicated_as_string()
    {
        return backfilledColumnShouldMatchStoredColumn(opts =>
            {
                opts.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);
                opts.Advanced.DuplicatedFieldEnumStorage = EnumStorage.AsString;
            },
            opts => opts.Schema.For<Bug6444Doc>().Duplicate(x => x.Color), "color");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6444_backfill_agrees_with_store.enum_serialized_as_string_duplicated_as_integer")]
    public Task enum_serialized_as_string_duplicated_as_integer()
    {
        return backfilledColumnShouldMatchStoredColumn(opts =>
            {
                opts.UseSystemTextJsonForSerialization(EnumStorage.AsString);
                opts.Advanced.DuplicatedFieldEnumStorage = EnumStorage.AsInteger;
            },
            opts => opts.Schema.For<Bug6444Doc>().Duplicate(x => x.Color), "color");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6444_backfill_agrees_with_store.date_time_as_timestamp_with_time_zone")]
    public Task date_time_as_timestamp_with_time_zone()
    {
        return backfilledColumnShouldMatchStoredColumn(opts =>
            {
                opts.UseSystemTextJsonForSerialization();
                opts.Advanced.DuplicatedFieldUseTimestampWithoutTimeZoneForDateTime = false;
            },
            opts => opts.Schema.For<Bug6444Doc>().Duplicate(x => x.Moment), "moment");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6444_backfill_agrees_with_store.list_with_the_default_column_type")]
    public Task list_with_the_default_column_type()
    {
        return backfilledColumnShouldMatchStoredColumn(opts => opts.UseSystemTextJsonForSerialization(),
            opts => opts.Schema.For<Bug6444Doc>().Duplicate(x => x.Numbers), "numbers");
    }
}
