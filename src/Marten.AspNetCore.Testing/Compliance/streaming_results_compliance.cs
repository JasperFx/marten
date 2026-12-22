using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using Marten.Testing.Harness;
using Microsoft.AspNetCore.Http;

namespace Marten.AspNetCore.Testing.Compliance;

/// <summary>
/// Marten's side of the shared ASP.NET Core streaming results suite (jasperfx#1475).
/// </summary>
public class MartenStreamingResultsFixture: StreamingResultsComplianceFixture<IQuerySession>
{
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static DocumentStore? _store;

    private DocumentStore Store => _store ?? throw new InvalidOperationException("Not initialized");

    public override async ValueTask InitializeAsync()
    {
        if (_store != null) return;

        await Lock.WaitAsync();
        try
        {
            if (_store != null) return;

            var store = DocumentStore.For(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = "aspnet_streaming_compliance";
                opts.AutoCreateSchemaObjects = AutoCreate.All;
                opts.Events.StreamIdentity = StreamIdentity.AsGuid;

                opts.Schema.For<ComplianceStreamedIssue>();
                opts.Schema.For<ComplianceRevisionedIssue>()
                    .UseNumericRevisions(true)
                    .Metadata(m => m.Revision.MapTo(x => x.Version));

                opts.Events.AddEventType<ComplianceVoyageStarted>();
                opts.Events.AddEventType<ComplianceLegSailed>();
            });

            await store.Advanced.Clean.CompletelyRemoveAllAsync();
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            _store = store;
        }
        finally
        {
            Lock.Release();
        }
    }

    public override Task ResetAsync() => Store.Advanced.ResetAllData(Cancellation);

    public override async Task StoreAsync(params object[] documents)
    {
        await using var session = Store.LightweightSession();
        session.StoreObjects(documents);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task StartStreamAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.StartStream(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override async Task AppendAsync(Guid streamId, params object[] events)
    {
        await using var session = Store.LightweightSession();
        session.Events.Append(streamId, events);
        await session.SaveChangesAsync(Cancellation);
    }

    public override IQuerySession OpenQuerySession() => Store.QuerySession();

    public override IQuerySession OpenTrackingSession() => Store.IdentitySession();

    public override IQueryable<T> Query<T>(IQuerySession session) => session.Query<T>();

    public override string ContinuationHeader
        => Marten.AspNetCore.StreamPagedByCursor<ComplianceStreamedIssue>.ContinuationHeaderName;

    public override IResult StreamOne<T>(IQueryable<T> queryable, bool emitETag = true)
        => new StreamOne<T>(queryable) { EmitETag = emitETag };

    public override IResult StreamMany<T>(IQueryable<T> queryable) => new StreamMany<T>(queryable);

    public override IResult StreamPaged<T>(IQueryable<T> queryable, int pageNumber, int pageSize)
        => new StreamPaged<T>(queryable, pageNumber, pageSize);

    public override IResult StreamPagedByCursor<T>(IQueryable<T> queryable, string? cursor, int pageSize)
        => new StreamPagedByCursor<T>(queryable, cursor, pageSize);

    public override IResult StreamAggregate<T>(IQuerySession session, Guid streamId)
        => new StreamAggregate<T>(session, streamId);

    public override IResult StreamEvents(IQuerySession session, Guid streamId) => new StreamEvents(session, streamId);

    public override IResult StreamEventState(IQuerySession session, Guid streamId)
        => new StreamEventState(session, streamId);
}

public class streaming_results_compliance: StreamingResultsCompliance<MartenStreamingResultsFixture, IQuerySession>;
