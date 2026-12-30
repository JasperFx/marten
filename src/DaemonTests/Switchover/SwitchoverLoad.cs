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

/// <summary>The same count for a composite with many members. T only makes each of them a document type of its own.</summary>
public class HaulPart<T>
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public long Count { get; set; }
    public long Sum { get; set; }
}

public class HaulPartProjection<T>: SingleStreamProjection<HaulPart<T>, Guid>
{
    public HaulPartProjection(int number)
    {
        Name = "HaulPart" + number;
        IncludeType<HaulStarted>();
        IncludeType<HaulMoved>();
    }

    public override HaulPart<T>? Evolve(HaulPart<T>? snapshot, Guid id, IEvent e)
    {
        snapshot ??= new HaulPart<T> { Id = id, Code = HaulProjection.Code };
        if (e.Data is not HaulMoved) return snapshot;

        snapshot.Count++;
        snapshot.Sum += e.Sequence;
        return snapshot;
    }
}

public static class HaulParts
{
    private static readonly Action<StoreOptions, CompositeProjection, int, int>[] _all =
    [
        add<byte>, add<sbyte>, add<short>, add<ushort>, add<int>, add<uint>, add<long>, add<ulong>, add<float>, add<double>,
        add<decimal>, add<char>, add<bool>, add<Guid>, add<DateTime>, add<DateTimeOffset>, add<DateOnly>, add<TimeOnly>, add<TimeSpan>, add<string>
    ];

    public static void AddTo(StoreOptions opts, CompositeProjection composite, int count, int stages)
    {
        for (var i = 0; i < count; i++) _all[i](opts, composite, i + 1, 1 + i % stages);
    }

    private static void add<T>(StoreOptions opts, CompositeProjection composite, int number, int stage)
    {
        opts.Schema.For<HaulPart<T>>().DocumentAlias("haulpart" + number);
        composite.Add(new HaulPartProjection<T>(number), stage);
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

    /// <summary>The single stream projection is rebuilt one stream at a time, so its copy is built that way too.</summary>
    public bool ByIdentity { get; init; }

    /// <summary>More members of the composite, each with a table of its own.</summary>
    public int Parts { get; init; }

    /// <summary>The stages that these members are spread over.</summary>
    public int Stages { get; init; } = 1;

    public int TenantCount { get; init; } = 3;

    public Action<StoreOptions>? Configure { get; init; }

    public string Projection => Composite ? "HaulComposite" : "Hauls";
    public string[] Tenants => Tenancy == LoadTenancy.Single ? [StorageConstants.DefaultTenantId]
        : [.. new[] { "red", "blue", "green" }.Concat(Enumerable.Range(4, 1000).Select(x => "tenant" + x)).Take(TenantCount)];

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
                HaulParts.AddTo(opts, x, Parts, Stages);
            });
        }
        else
        {
            opts.Projections.Add(new HaulProjection(), ProjectionLifecycle.Async, asyncConfiguration: x =>
            {
                x.ShardCount = Shards;
                if (!ByIdentity) return;

                x.RebuildStrategy = RebuildStrategy.ByIdentity;
                x.RebuildByIdentityPageSize = 5;
            });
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

    /// <summary>Appends streams before anything runs. Half of them belong to the first tenant.</summary>
    public async Task AddStreamsAsync(DocumentStore store, int count, CancellationToken token)
    {
        var tenants = Tenants;
        for (var i = 0; i < tenants.Length; i++)
        {
            var left = tenants.Length == 1 ? count : i == 0 ? count / 2 : count / 2 / (tenants.Length - 1);
            for (; left > 0; left -= 5000)
            {
                var streams = Enumerable.Range(0, Math.Min(left, 5000)).Select(x => StreamAction.Start(store.Events, Guid.NewGuid(),
                    new HaulStarted("earlier"), new HaulMoved("earlier" + x % 100, 1), new HaulMoved("earlier" + x % 100, 1))).ToArray();
                if (Tenancy == LoadTenancy.Single) await store.BulkInsertEventsAsync(streams, cancellation: token);
                else await store.BulkInsertEventsAsync(tenants[i], streams, cancellation: token);
            }
        }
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
                .Concat(onlyOfTheSwitchedProjection && !Composite ? [] : await listAsync(differences("mt_doc_hauldriver", "data ->> 'Driver'"))).ToList();
            for (var i = 1; i <= Parts; i++) different.AddRange(await listAsync(differences("mt_doc_haulpart" + i, "stream_id::text")));
            if (different.Count == 0) return;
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

    /// <summary>The generation of the live tables, and where the tables are that aren't live.</summary>
    public async Task<string> PlaceAsync() => (await listAsync(
        $"select format('generation %s, in shadow %s, in retired %s', (select max(generation) from {Schema}.mt_projection_generations), to_regclass('{Schema}_shadow.mt_doc_haul') is not null, to_regclass('{Schema}_retired.mt_doc_haul') is not null)")).Single();

    /// <summary>Of all tenants together, as the sum of their positions.</summary>
    public async Task<string> LastEventAsync() => (await listAsync(Tenancy == LoadTenancy.PartitionedEvents
        ? $"select coalesce(sum(last), 0)::text from (select max(seq_id) as last from {Schema}.mt_events group by tenant_id) x"
        : $"select coalesce(max(seq_id), 0)::text from {Schema}.mt_events")).Single();

    public Task<string[]> CodesAsync() => listAsync($"select distinct data ->> 'Code' from {Schema}.mt_doc_haul order by 1");
}

/// <summary>Appends events and reads documents until it is stopped, and remembers what nobody should ever see.</summary>
public sealed class SwitchoverTraffic
{
    private readonly SwitchoverNode _node;
    private readonly DocumentStore _store;
    private readonly int _eventsPerSecond;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<(string Tenant, Guid Id)> _known = new();
    private readonly List<Task> _tasks = [];
    private const int Writers = 4;
    private long _longest;
    private long _longestAppend;
    private long _events;
    private long _reads;

    /// <param name="eventsPerSecond">About that many, or 0 for as many as possible.</param>
    public SwitchoverTraffic(SwitchoverNode node, DocumentStore store, int eventsPerSecond = 0)
    {
        _eventsPerSecond = eventsPerSecond;
        _node = node;
        _store = store;
        for (var i = 0; i < Writers; i++)
        {
            var number = i;
            _tasks.Add(Task.Run(() => appendAsync(number)));
        }

        for (var i = 0; i < 2; i++) _tasks.Add(Task.Run(readAsync));
    }

    public long Events => Interlocked.Read(ref _events);

    public string Describe() => $"{_events} events and {_reads} reads, the longest read took {TimeSpan.FromTicks(Interlocked.Read(ref _longest)).TotalMilliseconds:N0} ms and the longest append {TimeSpan.FromTicks(Interlocked.Read(ref _longestAppend)).TotalMilliseconds:N0} ms since the last look";

    public void ForgetLongest()
    {
        Interlocked.Exchange(ref _longest, 0);
        Interlocked.Exchange(ref _longestAppend, 0);
    }

    private static void remember(ref long longest, long started)
    {
        var took = Stopwatch.GetElapsedTime(started).Ticks;
        for (var before = Interlocked.Read(ref longest); took > before; before = Interlocked.Read(ref longest))
        {
            Interlocked.CompareExchange(ref longest, took, before);
        }
    }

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
            var started = Stopwatch.GetTimestamp();
            await using (var session = _store.LightweightSession(stream.Item1))
            {
                if (isNew) session.Events.StartStream(stream.Item2, moved.Prepend(new HaulStarted("driver" + number)).ToArray());
                else session.Events.Append(stream.Item2, moved);
                await session.SaveChangesAsync();
            }

            remember(ref _longestAppend, started);
            if (isNew)
            {
                streams.Add(stream);
                _known.Enqueue(stream);
            }

            Interlocked.Add(ref _events, count);
            await Task.Delay(_eventsPerSecond == 0 ? 1 : count * Writers * 1000 / _eventsPerSecond);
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
            remember(ref _longest, started);
            Interlocked.Increment(ref _reads);
            var before = seen.GetValueOrDefault(id, -1);
            if (count < before) throw new Exception($"Document {id} of {tenant} had {before} events and now has {count}");
            seen[id] = count;
        }
    }
}
