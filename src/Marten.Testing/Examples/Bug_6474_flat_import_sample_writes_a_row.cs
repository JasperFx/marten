using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace Marten.Testing.Examples;

/// <summary>
///     #6474: the <c>FlatImportProjection</c> sample on the flat table page never wrote a row, because no event mapped
///     every column, so every event got an UPDATE-only function (#4255). This runs the sample as the docs show it.
/// </summary>
public class Bug_6474_flat_import_sample_writes_a_row: OneOffConfigurationsContext
{
    [Fact]
    public async Task the_documented_flat_import_projection_writes_and_updates_its_row()
    {
        StoreOptions(opts => opts.Projections.Add(new FlatImportProjection(), ProjectionLifecycle.Inline));

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new ImportStarted(DateTimeOffset.UtcNow, "invoices", "c-1", 3));
            session.Events.Append(id, new ImportProgress("one", 10, 1), new ImportProgress("two", 5, 0));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(id, new ImportFinished(DateTimeOffset.UtcNow));
            await session.SaveChangesAsync();
        }

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand(
            $"select activity_type, total_steps, step_number, records, status from {theStore.Options.Events.DatabaseSchemaName}.import_history where id = :id");
        cmd.AddNamedParameter("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();

        (await reader.ReadAsync()).ShouldBeTrue("the sample wrote no row");
        reader.GetString(0).ShouldBe("invoices");
        reader.GetInt32(1).ShouldBe(3);
        reader.GetInt32(2).ShouldBe(2);
        reader.GetInt32(3).ShouldBe(15);
        reader.GetString(4).ShouldBe("completed");
    }
}
