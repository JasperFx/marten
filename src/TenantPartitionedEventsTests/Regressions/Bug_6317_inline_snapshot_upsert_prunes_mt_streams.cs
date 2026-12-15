#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Services;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Xunit;

namespace TenantPartitionedEventsTests.Regressions;

public record Bug6317Bumped;

public class Bug6317Counter
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Count { get; set; }

    public void Apply(Bug6317Bumped _) => Count++;
}

/// <summary>
/// #6317: the inline single-stream snapshot's upsert looked the stream version up in its
/// <c>ON CONFLICT</c> branch with <c>mt_streams.tenant_id = {table}.tenant_id</c>. PostgreSQL can't prune
/// partitions at plan time on a column of the target row, so under <c>UseTenantPartitionedEvents</c> every
/// tenant's <c>mt_streams</c> partition was planned and scanned. Saves got slower with every tenant added
/// (about 37 ms a document at 1,000 tenants). The tenant is now a bound parameter (weasel#948).
/// </summary>
public class Bug_6317_inline_snapshot_upsert_prunes_mt_streams: PartitionedStoreContext
{
    protected override string SchemaPrefix => "tp_6317";

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Events.AddEventType<Bug6317Bumped>();
        opts.Projections.Snapshot<Bug6317Counter>(SnapshotLifecycle.Inline);

        // Store-wide, so the session that saves is certain to log through it
        opts.Logger(_logger);
    }

    private readonly CaptureLogger _logger = new();

    [Fact]
    public async Task the_upsert_plans_only_the_writing_tenants_mt_streams_partition()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "alpha", "beta", "gamma");

        var id = Guid.NewGuid();
        await using (var session = Store.LightweightSession("alpha"))
        {
            session.Events.StartStream<Bug6317Counter>(id, new Bug6317Bumped());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var capture = new UpsertCapture();
        _logger.Current = capture;
        await using (var session = Store.LightweightSession("alpha"))
        {
            session.Events.Append(id, new Bug6317Bumped());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        capture.Upsert.ShouldNotBeNull("the snapshot's write was not captured; saw: " + string.Join(" || ", capture.Seen));

        await using var conn = new NpgsqlConnection(Marten.Testing.Harness.ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var explain = new NpgsqlCommand("explain " + capture.Upsert!.Value.Sql, conn);
        foreach (var parameter in capture.Upsert.Value.Parameters) explain.Parameters.Add(parameter);

        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken)) plan.Add(reader.GetString(0));
        }

        var partitions = plan
            // "Index Scan using mt_streams_alpha_pkey on mt_streams_alpha": the scanned partition follows "on"
            .SelectMany(line => Regex.Matches(line, @"\bon (?:\w+\.)?(mt_streams_\w+)").Select(m => m.Groups[1].Value))
            .Distinct()
            .ToArray();

        partitions.Length.ShouldBe(1,
            "every stream-version lookup should prune to tenant alpha's partition, but the plan read: "
            + string.Join(", ", partitions));
    }

    [Fact]
    public async Task each_tenant_snapshot_takes_its_own_streams_version()
    {
        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, "alpha", "beta");

        // The same stream id in both tenants, at different versions, so a lookup bound to the wrong tenant
        // shows up as the wrong version
        var id = Guid.NewGuid();
        foreach (var (tenant, count) in new[] { ("alpha", 2), ("beta", 5) })
        {
            await using var session = Store.LightweightSession(tenant);
            session.Events.StartStream<Bug6317Counter>(id, new Bug6317Bumped());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);

            // Each later save takes the upsert's ON CONFLICT branch
            for (var i = 1; i < count; i++)
            {
                session.Events.Append(id, new Bug6317Bumped());
                await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
        }

        foreach (var (tenant, count) in new[] { ("alpha", 2), ("beta", 5) })
        {
            await using var query = Store.QuerySession(tenant);
            var counter = await query.LoadAsync<Bug6317Counter>(id, TestContext.Current.CancellationToken);
            counter.ShouldNotBeNull();
            counter.Count.ShouldBe(count);
            counter.Version.ShouldBe(count);
        }
    }

    private class CaptureLogger: IMartenLogger
    {
        public UpsertCapture Current { get; set; } = new();

        public IMartenSessionLogger StartSession(IQuerySession session) => Current;

        public void SchemaChange(string sql)
        {
        }
    }

    private class UpsertCapture: IMartenSessionLogger
    {
        public (string Sql, NpgsqlParameter[] Parameters)? Upsert { get; private set; }

        public List<string> Seen { get; } = new();

        public void OnBeforeExecute(NpgsqlBatch batch) => capture(batch);

        // The save's batch reaches the logger here; parameters are still attached after execution
        public void LogSuccess(NpgsqlBatch batch) => capture(batch);

        private void capture(NpgsqlBatch batch)
        {
            foreach (var command in batch.BatchCommands)
            {
                Seen.Add(command.CommandText);

                // The snapshot's write: the upsert, or the update path, both carry the stream-version lookup
                if (command.CommandText.Contains("bug6317counter", StringComparison.OrdinalIgnoreCase) &&
                    command.CommandText.Contains("mt_streams"))
                {
                    var parameters = new List<NpgsqlParameter>();
                    foreach (NpgsqlParameter parameter in command.Parameters) parameters.Add(parameter.Clone());
                    Upsert = (command.CommandText, parameters.ToArray());
                }
            }
        }

        public void OnBeforeExecute(NpgsqlCommand command)
        {
            Seen.Add("(command) " + command.CommandText);
        }

        public void LogSuccess(NpgsqlCommand command)
        {
        }

        public void LogFailure(NpgsqlCommand command, Exception ex)
        {
        }

        public void LogFailure(NpgsqlBatch batch, Exception ex)
        {
        }

        public void LogFailure(Exception ex, string message)
        {
        }

        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit)
        {
        }
    }
}
