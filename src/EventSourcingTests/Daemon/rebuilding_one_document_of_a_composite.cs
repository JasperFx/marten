using System;
using System.Linq;
using System.Text.RegularExpressions;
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
using Marten.Metadata;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Daemon;

public record MendedOrderPlaced(int Total);

public record MendedOrderChanged(int Total);

public record MendedOrderCancelled;

public record MendedInvoicePaid(Guid Order, int Amount);

/// <summary>Its revision is the version of its stream, and in the document too.</summary>
public class MendedOrder: IRevisioned
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public int Version { get; set; }
}

public partial class MendedOrderProjection: SingleStreamProjection<MendedOrder, Guid>
{
    public MendedOrderProjection()
    {
        Name = "MendedOrder";
        DeleteEvent<MendedOrderCancelled>();
    }

    public void Apply(MendedOrderPlaced e, MendedOrder order) => order.Total = e.Total;
    public void Apply(MendedOrderChanged e, MendedOrder order) => order.Total = e.Total;
}

/// <summary>Its revision is the sequence of the last event, and in the document too.</summary>
public class MendedInvoice: ILongVersioned
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public int Paid { get; set; }
    public long Version { get; set; }
}

public partial class MendedInvoiceProjection: MultiStreamProjection<MendedInvoice, Guid>
{
    public MendedInvoiceProjection()
    {
        Name = "MendedInvoice";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<MendedOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<MendedOrder, Guid>>(x => x.Identity);
        Identity<MendedInvoicePaid>(x => x.Order);
        DeleteEvent<ProjectionDeleted<MendedOrder, Guid>>();
    }

    public void Apply(Updated<MendedOrder> e, MendedInvoice invoice) => invoice.Total = e.Entity.Total;
    public void Apply(MendedInvoicePaid e, MendedInvoice invoice) => invoice.Paid += e.Amount;
}

/// <summary>Without a revision of its own in the document.</summary>
public class MendedReceipt
{
    public Guid Id { get; set; }
    public int Due { get; set; }
}

public partial class MendedReceiptProjection: MultiStreamProjection<MendedReceipt, Guid>
{
    public MendedReceiptProjection()
    {
        Name = "MendedReceipt";
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<MendedInvoice>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<MendedInvoice, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<MendedInvoice, Guid>>();
    }

    public void Apply(Updated<MendedInvoice> e, MendedReceipt receipt) => receipt.Due = e.Entity.Total - e.Entity.Paid;
}

/// <summary>
/// jasperfx#1573: what <c>CompositeIdentityRebuildCompliance</c> can't see of Marten. A document is deleted and stored
/// again in the batch that all members share, so its row, revision and soft delete have to be what the daemon would have
/// left.
/// </summary>
public class rebuilding_one_document_of_a_composite: OneOffConfigurationsContext
{
    private static readonly TimeSpan Timeout = 60.Seconds();
    private static readonly string[] Tables = ["mt_doc_mendedorder", "mt_doc_mendedinvoice", "mt_doc_mendedreceipt"];

    private readonly Guid theOrder = Guid.NewGuid();
    private readonly Guid theOther = Guid.NewGuid();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private async Task<IProjectionDaemon> startAsync(EventAppendMode mode, bool softDeletes)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
            if (softDeletes)
            {
                opts.Schema.For<MendedOrder>().SoftDeleted();
                opts.Schema.For<MendedInvoice>().SoftDeleted();
                opts.Schema.For<MendedReceipt>().SoftDeleted();
            }

            opts.Projections.CompositeProjectionFor("Mended", composite =>
            {
                composite.Add<MendedOrderProjection>();
                composite.Add<MendedInvoiceProjection>(2);
                composite.Add<MendedReceiptProjection>(3);
            });
        });

        var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        foreach (var order in new[] { theOrder, theOther })
        {
            await appendAsync(order, new MendedOrderPlaced(100), new MendedOrderChanged(110));
            await appendAsync(Guid.NewGuid(), new MendedInvoicePaid(order, 10));
        }

        await caughtUpAsync();
        await appendAsync(theOrder, new MendedOrderChanged(120));
        await appendAsync(Guid.NewGuid(), new MendedInvoicePaid(theOrder, 5));
        await caughtUpAsync();
        return daemon;
    }

    private Task caughtUpAsync() => theStore.WaitForNonStaleProjectionDataAsync(Timeout);

    private async Task appendAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(Cancellation);
    }

    // Every row as it is in the database, deleted or not. jsonb is compared as text, its keys are in a fixed order
    private async Task<string[]> rowsAsync(Guid id, bool softDeletes)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        var rows = new System.Collections.Generic.List<string>();
        foreach (var table in Tables)
        {
            await using var command = conn.CreateCommand();
            var deleted = softDeletes ? "' deleted ' || mt_deleted" : "''";
            command.CommandText =
                $"select data::text || ' revision ' || mt_version || {deleted} from {SchemaName}.{table} where id = '{id}'";
            await using var reader = await command.ExecuteReaderAsync(Cancellation);
            var found = "none";
            while (await reader.ReadAsync(Cancellation))
            {
                found.ShouldBe("none", $"two rows in {table}");
                found = reader.GetString(0);
            }

            rows.Add($"{table}: {found}");
        }

        return rows.ToArray();
    }

    private async Task sqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(Cancellation);
        foreach (var table in Tables)
        {
            await using var command = conn.CreateCommand();
            command.CommandText = sql.Replace("{table}", $"{SchemaName}.{table}").Replace("{id}", $"'{theOrder}'");
            await command.ExecuteNonQueryAsync(Cancellation);
        }
    }

    private async Task<IdentityRebuildResult> rebuildAsync(IProjectionDaemon daemon)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(Timeout);
        return await daemon.RebuildIdentityAsync("MendedOrder", null, theOrder, timeout.Token);
    }

    private const string Wrong =
        "update {table} set data = data || '{\"Total\": 999, \"Paid\": 999, \"Due\": 999, \"Version\": 77777}', mt_version = 77777 where id = {id}";

    private const string Missing = "delete from {table} where id = {id}";

    private const string SoftDeleted = "update {table} set mt_deleted = true, mt_deleted_at = now() where id = {id}";

    private const string Undeleted = "update {table} set mt_deleted = false, mt_deleted_at = null where id = {id}";

    [Theory]
    [InlineData(EventAppendMode.Rich, false, Wrong)]
    [InlineData(EventAppendMode.Rich, false, Missing)]
    [InlineData(EventAppendMode.Rich, true, Wrong)]
    [InlineData(EventAppendMode.Rich, true, SoftDeleted)]
    [InlineData(EventAppendMode.Quick, false, Wrong)]
    [InlineData(EventAppendMode.Quick, false, Missing)]
    [InlineData(EventAppendMode.Quick, true, Wrong)]
    [InlineData(EventAppendMode.Quick, true, SoftDeleted)]
    public async Task the_rows_are_as_the_daemon_left_them(EventAppendMode mode, bool softDeletes, string damage)
    {
        using var daemon = await startAsync(mode, softDeletes);
        var before = await rowsAsync(theOrder, softDeletes);
        var other = await rowsAsync(theOther, softDeletes);
        before.ShouldAllBe(x => !x.EndsWith("none"));

        await sqlAsync(damage);
        (await rowsAsync(theOrder, softDeletes)).ShouldNotBe(before);
        await rebuildAsync(daemon);

        // The receipt has no events of its own, so its revision counts how often it was stored and starts again
        var after = await rowsAsync(theOrder, softDeletes);
        after[..2].ShouldBe(before[..2]);
        withoutRevisions(after).ShouldBe(withoutRevisions(before));
        (await rowsAsync(theOther, softDeletes)).ShouldBe(other);
    }

    [Theory]
    [InlineData(EventAppendMode.Rich, false)]
    [InlineData(EventAppendMode.Rich, true)]
    [InlineData(EventAppendMode.Quick, false)]
    [InlineData(EventAppendMode.Quick, true)]
    public async Task a_deleted_document_is_deleted_the_same_way_and_can_come_back(EventAppendMode mode, bool softDeletes)
    {
        using var daemon = await startAsync(mode, softDeletes);
        await appendAsync(theOrder, new MendedOrderCancelled());
        await caughtUpAsync();
        var deleted = await rowsAsync(theOrder, softDeletes);
        foreach (var row in deleted) row.ShouldEndWith(softDeletes ? "deleted true" : "none");

        if (softDeletes)
        {
            await sqlAsync(Undeleted);
            await rebuildAsync(daemon);
            foreach (var row in await rowsAsync(theOrder, true)) row.ShouldEndWith("deleted true");
        }
        else
        {
            await rebuildAsync(daemon);
            (await rowsAsync(theOrder, false)).ShouldBe(deleted);
        }

        // The same order again: the daemon stores over what the rebuild left, and a rebuild over that
        await appendAsync(theOrder, new MendedOrderPlaced(300));
        await caughtUpAsync();
        var again = await rowsAsync(theOrder, softDeletes);
        if (softDeletes) again.ShouldAllBe(x => x.EndsWith("deleted false"));
        again.ShouldAllBe(x => !x.EndsWith("none"));

        await sqlAsync(Wrong);
        await rebuildAsync(daemon);
        // The daemon goes on with the soft-deleted row that it finds, payments included. The rebuild starts over at the
        // deletion, as everything does without soft deletes, and as the daemon does when all of it is in one page.
        var startedOver = withoutRevisions(again).Select(x => softDeletes
            ? x.Replace("\"Paid\": 15", "\"Paid\": 0").Replace("\"Due\": 285", "\"Due\": 300")
            : x).ToArray();
        startedOver[1].ShouldContain("\"Paid\": 0");
        startedOver[2].ShouldContain("\"Due\": 300");
        withoutRevisions(await rowsAsync(theOrder, softDeletes)).ShouldBe(startedOver);

        // What a rebuild makes of the revisions doesn't stand in the way of the next event
        await appendAsync(theOrder, new MendedOrderChanged(310));
        await caughtUpAsync();
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<MendedOrder>(theOrder, Cancellation)).ShouldNotBeNull().Total.ShouldBe(310);
        (await query.LoadAsync<MendedInvoice>(theOrder, Cancellation)).ShouldNotBeNull().Total.ShouldBe(310);
    }

    private static string[] withoutRevisions(string[] rows)
        => rows.Select(x => Regex.Replace(x, " revision \\d+|, \"Version\": \\d+|\"Version\": \\d+, ", "")).ToArray();

    [Theory]
    [InlineData(EventAppendMode.Rich, false)]
    [InlineData(EventAppendMode.Rich, true)]
    [InlineData(EventAppendMode.Quick, false)]
    [InlineData(EventAppendMode.Quick, true)]
    public async Task events_that_arrive_with_the_rebuild_and_a_revision_check_afterwards(EventAppendMode mode,
        bool softDeletes)
    {
        using var daemon = await startAsync(mode, softDeletes);

        // The events of the order and its invoice are often in the very batch that writes the documents again
        for (var i = 1; i <= 10; i++)
        {
            await sqlAsync(Wrong);
            await appendAsync(theOrder, new MendedOrderChanged(1000 + i));
            await appendAsync(Guid.NewGuid(), new MendedInvoicePaid(theOrder, 1));
            await rebuildAsync(daemon);
        }

        await caughtUpAsync();

        await using (var query = theStore.QuerySession())
        {
            var order = (await query.LoadAsync<MendedOrder>(theOrder, Cancellation)).ShouldNotBeNull();
            (order.Total, order.Version).ShouldBe((1010, 13));
            var invoice = (await query.LoadAsync<MendedInvoice>(theOrder, Cancellation)).ShouldNotBeNull();
            (invoice.Total, invoice.Paid).ShouldBe((1010, 25));
            (await query.LoadAsync<MendedReceipt>(theOrder, Cancellation)).ShouldNotBeNull().Due.ShouldBe(985);
        }

        // The application's own checks go by the revisions that the rebuild wrote, as they do for the other order
        foreach (var id in new[] { theOther, theOrder })
        {
            var order = 0;
            long invoice = 0;
            await using (var query = theStore.QuerySession())
            {
                order = (await query.LoadAsync<MendedOrder>(id, Cancellation)).ShouldNotBeNull().Version;
                invoice = (await query.LoadAsync<MendedInvoice>(id, Cancellation)).ShouldNotBeNull().Version;
            }

            var refused = $"{await isRefusedAsync(new MendedOrder { Id = id }, order - 1)} {await isRefusedAsync(new MendedOrder { Id = id }, order)} {await isRefusedAsync(new MendedInvoice { Id = id }, invoice - 1)} {await isRefusedAsync(new MendedInvoice { Id = id }, invoice)} {await isRefusedAsync(new MendedInvoice { Id = id }, invoice + 1)}";
            TestContext.Current.TestOutputHelper!.WriteLine($"{(id == theOther ? "not rebuilt" : "rebuilt")}: {refused}");
            _refusals.Add(refused);
        }

        _refusals[1].ShouldBe(_refusals[0]);
        _refusals[1].ShouldEndWith("True True False");
    }

    private readonly System.Collections.Generic.List<string> _refusals = new();

    private async Task<bool> isRefusedAsync<T>(T document, long revision) where T : notnull
    {
        await using var session = theStore.LightweightSession();
        session.UpdateRevision(document, revision);
        try
        {
            await session.SaveChangesAsync(Cancellation);
            return false;
        }
        catch (ConcurrencyException)
        {
            return true;
        }
    }
}
