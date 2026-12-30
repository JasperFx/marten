#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.ShardCounts;

public record ParcelScanned(int Number);

/// <summary>Holds the sequence of every event it was given, so a lost event and a doubled one both show.</summary>
public class Parcel
{
    public Guid Id { get; set; }
    public List<long> Sequences { get; set; } = new();
}

public partial class ParcelProjection: SingleStreamProjection<Parcel, Guid>
{
    public ParcelProjection()
    {
        Name = "Parcels";
    }

    /// <summary>What every page of events waits for before it is applied.</summary>
    public Task Gate { get; init; } = Task.CompletedTask;

    public override Task EnrichEventsAsync(SliceGroup<Parcel, Guid> group, IQuerySession querySession,
        CancellationToken cancellation)
        => Gate.WaitAsync(cancellation);

    public Parcel Create(IEvent<ParcelScanned> e) => new() { Id = e.StreamId, Sequences = [e.Sequence] };

    public void Apply(IEvent<ParcelScanned> e, Parcel parcel) => parcel.Sequences.Add(e.Sequence);
}

/// <summary>A self-aggregating snapshot.</summary>
public partial class ParcelTotal
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public void Apply(ParcelScanned e) => Total += e.Number;
}

public class ParcelRoute
{
    public string Id { get; set; } = "";
    public List<long> Sequences { get; set; } = new();
}

/// <summary>A multi-stream projection that groups by stream, over string stream keys.</summary>
public partial class ParcelRouteProjection: MultiStreamProjection<ParcelRoute, string>
{
    public ParcelRouteProjection()
    {
        Name = "ParcelRoutes";
        IdentityFromStream<ParcelScanned>();
    }

    public void Apply(IEvent<ParcelScanned> e, ParcelRoute route) => route.Sequences.Add(e.Sequence);
}

/// <summary>
///     marten#6005: stores over one schema with different shard counts, as the nodes of a rolling deployment have them.
/// </summary>
public abstract class ShardCountContext: IAsyncLifetime
{
    protected static readonly TimeSpan Timeout = 60.Seconds();

    private readonly List<IDisposable> _disposables = new();
    private readonly string _schema;

    protected ShardCountContext(string schema)
    {
        _schema = schema;
    }

    protected static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    protected string ProgressionTable => $"{_schema}.mt_event_progression";

    protected string SchemaName => _schema;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await conn.DropSchemaAsync(_schema, Cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in Enumerable.Reverse(_disposables))
        {
            if (disposable is IProjectionDaemon daemon) await daemon.StopAllAsync();
            disposable.Dispose();
        }
    }

    protected void Configure(StoreOptions opts, int shardCount, uint version = 1, Task? gate = null)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = _schema;
        opts.AutoCreateSchemaObjects = AutoCreate.All;
        opts.DisableNpgsqlLogging = true;
        opts.Projections.Add(new ParcelProjection { Version = version, Gate = gate ?? Task.CompletedTask }, ProjectionLifecycle.Async,
            asyncConfiguration: o => o.ShardCount = shardCount);
    }

    protected DocumentStore StoreWith(int shardCount, uint version = 1, Action<StoreOptions>? configure = null,
        Task? gate = null)
    {
        var store = DocumentStore.For(opts =>
        {
            Configure(opts, shardCount, version, gate);
            configure?.Invoke(opts);
        });
        _disposables.Add(store);
        return store;
    }

    protected async Task<IProjectionDaemon> DaemonAsync(IDocumentStore store, bool start = true)
    {
        var daemon = await store.BuildProjectionDaemonAsync();
        _disposables.Add(daemon);
        if (start) await daemon.StartAllAsync();
        return daemon;
    }

    protected static async Task<Guid[]> AppendAsync(IDocumentStore store, int streams, int eventsEach = 2)
    {
        var ids = Enumerable.Range(0, streams).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var chunk in ids.Chunk(500))
        {
            await using var session = store.LightweightSession();
            foreach (var id in chunk)
            {
                session.Events.StartStream<Parcel>(id,
                    Enumerable.Range(1, eventsEach).Select(x => (object)new ParcelScanned(x)));
            }

            await session.SaveChangesAsync(Cancellation);
        }

        return ids;
    }

    protected static async Task AppendToAsync(IDocumentStore store, IEnumerable<Guid> ids)
    {
        foreach (var chunk in ids.Chunk(500))
        {
            await using var session = store.LightweightSession();
            foreach (var id in chunk) session.Events.Append(id, new ParcelScanned(99));
            await session.SaveChangesAsync(Cancellation);
        }
    }

    /// <summary>Every document has exactly the events of its stream, once and in order.</summary>
    protected static async Task EveryEventWasAppliedOnceAsync(IDocumentStore store, int streams)
    {
        await using var query = store.QuerySession();

        var expected = (await query.Events.QueryAllRawEvents().OrderBy(x => x.Sequence).ToListAsync(Cancellation))
            .GroupBy(x => x.StreamId)
            .ToDictionary(x => x.Key, x => x.Select(e => e.Sequence).ToArray());
        expected.Count.ShouldBe(streams);

        var parcels = await query.Query<Parcel>().ToListAsync(Cancellation);
        parcels.Count.ShouldBe(streams);

        var wrong = parcels.Where(x => !x.Sequences.SequenceEqual(expected[x.Id])).ToList();
        wrong.ShouldBeEmpty(string.Join("; ", wrong.Take(5).Select(x =>
            $"{x.Id} has {string.Join(",", x.Sequences)} and not {string.Join(",", expected[x.Id])}")));
    }

    /// <summary>The rows of the projections as they are stored, the fence included.</summary>
    protected async Task<Dictionary<string, long>> StoredProgressAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand($"select name, last_seq_id from {ProgressionTable} where name like 'Parcel%'", conn);
        await using var reader = await command.ExecuteReaderAsync(Cancellation);

        var rows = new Dictionary<string, long>();
        while (await reader.ReadAsync(Cancellation)) rows[reader.GetString(0)] = reader.GetInt64(1);
        return rows;
    }

    protected async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(Cancellation);
    }

    protected static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.Add(Timeout);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Not in time: {what}");
            await Task.Delay(100.Milliseconds(), Cancellation);
        }
    }

    protected static string[] RunningShards(IProjectionDaemon daemon)
        => daemon.CurrentAgents().Where(x => x.Status == AgentStatus.Running).Select(x => x.Name.Identity)
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
}
