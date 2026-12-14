using System;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Projections.MultiStreamProjections.GlobalDocument;

// marten#6305: the single global document pattern, after HotelManagement's SalesReport

#region sample_global_document_events

public record FolioSettled(Guid BookingId, decimal TotalCharges);

public record FolioRefunded(Guid BookingId, decimal Amount);

#endregion

#region sample_global_document_projection

public class SalesReport
{
    // The one well-known identity. Every contributing event maps to it
    public const string TheReport = "sales";

    public string Id { get; set; } = TheReport;
    public decimal TotalRevenue { get; set; }
    public int TransactionCount { get; set; }
    public decimal AverageBookingValue { get; set; }
}

public partial class SalesReportProjection: MultiStreamProjection<SalesReport, string>
{
    public SalesReportProjection()
    {
        // One Identity() rule per contributing event type, all naming the same document.
        // A common interface or base type on the events would need just one rule
        Identity<FolioSettled>(_ => SalesReport.TheReport);
        Identity<FolioRefunded>(_ => SalesReport.TheReport);
    }

    public void Apply(FolioSettled e, SalesReport report)
    {
        report.TotalRevenue += e.TotalCharges;
        report.TransactionCount++;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }

    public void Apply(FolioRefunded e, SalesReport report)
    {
        report.TotalRevenue -= e.Amount;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }
}

#endregion

public class global_document_projection: OneOffConfigurationsContext
{
    [Fact]
    public async Task every_contributing_event_lands_on_the_one_document()
    {
        StoreOptions(opts =>
        {
            #region sample_registering_global_document_projection

            // Async: the daemon is the only writer of the one row every contributing event updates
            opts.Projections.Add<SalesReportProjection>(ProjectionLifecycle.Async);

            #endregion
        });

        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(SalesReport));

        theSession.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 300m));
        theSession.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 500m));
        await theSession.SaveChangesAsync();

        var refunded = Guid.NewGuid();
        theSession.Events.StartStream(refunded, new FolioSettled(refunded, 400m));
        theSession.Events.Append(refunded, new FolioRefunded(refunded, 100m));
        await theSession.SaveChangesAsync();

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var session = theStore.QuerySession();

        #region sample_reading_global_document

        var report = await session.LoadAsync<SalesReport>(SalesReport.TheReport);

        #endregion

        report.ShouldNotBeNull();
        report.TransactionCount.ShouldBe(3);
        report.TotalRevenue.ShouldBe(1100m);
        report.AverageBookingValue.ShouldBe(366.67m);

        (await session.Query<SalesReport>().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task conjoined_tenancy_gives_one_document_per_tenant()
    {
        StoreOptions(opts =>
        {
            #region sample_global_document_under_conjoined_tenancy

            opts.Events.TenancyStyle = TenancyStyle.Conjoined;

            // The projected document has to be conjoined too. Each tenant then gets its own "sales" report
            opts.Schema.For<SalesReport>().MultiTenanted();

            opts.Projections.Add<SalesReportProjection>(ProjectionLifecycle.Async);

            #endregion
        });

        await using (var red = theStore.LightweightSession("red"))
        {
            red.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 100m));
            red.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 200m));
            await red.SaveChangesAsync();
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            blue.Events.StartStream(Guid.NewGuid(), new FolioSettled(Guid.NewGuid(), 50m));
            await blue.SaveChangesAsync();
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var redQuery = theStore.QuerySession("red");
        var redReport = await redQuery.LoadAsync<SalesReport>(SalesReport.TheReport);
        redReport.ShouldNotBeNull();
        redReport.TotalRevenue.ShouldBe(300m);
        redReport.TransactionCount.ShouldBe(2);

        await using var blueQuery = theStore.QuerySession("blue");
        var blueReport = await blueQuery.LoadAsync<SalesReport>(SalesReport.TheReport);
        blueReport.ShouldNotBeNull();
        blueReport.TotalRevenue.ShouldBe(50m);
        blueReport.TransactionCount.ShouldBe(1);
    }
}
