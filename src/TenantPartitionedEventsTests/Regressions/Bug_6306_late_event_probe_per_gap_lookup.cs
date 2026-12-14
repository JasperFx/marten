#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Events.Daemon.HighWater;
using Marten.Events.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Weasel.Postgresql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Regressions;

/// <summary>
///     #6306: under per-tenant partitioned events the late event probe's tenant match is a plain equality, so
///     PostgreSQL pulled the lateral lookup of each gap up into a join and hash-joined the gaps against every
///     partition of <c>mt_events</c> on every probe. The <c>offset 0</c> keeps it one index range lookup per gap.
/// </summary>
public class Bug_6306_late_event_probe_per_gap_lookup: PartitionedStoreContext
{
    private static readonly string[] Tenants = ["red", "green", "blue"];

    private const int EventsPerTenant = 20;
    private const long Gap = 10;

    private readonly ITestOutputHelper _output;

    public Bug_6306_late_event_probe_per_gap_lookup(ITestOutputHelper output)
    {
        _output = output;
    }

    protected override string SchemaPrefix => "tp_6306";

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Events.AddEventType<Bug6306Ticked>();
        opts.Projections.EnableLateEventDetection = true;
    }

    [Fact]
    public async Task the_probe_looks_up_each_gap_by_index_and_records_the_late_event()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, Tenants);

        foreach (var tenant in Tenants)
        {
            await using var session = Store.LightweightSession(tenant);
            session.Events.StartStream(Guid.NewGuid(),
                Enumerable.Range(1, EventsPerTenant).Select(i => (object)new Bug6306Ticked(i)).ToArray());
            await session.SaveChangesAsync();
        }

        (await scalar($"select max(seq_id) from {Schema}.mt_events where tenant_id = 'red'")).ShouldBe(EventsPerTenant);

        // Red's event 10 had not committed when red's mark skipped (5, 20]: take it out, and put it back later
        await execute($@"
create table {Schema}.bug_6306_held as select * from {Schema}.mt_events where tenant_id = 'red' and seq_id = {Gap};
delete from {Schema}.mt_events where tenant_id = 'red' and seq_id = {Gap};
insert into {Schema}.{EventProgressionSkippingTable.Name} (ending_sequence, tenant_id, starting_sequence, reason, gaps)
values ({EventsPerTenant}, 'red', 5, 'LiveTransaction', '{{{Gap},{Gap}}}');
analyze {Schema}.mt_events;");

        var nodes = await mtEventsNodesExecutedBy(LateEventRecovery.RecordLateEventsSql(Store.Options.EventGraph));
        nodes.ShouldNotBeEmpty();

        foreach (var node in nodes)
        {
            node.Ancestors.ShouldNotContain("Hash Join", $"{node.NodeType} on {node.Relation} sits under a hash join");
            node.Ancestors.ShouldNotContain("Merge Join", $"{node.NodeType} on {node.Relation} sits under a merge join");

            var bounded = (node.IndexCond ?? "").Contains("first_missing") || (node.Filter ?? "").Contains("first_missing");
            (bounded || node.Rows * node.Loops <= 1).ShouldBeTrue(
                $"{node.NodeType} on {node.Relation} read {node.Rows * node.Loops} rows without a bound on the gap");
        }

        // The event commits late, and the probe records it for red only
        await execute($"insert into {Schema}.mt_events select * from {Schema}.bug_6306_held");

        var detector = new HighWaterDetector((MartenDatabase)Store.Storage.Database, Store.Options.EventGraph,
            NullLogger.Instance);
        await detector.LateEvents.ProbeAsync(CancellationToken.None);

        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(1);
        (await scalar($@"select count(*) from {Schema}.{LateEventsTable.Name}
where seq_id = {Gap} and tenant_id = 'red' and skip_starting_sequence = 5 and skip_ending_sequence = {EventsPerTenant}
  and skip_reason = 'LiveTransaction'")).ShouldBe(1);

        // Found once
        await detector.LateEvents.ProbeAsync(CancellationToken.None);
        (await scalar($"select count(*) from {Schema}.{LateEventsTable.Name}")).ShouldBe(1);
    }

    private sealed record PlanNode(string NodeType, string? Relation, double Loops, double Rows, string? IndexCond,
        string? Filter, IReadOnlyList<string> Ancestors);

    // The plan nodes over mt_events (or its partitions) that ran at least once, from an EXPLAIN ANALYZE of the
    // statement in a transaction that is rolled back
    private async Task<IReadOnlyList<PlanNode>> mtEventsNodesExecutedBy(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var cmd = conn.CreateCommand($"explain (analyze, format json) {sql}");
        cmd.Transaction = tx;
        var json = (string)(await cmd.ExecuteScalarAsync())!;
        await tx.RollbackAsync();

        _output.WriteLine(json);

        var nodes = new List<PlanNode>();
        using var plan = JsonDocument.Parse(json);

        void walk(JsonElement node, List<string> ancestors)
        {
            string? text(string name) => node.TryGetProperty(name, out var value) ? value.GetString() : null;

            var type = node.GetProperty("Node Type").GetString()!;
            var relation = text("Relation Name");
            var loops = node.GetProperty("Actual Loops").GetDouble();
            if (relation != null && relation.StartsWith("mt_events") && loops > 0)
            {
                nodes.Add(new PlanNode(type, relation, loops, node.GetProperty("Actual Rows").GetDouble(),
                    text("Index Cond"), text("Filter"), ancestors.ToList()));
            }

            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray()) walk(child, [..ancestors, type]);
            }
        }

        walk(plan.RootElement[0].GetProperty("Plan"), []);
        return nodes;
    }

    private async Task<long> scalar(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var raw = await conn.CreateCommand(sql).ExecuteScalarAsync();
        return raw is long l ? l : Convert.ToInt64(raw ?? 0L);
    }

    private async Task execute(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }
}

public record Bug6306Ticked(int Number);
