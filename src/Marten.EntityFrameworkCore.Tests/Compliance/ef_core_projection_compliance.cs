using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests.DotNet;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Testing.Harness;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Marten.EntityFrameworkCore.Tests.Compliance;

#region Marten's three EF projections over the shared logic

public class ComplianceOrderProjection
    : EfCoreSingleStreamProjection<ComplianceEfOrder, Guid, ComplianceEfDbContext>
{
    public override ComplianceEfOrder? ApplyEvent(ComplianceEfOrder? snapshot, Guid identity, IEvent @event,
        ComplianceEfDbContext dbContext, IQuerySession session)
        => ComplianceEfProjections.ApplyOrder(snapshot, @event, dbContext);
}

public class ComplianceCustomerHistoryProjection
    : EfCoreMultiStreamProjection<ComplianceEfCustomerHistory, string, ComplianceEfDbContext>
{
    public ComplianceCustomerHistoryProjection()
    {
        Identity<ComplianceCustomerOrderPlaced>(ComplianceEfProjections.CustomerIdentity);
    }

    public override ComplianceEfCustomerHistory? ApplyEvent(ComplianceEfCustomerHistory? snapshot, string identity,
        IEvent @event, ComplianceEfDbContext dbContext)
        => ComplianceEfProjections.ApplyCustomer(snapshot, identity, @event);
}

public class ComplianceOrderDetailProjection: EfCoreEventProjection<ComplianceEfDbContext>
{
    protected override async Task ProjectAsync(IEvent @event, ComplianceEfDbContext dbContext,
        IDocumentOperations operations, CancellationToken token)
    {
        await ComplianceEfProjections.ProjectDetailAsync(@event, dbContext, token);

        var log = ComplianceEfProjections.OrderLogFor(@event);
        if (log != null) operations.Store(log);
    }
}

#endregion

/// <summary>Marten's side of the shared EF Core projection suites (jasperfx#1475).</summary>
public class MartenEfCoreProjectionFixture: EfCoreProjectionComplianceFixture
{
    private DocumentStore? _store;
    private IProjectionDaemon? _daemon;
    private string _schema = "efcore_compliance";

    private DocumentStore Store => _store ?? throw new InvalidOperationException("BuildStoreAsync was not called");

    public override async Task BuildStoreAsync(EfComplianceProjection projection, ProjectionLifecycle lifecycle)
    {
        _schema = $"efcore_compliance_{projection.ToString().ToLowerInvariant()}_{lifecycle.ToString().ToLowerInvariant()}";

        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = _schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;

            switch (projection)
            {
                case EfComplianceProjection.SingleStream when lifecycle == ProjectionLifecycle.Live:
                    // As EfCoreSingleStreamProjectionLiveTests registers it: no EF tables, nothing persisted.
                    opts.Projections.Add(new ComplianceOrderProjection(), ProjectionLifecycle.Live);
                    break;

                case EfComplianceProjection.SingleStream:
                    opts.Add(new ComplianceOrderProjection(), lifecycle);
                    break;

                case EfComplianceProjection.MultiStream:
                    opts.Add(new ComplianceCustomerHistoryProjection(), lifecycle);
                    break;

                case EfComplianceProjection.EventProjection:
                    opts.Projections.Add(new ComplianceOrderDetailProjection(), lifecycle);
                    opts.AddEntityTablesFromDbContext<ComplianceEfDbContext>();
                    break;
            }
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync(Cancellation);
        await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        if (lifecycle == ProjectionLifecycle.Async)
        {
            _daemon = await _store.BuildProjectionDaemonAsync();
            await _daemon.StartAllAsync();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (_daemon != null)
        {
            await _daemon.StopAllAsync();
            _daemon.Dispose();
        }

        _store?.Dispose();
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

    public override async Task AppendInOneSaveAsync(IReadOnlyList<(Guid StreamId, object Event)> appends,
        bool startStreams)
    {
        await using var session = Store.LightweightSession();
        foreach (var (streamId, @event) in appends)
        {
            if (startStreams) session.Events.StartStream(streamId, @event);
            else session.Events.Append(streamId, @event);
        }

        await session.SaveChangesAsync(Cancellation);
    }

    public override Task WaitForProjectionsAsync()
        => _daemon == null ? Task.CompletedTask : Store.WaitForNonStaleProjectionDataAsync(15.Seconds());

    public override ComplianceEfDbContext CreateDbContext()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString)
        {
            SearchPath = _schema
        }.ConnectionString;

        return new ComplianceEfDbContext(new DbContextOptionsBuilder<ComplianceEfDbContext>()
            .UseNpgsql(connectionString).Options);
    }

    public override async Task<ComplianceEfOrder?> AggregateStreamAsync(Guid streamId)
    {
        await using var session = Store.QuerySession();
        return await session.Events.AggregateStreamAsync<ComplianceEfOrder>(streamId, token: Cancellation);
    }

    public override async Task<ComplianceEfOrderLog?> LoadOrderLogAsync(Guid id)
    {
        await using var session = Store.QuerySession();
        return await session.LoadAsync<ComplianceEfOrderLog>(id, Cancellation);
    }
}

public class inline_ef_core_projection_compliance: InlineEfCoreProjectionCompliance<MartenEfCoreProjectionFixture>;

public class async_ef_core_projection_compliance: AsyncEfCoreProjectionCompliance<MartenEfCoreProjectionFixture>;

public class live_ef_core_aggregation_compliance: LiveEfCoreAggregationCompliance<MartenEfCoreProjectionFixture>;
