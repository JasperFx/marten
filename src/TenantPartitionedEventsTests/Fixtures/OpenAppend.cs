#nullable enable
using System;
using System.Threading.Tasks;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;

namespace TenantPartitionedEventsTests.Fixtures;

/// <summary>
/// An append whose transaction stays open: its sequence numbers are drawn and its rows are written, and nobody else
/// can see them. Rolled back when disposed without a commit.
/// </summary>
internal sealed class OpenAppend: IAsyncDisposable
{
    private readonly NpgsqlConnection _conn;
    private readonly NpgsqlTransaction _tx;

    private OpenAppend(NpgsqlConnection conn, NpgsqlTransaction tx, Guid streamId)
    {
        _conn = conn;
        _tx = tx;
        StreamId = streamId;
    }

    public Guid StreamId { get; }

    public static async Task<OpenAppend> StartAsync(IDocumentStore store, string tenant, int count)
    {
        var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var tx = await conn.BeginTransactionAsync();

        var options = SessionOptions.ForTransaction(tx);
        options.TenantId = tenant;
        await using var session = store.LightweightSession(options);

        var streamId = Guid.NewGuid();
        session.Events.StartStream(streamId, new TripStarted(streamId));
        for (var i = 1; i < count; i++)
        {
            session.Events.Append(streamId, new TripLeg(1.0));
        }

        await session.SaveChangesAsync();

        return new OpenAppend(conn, tx, streamId);
    }

    public Task CommitAsync() => _tx.CommitAsync();

    public async ValueTask DisposeAsync()
    {
        await _tx.DisposeAsync();
        await _conn.DisposeAsync();
    }
}
