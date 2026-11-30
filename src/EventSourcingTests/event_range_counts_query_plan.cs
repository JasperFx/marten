using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.MultiTenancy;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using NpgsqlTypes;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

public record PlannedBeaconLit(string Hill);

/// <summary>
///     marten#6206: each range count of <c>CountEventsInRangesAsync</c> must be an index range count on seq_id,
///     never a scan of mt_events, whatever the table's partitioning and tenancy. The table is filled straight
///     from SQL and analyzed, then the exact statement the database runs is EXPLAINed for a range that is a
///     small slice of a large table: the shape of a shard that is behind on a big store.
/// </summary>
public class event_range_counts_query_plan: OneOffConfigurationsContext
{
    // 20k is enough for the planner to cost a 1% range as an index range scan, and cheap to seed: every row pays a
    // foreign key lookup into mt_streams, which under archived-stream partitioning is a partitioned table. 100k rows
    // took 2.5 s locally on PG 15 and ran past Npgsql's 30 s default command timeout on a shared CI runner.
    private const int EventCount = 20_000;

    // Explicit, so a slow runner fails on the plan rather than on the seed
    private const int SeedTimeoutSeconds = 120;

    private readonly ITestOutputHelper _output;

    public event_range_counts_query_plan(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task a_range_count_reads_the_seq_id_index(bool archivedPartitioning, bool conjoined)
    {
        StoreOptions(opts =>
        {
            opts.Events.UseArchivedStreamPartitioning = archivedPartitioning;
            if (conjoined) opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        });

        // One single-event stream per tenant, plus one archived stream: the fill below fans out from these rows,
        // which keeps every foreign key from mt_events to mt_streams (tenant and is_archived included) satisfied
        var tenants = conjoined ? new[] { "acme", "globex" } : new[] { StorageConstants.DefaultTenantId };
        foreach (var tenant in tenants)
        {
            await using var session = theStore.LightweightSession(tenant);
            session.Events.StartStream(new PlannedBeaconLit(tenant));
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession(tenants[0]))
        {
            var archived = session.Events.StartStream(new PlannedBeaconLit("archived")).Id;
            await session.SaveChangesAsync();
            session.Events.ArchiveStream(archived);
            await session.SaveChangesAsync();
        }

        var table = $"{SchemaName}.mt_events";

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();

        await using (var fill = new NpgsqlCommand(
                         $"insert into {table} (seq_id, id, stream_id, version, data, type, timestamp, tenant_id, mt_dotnet_type, is_archived) " +
                         $"select nextval('{SchemaName}.mt_events_sequence'), gen_random_uuid(), e.stream_id, 1000 + g, e.data, e.type, e.timestamp, e.tenant_id, e.mt_dotnet_type, e.is_archived " +
                         $"from (select *, row_number() over (order by seq_id) - 1 as idx, count(*) over () as n from {table}) e, generate_series(1, {EventCount}) g " +
                         "where g % e.n = e.idx", conn) { CommandTimeout = SeedTimeoutSeconds })
        {
            (await fill.ExecuteNonQueryAsync()).ShouldBe(EventCount);
        }

        await using (var analyze = new NpgsqlCommand($"analyze {table}", conn) { CommandTimeout = SeedTimeoutSeconds })
        {
            await analyze.ExecuteNonQueryAsync();
        }

        await using var explain = new NpgsqlCommand(
            "explain " + MartenDatabase.CountEventsInRangeSql(table, conjoined), conn);
        explain.Parameters.Add(new NpgsqlParameter { Value = 10_000L, NpgsqlDbType = NpgsqlDbType.Bigint });
        explain.Parameters.Add(new NpgsqlParameter { Value = 10_200L, NpgsqlDbType = NpgsqlDbType.Bigint });
        if (conjoined)
        {
            explain.Parameters.Add(new NpgsqlParameter { Value = "acme", NpgsqlDbType = NpgsqlDbType.Varchar });
        }

        var lines = new System.Collections.Generic.List<string>();
        await using (var reader = await explain.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        }

        var plan = string.Join("\n", lines);
        _output.WriteLine(plan);

        plan.ShouldNotContain("Seq Scan");
        plan.ShouldContain("Index");

        if (archivedPartitioning)
        {
            // is_archived = false prunes the archived partition
            plan.ShouldNotContain("mt_events_archived");
        }
    }
}
