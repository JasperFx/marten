#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;

namespace DaemonTests.Switchover;

public record HaulStarted(string Driver);

public record HaulMoved(string Driver, int Miles);

/// <summary>Count and sum of the sequences: an event that is missing or counted twice changes one of the two.</summary>
public class Haul
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public long Count { get; set; }
    public long Sum { get; set; }
}

public class HaulDriver
{
    public string Id { get; set; } = "";
    public long Count { get; set; }
    public long Sum { get; set; }
}

public partial class HaulProjection: SingleStreamProjection<Haul, Guid>
{
    // Stands for the code that is deployed
    public static volatile string Code = "old";

    public HaulProjection() => Name = "Hauls";

    public Haul Create(IEvent<HaulStarted> e) => new() { Id = e.StreamId, Code = Code };

    public void Apply(IEvent<HaulMoved> e, Haul haul)
    {
        haul.Count++;
        haul.Sum += e.Sequence;
    }
}

public partial class HaulDriverProjection: MultiStreamProjection<HaulDriver, string>
{
    public HaulDriverProjection()
    {
        Name = "HaulDrivers";
        Identity<HaulMoved>(x => x.Driver);
    }

    public void Apply(IEvent<HaulMoved> e, HaulDriver driver)
    {
        driver.Count++;
        driver.Sum += e.Sequence;
    }
}

public enum LoadTenancy
{
    Single,

    /// <summary>Conjoined, and every document table has a partition for each tenant.</summary>
    PartitionedDocuments,

    /// <summary>The same, with events, positions and agents for each tenant.</summary>
    PartitionedEvents
}

/// <summary>The store that every node has, in this process or another.</summary>
public sealed record SwitchoverNode(string Schema, bool Composite, LoadTenancy Tenancy)
{
    /// <summary>False for a node on a Marten before 10.8 too: it doesn't name the generation of the tables it writes to.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Of the single stream projection when it isn't in a composite.</summary>
    public int Shards { get; init; } = 2;

    public Action<StoreOptions>? Configure { get; init; }

    public string Projection => Composite ? "HaulComposite" : "Hauls";
    public string[] Tenants => Tenancy == LoadTenancy.Single ? [StorageConstants.DefaultTenantId] : ["red", "blue", "green"];

    public DocumentStore BuildStore() => DocumentStore.For(Apply);

    public void Apply(StoreOptions opts)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = Schema;
        opts.DisableNpgsqlLogging = true;
        opts.Projections.EnableSwitchover = Enabled;
        opts.Projections.SwitchoverPolling.Idle = 250.Milliseconds();
        opts.Projections.SwitchoverPolling.Active = 100.Milliseconds();
        opts.Projections.SwitchoverPolling.Switching = 50.Milliseconds();
        opts.Projections.SwitchoverPolling.Report = 500.Milliseconds();

        if (Composite)
        {
            opts.Projections.CompositeProjectionFor(Projection, x =>
            {
                x.Add(new HaulProjection());
                x.Add(new HaulDriverProjection(), 2);
            });
        }
        else
        {
            opts.Projections.Add(new HaulProjection(), ProjectionLifecycle.Async, asyncConfiguration: x => x.ShardCount = Shards);
            opts.Projections.Add(new HaulDriverProjection(), ProjectionLifecycle.Async);
        }

        Configure?.Invoke(opts);
        if (Tenancy == LoadTenancy.Single) return;

        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement(Schema);
        if (Tenancy == LoadTenancy.PartitionedEvents)
        {
            opts.Events.UseTenantPartitionedEvents = true;
            opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        }
    }

    public async Task<DocumentStore> CreateDatabaseAsync()
    {
        foreach (var suffix in new[] { "", "_shadow", "_retired" }) await ExecuteAsync($"drop schema if exists {Schema}{suffix} cascade");
        var store = BuildStore();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        if (Tenancy != LoadTenancy.Single) await store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, Tenants);
        return store;
    }

    /// <summary>Waits for the first status that the condition takes.</summary>
    public async Task UntilAsync(IEventStore store, Func<ProjectionSwitchoverStatus?, bool> condition, TimeSpan timeout, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var status = (await store.ProjectionSwitchovers().ReadStatusAsync(Projection, token: token)).SingleOrDefault();
            if (condition(status)) return;
            if (clock.Elapsed > timeout)
            {
                throw new TimeoutException($"Still {status?.State}, not ready because of [{status?.NotReady.Select(x => x.ToString()).Join("; ")}], last attempt [{status?.LastAttempt?.Problems.Select(x => x.ToString()).Join("; ")}]");
            }

            await Task.Delay(50, token);
        }
    }

    public static async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> listAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn) { CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<string>();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list.ToArray();
    }

    /// <summary>
    ///     Counts what the events say in SQL and compares every document with it, in both directions. Waits until the last
    ///     events are processed. What still differs then is lost or was counted twice.
    /// </summary>
    public async Task EveryEventCountsOnceAsync(TimeSpan timeout, bool onlyOfTheSwitchedProjection = false)
    {
        var tenant = Tenancy == LoadTenancy.Single ? $"'{StorageConstants.DefaultTenantId}'" : "tenant_id";
        string differences(string table, string key) =>
            $"with events as (select tenant_id::text as tenant, {key} as id, count(*) as n, sum(seq_id)::bigint as s from {Schema}.mt_events where type = 'haul_moved' group by 1, 2), " +
            $"documents as (select {tenant}::text as tenant, id::text as id, (data ->> 'Count')::bigint as n, (data ->> 'Sum')::bigint as s from {Schema}.{table}) " +
            "select format('%s %s: events %s, sum %s, document %s, sum %s', coalesce(e.tenant, d.tenant), coalesce(e.id, d.id), e.n, e.s, d.n, d.s) " +
            "from events e full join documents d on d.tenant = e.tenant and d.id = e.id where e.n is distinct from d.n or e.s is distinct from d.s limit 20";

        var clock = Stopwatch.StartNew();
        while (true)
        {
            var different = (await listAsync(differences("mt_doc_haul", "stream_id::text")))
                .Concat(onlyOfTheSwitchedProjection && !Composite ? [] : await listAsync(differences("mt_doc_hauldriver", "data ->> 'Driver'"))).ToArray();
            if (different.Length == 0) return;
            if (clock.Elapsed > timeout) throw new Exception($"These documents are not what the events say: {different.Join("; ")}");
            await Task.Delay(100);
        }
    }

    /// <summary>Waits until the live shard of every tenant stored documents with that code.</summary>
    public async Task HasDocumentsOfEveryTenantAsync(string code, TimeSpan timeout)
    {
        var tenant = Tenancy == LoadTenancy.Single ? $"'{StorageConstants.DefaultTenantId}'" : "tenant_id";
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var found = await listAsync($"select distinct {tenant}::text from {Schema}.mt_doc_haul where data ->> 'Code' = '{code}'");
            if (Tenants.All(found.Contains)) return;
            if (clock.Elapsed > timeout) throw new TimeoutException($"Only [{found.Join(", ")}] have documents of the {code} code");
            await Task.Delay(50);
        }
    }

    public Task<string[]> CodesAsync() => listAsync($"select distinct data ->> 'Code' from {Schema}.mt_doc_haul order by 1");
}

/// <summary>Appends events and reads documents until it is stopped, and remembers what nobody should ever see.</summary>
public sealed class SwitchoverTraffic
{
    private readonly SwitchoverNode _node;
    private readonly DocumentStore _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<(string Tenant, Guid Id)> _known = new();
    private readonly List<Task> _tasks = [];
    private long _longest;
    private long _events;
    private long _reads;

    public SwitchoverTraffic(SwitchoverNode node, DocumentStore store)
    {
        _node = node;
        _store = store;
        for (var i = 0; i < 4; i++)
        {
            var number = i;
            _tasks.Add(Task.Run(() => appendAsync(number)));
        }

        for (var i = 0; i < 2; i++) _tasks.Add(Task.Run(readAsync));
    }

    public long Events => Interlocked.Read(ref _events);

    public string Describe() => $"{_events} events and {_reads} reads, the longest read took {TimeSpan.FromTicks(Interlocked.Read(ref _longest)).TotalMilliseconds:N0} ms since the last look";

    public void ForgetLongest() => Interlocked.Exchange(ref _longest, 0);

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_tasks);
    }

    // Each has streams of its own, so no two of them append to the same one
    private async Task appendAsync(int number)
    {
        var random = new Random(number);
        var streams = new List<(string Tenant, Guid Id)>();
        while (!_stop.IsCancellationRequested)
        {
            var count = random.Next(1, 6);
            var moved = Enumerable.Range(0, count).Select(_ => (object)new HaulMoved("driver" + random.Next(10), 1)).ToArray();
            var isNew = streams.Count < 20 || random.Next(20) == 0;
            var stream = isNew ? (_node.Tenants[random.Next(_node.Tenants.Length)], Guid.NewGuid()) : streams[random.Next(streams.Count)];
            await using (var session = _store.LightweightSession(stream.Item1))
            {
                if (isNew) session.Events.StartStream(stream.Item2, moved.Prepend(new HaulStarted("driver" + number)).ToArray());
                else session.Events.Append(stream.Item2, moved);
                await session.SaveChangesAsync();
            }

            if (isNew)
            {
                streams.Add(stream);
                _known.Enqueue(stream);
            }

            Interlocked.Add(ref _events, count);
            await Task.Delay(1);
        }
    }

    // A document may only grow. The empty new table, or the old one after the switch, would show here
    private async Task readAsync()
    {
        var random = new Random();
        var seen = new Dictionary<Guid, long>();
        while (!_stop.IsCancellationRequested)
        {
            var known = _known.ToArray();
            if (known.Length == 0)
            {
                await Task.Delay(5);
                continue;
            }

            var (tenant, id) = known[random.Next(known.Length)];
            await using var session = _store.QuerySession(tenant);
            var started = Stopwatch.GetTimestamp();
            var count = random.Next(2) == 0
                ? (await session.LoadAsync<Haul>(id))?.Count ?? -1
                : (await session.Query<Haul>().Where(x => x.Id == id).ToListAsync()).Select(x => x.Count).DefaultIfEmpty(-1).Single();
            var took = Stopwatch.GetElapsedTime(started).Ticks;
            for (var longest = Interlocked.Read(ref _longest); took > longest; longest = Interlocked.Read(ref _longest))
            {
                Interlocked.CompareExchange(ref _longest, took, longest);
            }

            Interlocked.Increment(ref _reads);
            var before = seen.GetValueOrDefault(id, -1);
            if (count < before) throw new Exception($"Document {id} of {tenant} had {before} events and now has {count}");
            seen[id] = count;
        }
    }
}
