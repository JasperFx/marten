using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Daemon;

public record InvoiceLineBooked(Guid InvoiceId, decimal Amount);

public class InvoiceTotal
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
}

#region sample_rebuild_strategy_by_identity_from_a_slice_index
public partial class InvoiceTotalProjection: MultiStreamProjection<InvoiceTotal, Guid>
{
    public InvoiceTotalProjection()
    {
        // Marten can't turn this around and ask for the events of one invoice...
        Identity<InvoiceLineBooked>(x => x.InvoiceId);

        // ...so record which invoices every event went to, and keep all of it...
        Options.UseSliceIndex(SliceIndexRetention.Full);

        // ...and rebuild this projection one invoice at a time
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
    }

    public void Apply(InvoiceLineBooked e, InvoiceTotal invoice) => invoice.Amount += e.Amount;
}
#endregion

/// <summary>
/// jasperfx#1571. <c>RebuildByIdentityFromSliceIndexCompliance</c> covers the rebuild; this is the example of the docs, on a
/// store with events from before the index.
/// </summary>
public class rebuilding_by_identity_from_a_slice_index: OneOffConfigurationsContext
{
    [Fact]
    public async Task the_first_rebuild_records_the_history_and_the_second_goes_by_identity()
    {
        var invoice = Guid.NewGuid();
        StoreOptions(_ => { });
        await appendAsync(new InvoiceLineBooked(invoice, 10), new InvoiceLineBooked(Guid.NewGuid(), 1));

        // The projection is new, and its events are not
        var token = TestContext.Current.CancellationToken;
        await using var store = SeparateStore(opts =>
            opts.Projections.Add(new InvoiceTotalProjection(), ProjectionLifecycle.Async));
        using var daemon = await store.BuildProjectionDaemonAsync();

        await daemon.RebuildProjectionAsync<InvoiceTotalProjection>(token);
        (await amountAsync(store, invoice)).ShouldBe(10);

        await daemon.RebuildProjectionAsync<InvoiceTotalProjection>(token);
        (await amountAsync(store, invoice)).ShouldBe(10);
        var status = await store.Storage.Database.As<MartenDatabase>()
            .ReadRebuildByIdentityStatusAsync(store.Options.Projections.AllShards().Single().Name, token);
        status.ShouldNotBeNull("the second rebuild went by sequence").Total.ShouldBe(2);
    }

    // The next version of a projection, as a second deployment over the same tables
    private DocumentStore storeOf(uint version)
        => SeparateStore(opts =>
        {
            #region sample_taking_the_slice_index_along
            opts.Projections.Add(new InvoiceTotalProjection { Version = version }, ProjectionLifecycle.Async,
                asyncConfiguration: o =>
                {
                    o.RebuildStrategy = RebuildStrategy.ByIdentity;
                    o.UseSliceIndex(SliceIndexRetention.Full).CarryOverFromPreviousVersion();
                });
            #endregion
        });

    private static async Task<bool> rebuiltByIdentityAsync(DocumentStore store, IProjectionDaemon daemon)
    {
        var token = TestContext.Current.CancellationToken;
        await daemon.RebuildProjectionAsync<InvoiceTotalProjection>(token);
        return await store.Storage.Database.As<MartenDatabase>()
            .ReadRebuildByIdentityStatusAsync(store.Options.Projections.AllShards().Single().Name, token) is
            { State: RebuildByIdentityState.Completed };
    }

    // jasperfx#1571: blue/green, so the old version applies events before, during and after the copy
    [Fact]
    public async Task a_new_version_takes_the_index_along_while_the_old_one_runs()
    {
        var token = TestContext.Current.CancellationToken;
        StoreOptions(_ => { });
        var invoices = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        await using var first = storeOf(1);
        using var running = await first.BuildProjectionDaemonAsync();
        await running.StartAllAsync();
        await appendAsync(invoices.Select(x => (object)new InvoiceLineBooked(x, 1)).ToArray());
        await running.WaitForNonStaleData(30.Seconds());

        await using var second = storeOf(2);
        using var daemon = await second.BuildProjectionDaemonAsync();
        var appending = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                await appendAsync(invoices.Select(x => (object)new InvoiceLineBooked(x, 1)).ToArray());
            }
        }, token);

        (await rebuiltByIdentityAsync(second, daemon)).ShouldBeTrue("the rebuild went by sequence");
        await appending;
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());
        await running.WaitForNonStaleData(30.Seconds());

        foreach (var invoice in invoices)
        {
            (await amountAsync(first, invoice)).ShouldBe(21);
            (await amountAsync(second, invoice)).ShouldBe(21);
        }

        // Every event has its row in both, and the next rebuild reads version 2's own
        await using var conn = second.Storage.Database.CreateConnection();
        await conn.OpenAsync(token);
        await using var command = conn.CreateCommand();
        command.CommandText =
            $"select (select count(*) from {SchemaName}.{SliceIndexTable.NameFor("InvoiceTotal", 1)}), (select count(*) from {SchemaName}.{SliceIndexTable.NameFor("InvoiceTotal", 2)})";
        await using var reader = await command.ExecuteReaderAsync(token);
        (await reader.ReadAsync(token)).ShouldBeTrue();
        (reader.GetInt64(0), reader.GetInt64(1)).ShouldBe((420, 420));
    }

    // Somebody has cleaned up already
    [Fact]
    public async Task an_index_whose_table_is_gone_stays_behind()
    {
        var token = TestContext.Current.CancellationToken;
        var invoice = Guid.NewGuid();
        StoreOptions(_ => { });
        await appendAsync(new InvoiceLineBooked(invoice, 10));

        await using (var first = storeOf(1))
        {
            using var running = await first.BuildProjectionDaemonAsync();
            await running.StartAllAsync();
            await running.WaitForNonStaleData(30.Seconds());
            await running.StopAllAsync();
        }

        await using var second = storeOf(2);
        await using (var conn = second.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync(token);
            await using var drop = conn.CreateCommand();
            drop.CommandText = $"drop table {SchemaName}.{SliceIndexTable.NameFor("InvoiceTotal", 1)}";
            await drop.ExecuteNonQueryAsync(token);
        }

        using var daemon = await second.BuildProjectionDaemonAsync();
        (await rebuiltByIdentityAsync(second, daemon)).ShouldBeFalse();
        (await amountAsync(second, invoice)).ShouldBe(10);

        // That one wrote the index
        (await rebuiltByIdentityAsync(second, daemon)).ShouldBeTrue();
        (await amountAsync(second, invoice)).ShouldBe(10);
    }

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        foreach (var e in events) session.Events.StartStream(Guid.NewGuid(), e);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<decimal?> amountAsync(IDocumentStore store, Guid invoice)
    {
        await using var session = store.QuerySession();
        return (await session.LoadAsync<InvoiceTotal>(invoice, TestContext.Current.CancellationToken))?.Amount;
    }
}
