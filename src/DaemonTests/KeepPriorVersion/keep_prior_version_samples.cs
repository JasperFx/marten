using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Exceptions;
using Marten.Services;

namespace DaemonTests.KeepPriorVersion;

public record InvoiceSent(decimal Amount, string Customer);

public record InvoicePaid(decimal Amount);

public class InvoiceSummary
{
    public Guid Id { get; set; }
    public decimal Open { get; set; }
    public string Customer { get; set; }
}

#region sample_keep_prior_version

public partial class InvoiceSummaryProjection: SingleStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceSummaryProjection()
    {
        Name = "InvoiceSummary";

        // This release adds Customer to the document, so the documents have to be built again
        Version = 3;

        // Everybody keeps reading version 2 until a later release removes this line
        KeepPriorVersion(2);
    }

    public override InvoiceSummary Evolve(InvoiceSummary snapshot, Guid id, IEvent e)
    {
        snapshot ??= new InvoiceSummary { Id = id };
        switch (e.Data)
        {
            case InvoiceSent sent:
                snapshot.Open += sent.Amount;
                snapshot.Customer = sent.Customer;
                break;
            case InvoicePaid paid:
                snapshot.Open -= paid.Amount;
                break;
        }

        return snapshot;
    }
}

#endregion

#region sample_keep_prior_version_without_number

public partial class InvoiceTotalProjection: SingleStreamProjection<InvoiceSummary, Guid>
{
    public InvoiceTotalProjection()
    {
        Name = "InvoiceTotal";

        // Raise this whenever the documents have to be built again
        Version = 3;

        // Everybody keeps reading the version that is served now, for as long as that takes
        KeepPriorVersion();
    }

    public override InvoiceSummary Evolve(InvoiceSummary snapshot, Guid id, IEvent e)
    {
        snapshot ??= new InvoiceSummary { Id = id };
        if (e.Data is InvoiceSent sent) snapshot.Open += sent.Amount;
        return snapshot;
    }
}

#endregion

public static class KeepPriorVersionSamples
{
    #region sample_reading_the_new_projection_version

    // GET /v1/invoices/{id}: the version that is being served
    public static async Task<InvoiceSummary> GetV1(IDocumentStore store, Guid id)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<InvoiceSummary>(id);
    }

    // GET /v2/invoices/{id}: needs Customer, so it needs the new version
    public static async Task<(int Status, InvoiceSummary Body)> GetV2(IDocumentStore store, Guid id)
    {
        await using var session = store.QuerySession(new SessionOptions
        {
            ProjectionVersions = { ProjectionVersionSelector.New("InvoiceSummary") }
        });

        try
        {
            return (200, await session.LoadAsync<InvoiceSummary>(id));
        }
        catch (ProjectionVersionNotReadyException)
        {
            return (503, null);
        }
    }

    #endregion

    public static async Task<InvoiceSummary> Newest(IDocumentStore store, Guid id)
    {
        #region sample_reading_the_newest_ready_projection_version

        await using var session = store.QuerySession(new SessionOptions
        {
            ProjectionVersions = { ProjectionVersionSelector.NewestReady("InvoiceSummary") }
        });

        #endregion

        return await session.LoadAsync<InvoiceSummary>(id);
    }

    public static async Task<decimal> OpenAmount(IDocumentStore store)
    {
        await using var session = store.QuerySession();

        #region sample_hand_written_sql_for_the_projection_version_of_the_session

        // The table of the version that this session reads
        var table = session.Schema.For<InvoiceSummary>();

        var open = await session.QueryAsync<decimal>(
            $"select coalesce(sum((data ->> 'Open')::numeric), 0) from {table}");

        #endregion

        return open[0];
    }
}
