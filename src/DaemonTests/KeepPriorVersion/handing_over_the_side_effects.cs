using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     Writes a row for every event it performs the side effects of, in the transaction that stores its progress. So two
///     rows for one event are two messages, and an event without a row is a message that nobody sent.
/// </summary>
public partial class LedgerProjection: SingleStreamProjection<Tally, Guid>
{
    private readonly string _schema;

    public LedgerProjection(string schema, uint version, uint? prior)
    {
        _schema = schema;
        Name = "Ledger";
        Version = version;
        if (prior.HasValue) KeepPriorVersion(prior.Value);
    }

    public override Tally Evolve(Tally snapshot, Guid id, IEvent e)
    {
        snapshot ??= new Tally { Id = id };
        snapshot.Total += ((Counted)e.Data).Amount;
        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Tally> slice)
    {
        foreach (var e in slice.Events())
        {
            operations.QueueSqlCommand($"insert into {_schema}.ledger (seq, version) values (?, ?)", e.Sequence,
                (int)Version);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     marten#6420: several nodes of several releases over one database. Every event gets its side effects exactly once
/// </summary>
public abstract class HandoverContext: IAsyncLifetime
{
    private readonly List<DocumentStore> _stores = new();
    protected readonly Guid Stream = Guid.NewGuid();
    protected string Schema => GetType().Name.ToLowerInvariant();

    public async ValueTask InitializeAsync()
    {
        await Sql($"drop schema if exists {Schema} cascade; create schema {Schema}; create table {Schema}.ledger (seq bigint, version int)");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores) await store.DisposeAsync();
    }

    /// <summary>
    ///     A node of the release with this version of the projection
    /// </summary>
    protected DocumentStore Node(uint version, uint? prior = null, Action<StoreOptions> configure = null)
    {
        var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.Projections.VersionComparisonTime = 100.Milliseconds();
            opts.Projections.VersionTakeoverTime = 1.Seconds();
            opts.Projections.Add(new LedgerProjection(Schema, version, prior), ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
        _stores.Add(store);
        return store;
    }

    protected static async Task<IProjectionDaemon> Run(DocumentStore node)
    {
        var daemon = await node.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        return daemon;
    }

    protected static async Task CatchUp(DocumentStore node)
    {
        using var daemon = await node.BuildProjectionDaemonAsync();
        await daemon.CatchUpAsync(CancellationToken.None);
    }

    protected async Task Append(DocumentStore node, int events)
    {
        await using var session = node.LightweightSession();
        session.Events.Append(Stream, Enumerable.Range(0, events).Select(object (_) => new Counted(1)).ToArray());
        await session.SaveChangesAsync();
    }

    protected static async Task Sql(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    protected static async Task<long[]> Numbers(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var reader = await conn.CreateCommand(sql).ExecuteReaderAsync();
        var values = new List<long>();
        while (await reader.ReadAsync()) values.Add(reader.GetInt64(0));
        return values.ToArray();
    }

    /// <summary>
    ///     Wait until every event had its side effects, and a bit longer to see whether any of them gets them again
    /// </summary>
    protected async Task EveryEventHadItsSideEffectsOnce(TimeSpan? patience = null)
    {
        var until = DateTime.UtcNow + (patience ?? 20.Seconds());
        long[] missing;
        do
        {
            await Task.Delay(100);
            missing = await Numbers(
                $"select seq_id from {Schema}.mt_events where seq_id not in (select seq from {Schema}.ledger) order by 1");
        } while (missing.Length > 0 && DateTime.UtcNow < until);

        await Task.Delay(500);
        var twice = await Numbers($"select seq from {Schema}.ledger group by seq having count(*) > 1 order by 1");

        ($"{missing.Length} missing: {string.Join(",", missing.Take(20))}, {twice.Length} double: {string.Join(",", twice.Take(20))}")
            .ShouldBe("0 missing: , 0 double: ");
    }

    protected Task<long[]> PerformedBy(uint version) =>
        Numbers($"select seq from {Schema}.ledger where version = {version} order by 1");
}

public class handing_over_the_side_effects: HandoverContext
{
    [Fact]
    public async Task a_node_with_both_versions_next_to_one_that_dropped_the_prior_version()
    {
        await Append(Node(1), 10);
        await CatchUp(Node(1));

        var both = Node(2, 1);
        await CatchUp(both);

        using var alone = await Run(Node(2));
        using var next = await Run(both);
        for (var i = 0; i < 10; i++)
        {
            await Append(both, 3);
            await Task.Delay(100);
        }

        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task the_new_version_ran_on_after_the_prior_one_stopped()
    {
        await Append(Node(1), 10);
        await CatchUp(Node(1));

        var both = Node(2, 1);
        await CatchUp(both);

        using (var daemon = await both.BuildProjectionDaemonAsync())
        {
            await daemon.StartAgentAsync("Ledger:V2:All", CancellationToken.None);
            await Append(both, 5);
            await Task.Delay(500);
            await daemon.StopAllAsync();
        }

        using var alone = await Run(Node(2));
        await EveryEventHadItsSideEffectsOnce();
    }

    [Fact]
    public async Task back_to_the_previous_release()
    {
        await Append(Node(1), 10);
        await CatchUp(Node(1));
        await CatchUp(Node(2, 1));

        var alone = Node(2);
        await Append(alone, 5);
        await CatchUp(alone);

        using (await Run(Node(2, 1)))
        {
            await Append(alone, 5);
            await EveryEventHadItsSideEffectsOnce();
        }

        using var first = await Run(Node(1));
        await Append(alone, 5);
        await EveryEventHadItsSideEffectsOnce();
    }
}
