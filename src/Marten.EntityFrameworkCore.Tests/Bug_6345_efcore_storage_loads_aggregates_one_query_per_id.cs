#nullable enable

using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

/// <summary>
/// Counts the queries a projection's DbContext sends against the ef_orders table.
/// </summary>
public class OrderQueryCounter: DbCommandInterceptor
{
    private int _count;

    public int Count => _count;

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        countQuery(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        countQuery(command);
        return ValueTask.FromResult(result);
    }

    private void countQuery(DbCommand command)
    {
        var sql = command.CommandText.TrimStart();
        if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && sql.Contains("ef_orders", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _count);
        }
    }
}

public class CountingOrderAggregate: EfCoreSingleStreamProjection<Order, Guid, TestDbContext>
{
    public OrderQueryCounter Queries { get; } = new();

    public override void ConfigureDbContext(DbContextOptionsBuilder<TestDbContext> builder)
    {
        builder.AddInterceptors(Queries);
    }

    public override Order? ApplyEvent(Order? snapshot, Guid identity, IEvent @event, TestDbContext dbContext,
        IQuerySession session)
    {
        switch (@event.Data)
        {
            case OrderPlaced placed:
                return new Order
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    ItemCount = placed.Items
                };

            case OrderShipped when snapshot != null:
                snapshot.IsShipped = true;
                break;
        }

        return snapshot;
    }
}

public class Bug_6345_efcore_storage_loads_aggregates_one_query_per_id: IAsyncLifetime
{
    private const string SchemaName = "efcore_bug_6345";

    private readonly CountingOrderAggregate _projection = new();
    private DocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName;
            opts.Add(_projection, ProjectionLifecycle.Inline);
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return default;
    }

    [Fact]
    public async Task loads_existing_aggregates_with_one_query_instead_of_one_per_stream()
    {
        var orderIds = await shipExistingOrdersAsync(20);

        // One FindAsync round trip per existing order before, one query for all of them now
        _projection.Queries.Count.ShouldBe(1);
        (await shippedCountAsync(orderIds)).ShouldBe(orderIds.Length);
    }

    [Fact]
    public async Task loads_more_aggregates_than_one_chunk_with_one_query_per_chunk()
    {
        // The storage queries 1,000 ids at a time
        var orderIds = await shipExistingOrdersAsync(1001);

        _projection.Queries.Count.ShouldBe(2);
        (await shippedCountAsync(orderIds)).ShouldBe(orderIds.Length);
    }

    /// <summary>
    ///     Starts one order stream per id, then appends to all of them in a single session, so the inline
    ///     projection has to load every existing aggregate at once. Only the second save is counted.
    /// </summary>
    private async Task<Guid[]> shipExistingOrdersAsync(int count)
    {
        var orderIds = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();

        await using (var session = _store.LightweightSession())
        {
            foreach (var orderId in orderIds)
            {
                session.Events.StartStream(orderId, new OrderPlaced(orderId, "Erin", 10m, 1));
            }

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        _projection.Queries.Reset();

        await using (var session = _store.LightweightSession())
        {
            foreach (var orderId in orderIds)
            {
                session.Events.Append(orderId, new OrderShipped(orderId));
            }

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return orderIds;
    }

    private static async Task<long> shippedCountAsync(Guid[] orderIds)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {SchemaName}.ef_orders WHERE is_shipped AND id = ANY(@ids)";
        cmd.Parameters.AddWithValue("ids", orderIds);
        return (long)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}
