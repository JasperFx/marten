using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: a composite of four stages and twelve members, with events and documents partitioned by tenant, goes
///     through three versions while events come in and readers read.
/// </summary>
/// <remarks>
///     Set the environment variable <c>marten_two_versions_scale</c> to "tenants,orders" for more than the few of each
///     that show the behavior, and <c>marten_two_versions_report</c> to a file for the measurements.
/// </remarks>
public class a_large_composite_through_three_bumps: KeepPriorVersionContext
{
    private readonly ITestOutputHelper _output;
    private readonly ConcurrentQueue<string> _incomplete = new();
    private readonly Random _random = new(6420);
    private readonly List<(string Tenant, Guid Order)> _orders = [];
    private string[] _tenants = [];
    private int _reads;

    public a_large_composite_through_three_bumps(ITestOutputHelper output) => _output = output;

    private const string Name = "Shop";
    private static readonly ProjectionVersionSelector New = ProjectionVersionSelector.New(Name);

    private static void configure(StoreOptions opts, uint version, bool keep)
    {
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Events.UseTenantPartitionedEvents = true;
        opts.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Policies.PartitionMultiTenantedDocumentsUsingMartenManagement("tenants");
        opts.DisableNpgsqlLogging = true;

        opts.Schema.For<ShopCustomerDetail>().Index(x => x.Orders, c => c.Name = $"idx_shop_customer_{version}_orders");
        if (version >= 3)
        {
            // Bump 2: a field and an index that the table of version 2 does not have
            opts.Schema.For<ShopCustomerDetail>().Duplicate(x => x.Label, configure: c => c.Name = $"idx_shop_customer_{version}_label");
        }

        opts.Projections.CompositeProjectionFor(Name, p =>
        {
            p.Version = version;

            p.Add(new ShopOrderProjection(version));
            p.Add(new ShopPaymentProjection(version));
            p.Add(new ShopShipmentProjection(version));

            p.Add(new ShopOrderDetailProjection(version), 2);
            p.Add(new ShopCustomerProjection(version), 2);
            p.Add(new ShopProductProjection(version), 2);

            p.Add(new ShopCustomerDetailProjection(version), 3);
            p.Add(new ShopProductDetailProjection(version), 3);
            p.Add(new ShopCarrierProjection(version), 3);

            p.Add(new ShopTotalProjection(version), 4);
            p.Add(new ShopSearchProjection(version), 4);

            // Bump 3: one member less, and another one more
            if (version < 4) p.Add(new ShopLedgerProjection(version), 4);
            else p.Add(new ShopRegionProjection(version), 3);

            if (!keep) return;

            p.KeepPriorVersion(version - 1, prior =>
            {
                if (version != 4) return;
                prior.Without<ShopRegionProjection>();
                prior.Add(new ShopLedgerProjection(version), 4);
            });
        });
    }

    private static readonly Type[] TheDocuments =
    [
        typeof(ShopOrder), typeof(ShopPayment), typeof(ShopShipment), typeof(ShopOrderDetail), typeof(ShopCustomer),
        typeof(ShopProduct), typeof(ShopCustomerDetail), typeof(ShopProductDetail), typeof(ShopCarrier),
        typeof(ShopTotal), typeof(ShopSearch), typeof(ShopLedger), typeof(ShopRegion)
    ];

    private async Task append(int orders)
    {
        foreach (var batch in Enumerable.Range(0, orders).Chunk(200))
        {
            foreach (var group in batch.GroupBy(_ => _tenants[_random.Next(_tenants.Length)]))
            {
                await using var session = theStore.LightweightSession(group.Key);
                foreach (var _ in group)
                {
                    var order = Guid.NewGuid();
                    lock (_orders) _orders.Add((group.Key, order));
                    session.Events.StartStream(order,
                        new ShopPlaced("customer " + _random.Next(20), "product " + _random.Next(10), _random.Next(1, 100)));
                    session.Events.StartStream(Guid.NewGuid(), new ShopPaid(order, _random.Next(1, 100)));
                }

                await session.SaveChangesAsync();
            }

            // Something happens to earlier orders too, in the same and in other tenants
            foreach (var group in Enumerable.Range(0, batch.Length).Select(_ => _orders[_random.Next(_orders.Count)])
                         .Distinct().GroupBy(x => x.Tenant))
            {
                await using var session = theStore.LightweightSession(group.Key);
                foreach (var (_, order) in group)
                {
                    session.Events.Append(order, _random.Next(2) == 0
                        ? new ShopChanged(_random.Next(1, 100))
                        : new ShopShipped("carrier " + _random.Next(3)));
                }

                await session.SaveChangesAsync();
            }
        }
    }

    // A composite commits all of its members at once. So at any moment the stages agree with each other, and nothing that
    // was there before the new version was deployed is missing.
    private async Task readAsync(DocumentStore store, IReadOnlyDictionary<string, int> before, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            foreach (var tenant in _tenants)
            {
                await using var session = store.LightweightSession(new SessionOptions
                {
                    TenantId = tenant, IsolationLevel = System.Data.IsolationLevel.RepeatableRead
                });
                await session.BeginTransactionAsync(default);

                var orders = await session.Query<ShopOrder>().CountAsync();
                var details = await session.Query<ShopOrderDetail>().CountAsync();
                var searches = await session.Query<ShopSearch>().CountAsync();
                var customers = (await session.Query<ShopCustomerDetail>().ToListAsync()).Sum(x => x.Orders);
                var total = (await session.LoadAsync<ShopTotal>("all"))?.Orders.Values.Sum() ?? 0;

                if (orders < before[tenant] || details != orders || searches != orders || customers != orders || total != orders)
                {
                    _incomplete.Enqueue($"{tenant}: {before[tenant]} before, {orders} orders, {details} details, {searches} searches, {customers} by customer, {total} in total");
                }

                Interlocked.Increment(ref _reads);
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, int>> countAsync()
    {
        var counts = new Dictionary<string, int>();
        foreach (var tenant in _tenants)
        {
            await using var session = theStore.QuerySession(tenant);
            counts[tenant] = await session.Query<ShopOrder>().CountAsync();
        }

        return counts;
    }

    private async Task<bool> isUpToDate(uint version)
    {
        var behind = await List($"""
            with latest as (select tenant_id, max(seq_id) as seq from {SchemaName}.mt_events group by tenant_id)
            select tenant_id from latest left join {SchemaName}.mt_event_progression as p
              on p.name = '{Name}{(version == 1 ? "" : ":V" + version)}:All:' || tenant_id
            where coalesce(p.last_seq_id, 0) < seq
            """);
        return behind.Length == 0;
    }

    private async Task until(uint[] versions, IProjectionDaemon daemon)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var done = true;
            foreach (var version in versions) done = done && await isUpToDate(version);
            if (done) return;

            daemon.CurrentAgents().Where(x => x.Status == AgentStatus.Paused).Select(x => x.Name.Identity).ShouldBeEmpty();
            if (clock.Elapsed > 10.Minutes()) throw new TimeoutException(string.Join(", ", await Progress()));
            await Task.Delay(100.Milliseconds());
        }
    }

    private Task<string[]> Progress() =>
        List($"select name || '=' || last_seq_id from {SchemaName}.mt_event_progression order by 1");

    private Task<string[]> tablesOf(uint version) => List(
        $"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename ~ '^mt_doc_shop[a-z]*{(version == 1 ? "" : "_" + version)}$' order by 1");

    // Every row of the version that was built next to another one, against what a rebuild makes of the same events
    private async Task compareWithACleanRebuild(uint version)
    {
        var tables = await tablesOf(version);
        tables.Length.ShouldBe(12);

        foreach (var table in tables)
        {
            await List($"create table {SchemaName}.built_{table} as select tenant_id, id::text, data from {SchemaName}.{table}");
        }

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(Name, 10.Minutes(), CancellationToken.None);
        }

        var rows = 0;
        foreach (var table in tables)
        {
            var count = int.Parse((await List($"select count(*) from {SchemaName}.{table}")).Single());
            count.ShouldBeGreaterThan(0, table);
            rows += count;

            (await List($"""
                select 'only built: ' || x from (select tenant_id, id, data from {SchemaName}.built_{table} except select tenant_id, id::text, data from {SchemaName}.{table}) as x
                union all
                select 'only rebuilt: ' || x from (select tenant_id, id::text, data from {SchemaName}.{table} except select tenant_id, id, data from {SchemaName}.built_{table}) as x
                limit 5
                """)).ShouldBeEmpty(table);
            await List($"drop table {SchemaName}.built_{table}");
        }

        // The prior version performed the side effects during the rebuild, and hands them over again
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await Until(theStore, Name, version, ProjectionRolloutState.Promoted);
            await daemon.StopAllAsync();
        }

        report($"version {version}: {rows} rows in {tables.Length} tables are the same as after a clean rebuild");
    }

    private void report(string line)
    {
        _output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("marten_two_versions_report") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }

    private async Task<long> appendAndWatch(int orders)
    {
        var most = 0L;
        var writing = append(orders);
        while (!writing.IsCompleted)
        {
            most = Math.Max(most, await connectionsAsync());
            await Task.Delay(50.Milliseconds());
        }

        await writing;
        return most;
    }

    private async Task<long> connectionsAsync() => (long)(await Scalar(
        "select count(*) from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid()"))!;

    private async Task<(long Memory, long Connections)> measure()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return (GC.GetTotalMemory(true), await connectionsAsync());
    }

    [Fact]
    public async Task run_through_them()
    {
        var scale = (Environment.GetEnvironmentVariable("marten_two_versions_scale") ?? "4,300").Split(',');
        _tenants = Enumerable.Range(1, int.Parse(scale[0])).Select(x => "t" + x).ToArray();
        var orders = int.Parse(scale[1]);

        StoreOptions(opts => configure(opts, 1, false));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, _tenants);
        await append(orders);

        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await until([1], daemon);
            var most = await appendAndWatch(orders / 2);
            await until([1], daemon);
            var (memory, connections) = await measure();
            report($"{_tenants.Length} tenants, {orders} orders. Version 1 alone: {daemon.CurrentAgents().Count} agents, {memory / 1024 / 1024} MB, {connections} connections, {most} at most");
            await daemon.StopAllAsync();
        }

        for (uint version = 2; version <= 4; version++)
        {
            var number = version;
            // The connections of the release before this one don't count
            await theStore.DisposeAsync();
            NextRelease(opts => configure(opts, number, true));
            var before = await countAsync();
            var store = theStore;

            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() => readAsync(store, before, stop.Token))).ToArray();

            using (var daemon = await theStore.BuildProjectionDaemonAsync())
            {
                var clock = Stopwatch.StartNew();
                await daemon.StartAllAsync();

                // The version that is served goes on while the other one is built
                var most = await appendAndWatch(orders / 2);
                await until([version, version - 1], daemon);
                var upToDate = clock.Elapsed;

                // For every tenant, and all members of the composite at once. The next release has to wait for it.
                await Until(theStore, Name, version, ProjectionRolloutState.Promoted);
                var promoted = clock.Elapsed;

                await stop.CancelAsync();
                await Task.WhenAll(readers);

                var (memory, connections) = await measure();
                report($"version {version} next to {version - 1}: up to date in {upToDate.TotalSeconds:0.0} s, side effects handed over after {promoted.TotalSeconds:0.0} s. {daemon.CurrentAgents().Count} agents, {memory / 1024 / 1024} MB, {connections} connections, {most} at most");
                await daemon.StopAllAsync();
            }

            report($"{_reads} times a reader compared the stages of the version that is served, {_incomplete.Count} incomplete");
            _incomplete.ShouldBeEmpty();
            _reads.ShouldBeGreaterThan(0);

            await compareWithACleanRebuild(version);

            // And the rebuild did not touch the version that is served
            (await countAsync()).Values.Sum().ShouldBe(_orders.Count);

            // The one before that is of no use any more
            if (version == 2) continue;

            using (var daemon = await theStore.BuildProjectionDaemonAsync())
            {
                await daemon.CatchUpAsync(CancellationToken.None);
            }

            var cleanup = ProjectionVersionCleanup.For(theStore, TimeSpan.Zero)!;
            var done = await cleanup.ExecuteAsync(await cleanup.PlanAsync(Name, version - 2));
            done.ShouldHaveSingleItem().Problem.ShouldBeNull();
            (await tablesOf(version - 2)).ShouldBeEmpty();
        }

        // Bump 2 is about the new table only
        (await IndexesOf("mt_doc_shopcustomerdetail_4")).ShouldContain("idx_shop_customer_4_label");
        (await tablesOf(3)).ShouldContain("mt_doc_shopledger_3");
        (await tablesOf(4)).ShouldNotContain("mt_doc_shopledger_4");
        (await tablesOf(4)).ShouldContain("mt_doc_shopregion_4");
        TheDocuments.Length.ShouldBe(13);
    }
}

public record ShopPlaced(string Customer, string Product, int Amount);
public record ShopChanged(int Amount);
public record ShopShipped(string Carrier);
public record ShopPaid(Guid Order, int Amount);

/// <summary>
///     What several projections have in common, and what bump 1 changes
/// </summary>
public static class ShopRules
{
    public static int Points(int amount, uint version) => version == 1 ? amount : amount * 10 + 1;
}

public class ShopOrder { public Guid Id { get; set; } public string Customer { get; set; } public string Product { get; set; } public int Amount { get; set; } public int Points { get; set; } }
public class ShopPayment { public Guid Id { get; set; } public Guid Order { get; set; } public int Amount { get; set; } public int Points { get; set; } }
public class ShopShipment { public Guid Id { get; set; } public string Carrier { get; set; } }
public class ShopOrderDetail { public Guid Id { get; set; } public string Customer { get; set; } public string Product { get; set; } public int Points { get; set; } public int Paid { get; set; } public string Carrier { get; set; } }
public class ShopCustomer { public string Id { get; set; } public Dictionary<Guid, int> Points { get; set; } = new(); }
public class ShopProduct { public string Id { get; set; } public Dictionary<Guid, int> Amounts { get; set; } = new(); }
public class ShopCustomerDetail { public string Id { get; set; } public Dictionary<Guid, int> Points { get; set; } = new(); public int Orders { get; set; } public string Label { get; set; } }
public class ShopProductDetail { public string Id { get; set; } public Dictionary<Guid, int> Paid { get; set; } = new(); }
public class ShopCarrier { public string Id { get; set; } public HashSet<Guid> Orders { get; set; } = []; public int Count { get; set; } }
public class ShopTotal { public string Id { get; set; } public Dictionary<string, int> Orders { get; set; } = new(); }
public class ShopSearch { public Guid Id { get; set; } public string Text { get; set; } }
public class ShopLedger { public string Id { get; set; } public Dictionary<string, int> Points { get; set; } = new(); }
public class ShopRegion { public string Id { get; set; } public Dictionary<Guid, int> Points { get; set; } = new(); }

public partial class ShopOrderProjection(uint version): SingleStreamProjection<ShopOrder, Guid>
{
    public override ShopOrder Evolve(ShopOrder snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case ShopPlaced placed:
                snapshot = new ShopOrder { Id = id, Customer = placed.Customer, Product = placed.Product, Amount = placed.Amount };
                break;
            case ShopChanged changed when snapshot != null:
                snapshot.Amount = changed.Amount;
                break;
        }

        if (snapshot != null) snapshot.Points = ShopRules.Points(snapshot.Amount, version);
        return snapshot;
    }

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<ShopOrder> slice) => ValueTask.CompletedTask;
}

public partial class ShopPaymentProjection(uint version): SingleStreamProjection<ShopPayment, Guid>
{
    public override ShopPayment Evolve(ShopPayment snapshot, Guid id, IEvent e) => e.Data is ShopPaid paid
        ? new ShopPayment { Id = id, Order = paid.Order, Amount = paid.Amount, Points = ShopRules.Points(paid.Amount, version) }
        : snapshot;
}

public partial class ShopShipmentProjection(uint version): SingleStreamProjection<ShopShipment, Guid>
{
    public uint Of { get; } = version;

    public override ShopShipment Evolve(ShopShipment snapshot, Guid id, IEvent e) =>
        e.Data is ShopShipped shipped ? new ShopShipment { Id = id, Carrier = shipped.Carrier } : snapshot;
}

public partial class ShopOrderDetailProjection: MultiStreamProjection<ShopOrderDetail, Guid>
{
    public ShopOrderDetailProjection(uint version)
    {
        Identity<Updated<ShopOrder>>(x => x.Entity.Id);
        Identity<Updated<ShopPayment>>(x => x.Entity.Order);
        Identity<Updated<ShopShipment>>(x => x.Entity.Id);
    }

    public override ShopOrderDetail Evolve(ShopOrderDetail snapshot, Guid id, IEvent e)
    {
        snapshot ??= new ShopOrderDetail { Id = id };
        switch (e.Data)
        {
            case Updated<ShopOrder> order:
                (snapshot.Customer, snapshot.Product, snapshot.Points) = (order.Entity.Customer, order.Entity.Product, order.Entity.Points);
                break;
            case Updated<ShopPayment> payment:
                snapshot.Paid = payment.Entity.Amount;
                break;
            case Updated<ShopShipment> shipment:
                snapshot.Carrier = shipment.Entity.Carrier;
                break;
        }

        return snapshot;
    }
}

public partial class ShopCustomerProjection: MultiStreamProjection<ShopCustomer, string>
{
    public ShopCustomerProjection(uint version) => Identity<Updated<ShopOrder>>(x => x.Entity.Customer);

    public override (ShopCustomer, ActionType) DetermineAction(ShopCustomer snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new ShopCustomer { Id = identity };
        foreach (var order in events.AllReferenced<ShopOrder>()) snapshot.Points[order.Id] = order.Points;
        return (snapshot, ActionType.Store);
    }
}

public partial class ShopProductProjection: MultiStreamProjection<ShopProduct, string>
{
    public ShopProductProjection(uint version) => Identity<Updated<ShopOrder>>(x => x.Entity.Product);

    public override ShopProduct Evolve(ShopProduct snapshot, string id, IEvent e)
    {
        snapshot ??= new ShopProduct { Id = id };
        if (e.Data is Updated<ShopOrder> order) snapshot.Amounts[order.Entity.Id] = order.Entity.Amount;
        return snapshot;
    }
}

public partial class ShopCustomerDetailProjection: MultiStreamProjection<ShopCustomerDetail, string>
{
    private readonly uint _version;

    public ShopCustomerDetailProjection(uint version)
    {
        _version = version;
        Identity<Updated<ShopOrderDetail>>(x => x.Entity.Customer);
    }

    public override (ShopCustomerDetail, ActionType) DetermineAction(ShopCustomerDetail snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new ShopCustomerDetail { Id = identity };
        foreach (var detail in events.AllReferenced<ShopOrderDetail>()) snapshot.Points[detail.Id] = detail.Points;
        snapshot.Orders = snapshot.Points.Count;
        if (_version >= 3) snapshot.Label = snapshot.Orders > 5 ? "regular" : "new";
        return (snapshot, ActionType.Store);
    }
}

public partial class ShopProductDetailProjection: MultiStreamProjection<ShopProductDetail, string>
{
    public ShopProductDetailProjection(uint version) => Identity<Updated<ShopOrderDetail>>(x => x.Entity.Product);

    public override ShopProductDetail Evolve(ShopProductDetail snapshot, string id, IEvent e)
    {
        snapshot ??= new ShopProductDetail { Id = id };
        if (e.Data is Updated<ShopOrderDetail> detail) snapshot.Paid[detail.Entity.Id] = detail.Entity.Paid;
        return snapshot;
    }
}

public partial class ShopCarrierProjection: MultiStreamProjection<ShopCarrier, string>
{
    public ShopCarrierProjection(uint version) => Identity<ShopShipped>(x => x.Carrier);

    public override ShopCarrier Evolve(ShopCarrier snapshot, string id, IEvent e)
    {
        snapshot ??= new ShopCarrier { Id = id };
        snapshot.Count++;
        return snapshot;
    }
}

public partial class ShopTotalProjection: MultiStreamProjection<ShopTotal, string>
{
    public ShopTotalProjection(uint version) => Identity<Updated<ShopCustomerDetail>>(_ => "all");

    public override (ShopTotal, ActionType) DetermineAction(ShopTotal snapshot, string identity, IReadOnlyList<IEvent> events)
    {
        snapshot ??= new ShopTotal { Id = identity };
        foreach (var customer in events.AllReferenced<ShopCustomerDetail>()) snapshot.Orders[customer.Id] = customer.Orders;
        return (snapshot, ActionType.Store);
    }
}

public partial class ShopSearchProjection: MultiStreamProjection<ShopSearch, Guid>
{
    public ShopSearchProjection(uint version) => Identity<Updated<ShopOrderDetail>>(x => x.Entity.Id);

    public override ShopSearch Evolve(ShopSearch snapshot, Guid id, IEvent e) => e.Data is Updated<ShopOrderDetail> detail
        ? new ShopSearch { Id = id, Text = $"{detail.Entity.Customer} {detail.Entity.Product} {detail.Entity.Carrier} {detail.Entity.Points}" }
        : snapshot;
}

public partial class ShopLedgerProjection: MultiStreamProjection<ShopLedger, string>
{
    public ShopLedgerProjection(uint version) => Identity<Updated<ShopCustomerDetail>>(x => "ledger " + x.Entity.Id.Length);

    public override ShopLedger Evolve(ShopLedger snapshot, string id, IEvent e)
    {
        snapshot ??= new ShopLedger { Id = id };
        if (e.Data is Updated<ShopCustomerDetail> customer) snapshot.Points[customer.Entity.Id] = customer.Entity.Points.Values.Sum();
        return snapshot;
    }
}

public partial class ShopRegionProjection: MultiStreamProjection<ShopRegion, string>
{
    public ShopRegionProjection(uint version) => Identity<Updated<ShopOrderDetail>>(x => "region " + x.Entity.Id.ToString()[0]);

    public override ShopRegion Evolve(ShopRegion snapshot, string id, IEvent e)
    {
        snapshot ??= new ShopRegion { Id = id };
        if (e.Data is Updated<ShopOrderDetail> detail) snapshot.Points[detail.Entity.Id] = detail.Entity.Points;
        return snapshot;
    }
}
