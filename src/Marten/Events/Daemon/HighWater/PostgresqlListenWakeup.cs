using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using JasperFx.Events.Daemon.HighWater;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Marten.Events.Daemon.HighWater;

/// <summary>
/// Uses PostgreSQL LISTEN/NOTIFY to wake the <see cref="HighWaterAgent"/>
/// immediately when new events are appended, instead of waiting for the
/// full polling interval. Falls back to the configured timeout if no
/// notification arrives.
/// </summary>
public sealed class PostgresqlListenWakeup(
    NpgsqlDataSource dataSource,
    ILogger logger,
    string channel = PostgresqlListenWakeup.DefaultChannel) : IDaemonWakeup
{
    /// <summary>
    /// The default PostgreSQL notification channel name used by Marten
    /// to signal that new events have been appended to the event store.
    /// </summary>
    public const string DefaultChannel = "mt_events_appended";

    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    // #5730: one slot that a notification fills and a wait empties. A burst of NOTIFYs between two polls
    // used to raise a SemaphoreSlim's count once each, and the next WaitAsync drained them one call at a
    // time; extra notifications now simply find the slot full and are dropped on arrival.
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = false
    });
    private readonly CancellationTokenSource _lifetime = new();
    private NpgsqlConnection? _connection;
    private Task? _receiveTask;
    private volatile bool _disposed;

    public async Task WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        // #6354: a disposed wakeup never reopens its LISTEN connection. A daemon still polling it (one whose
        // database was disposed under it) waits out the timeout quietly instead.
        if (_disposed)
        {
            await Task.Delay(timeout, token).ConfigureAwait(false);
            return;
        }

        try
        {
            await ensureListeningAsync(token).ConfigureAwait(false);
        }
        catch (Exception) when (_disposed && !token.IsCancellationRequested)
        {
            // #6354: Dispose() cancelled a LISTEN that was still being opened. Not a database outage, so no warning.
            await Task.Delay(timeout, token).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            // Cancellation is the daemon shutting down — let it propagate,
            // exactly like the SemaphoreSlim/Task.Delay waits below.
            throw;
        }
        catch (Exception e)
        {
            // The database is unreachable (restart / failover / maintenance
            // window). This MUST NOT escape: the HighWaterAgent poll loop
            // awaits us outside any try/catch, so a throw here permanently
            // kills the high-water loop and freezes all projection progress
            // until the process is restarted (marten #4961). Fall back to a
            // plain timeout wait — receiveLoop already nulled _connection, so
            // the next call retries the LISTEN and self-heals once the
            // database returns.
            logger.LogWarning(e,
                "Unable to establish the PostgreSQL LISTEN connection on channel '{Channel}'; falling back to timeout-based polling until the database is reachable again",
                channel);
            await Task.Delay(timeout, token).ConfigureAwait(false);
            return;
        }

        // Discard a notification that arrived before this wait, so we don't spin through
        // an extra rapid iteration after a burst of notifications.
        var reader = _signal.Reader;
        reader.TryRead(out _);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(timeout);

        try
        {
            if (await reader.WaitToReadAsync(timeoutSource.Token).ConfigureAwait(false))
            {
                reader.TryRead(out _);
            }
            else
            {
                // Completed by Dispose. Wait out the timeout rather than return at once, so a caller
                // still polling a disposed wakeup cannot spin.
                await Task.Delay(Timeout.InfiniteTimeSpan, timeoutSource.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The timeout elapsed with no notification: the ordinary polling fallback
        }
    }

    private async Task ensureListeningAsync(CancellationToken token)
    {
        if (_connection != null || _disposed) return;

        // #6354: Dispose() cancels _lifetime, so a LISTEN still being opened when the wakeup is disposed gives up
        // instead of holding Dispose() up for the length of a connection timeout.
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);

        await _connectionLock.WaitAsync(opening.Token).ConfigureAwait(false);
        try
        {
            if (_connection != null || _disposed) return;

            var conn = await dataSource.OpenConnectionAsync(opening.Token).ConfigureAwait(false);
            try
            {
                conn.Notification += onNotification;

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"LISTEN {channel}";
                await cmd.ExecuteNonQueryAsync(opening.Token).ConfigureAwait(false);
            }
            catch
            {
                // #6354: a LISTEN that failed must not strand the connection it was opened on
                conn.Notification -= onNotification;
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            // #6354: disposed while the LISTEN was being opened. Dispose() is waiting on _connectionLock and will
            // find no connection, so this one is closed here or it outlives the wakeup.
            if (_disposed)
            {
                conn.Notification -= onNotification;
                await unlistenAsync(conn).ConfigureAwait(false);
                await conn.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _connection = conn;

            logger.LogInformation("Listening on PostgreSQL channel '{Channel}' for event store notifications", channel);

            // Drive the notification dispatch loop on the wakeup's own lifetime
            // CTS (not the caller's token). The caller token only governs the
            // FIRST WaitAsync; tying the long-lived receive loop to it would
            // tear the listener down as soon as the first call returns.
            _receiveTask = Task.Run(() => receiveLoop(_lifetime.Token), _lifetime.Token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task receiveLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                var conn = _connection;
                if (conn == null) return;

                try
                {
                    await conn.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (_disposed) return;
                    logger.LogWarning(ex, "PostgreSQL LISTEN connection error, will reconnect on next poll cycle");

                    conn.Notification -= onNotification;
                    try { await conn.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }

                    _connection = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
    }

    // #6354: disposing the connection hands it back to the data source's pool, not to the server, and Npgsql only
    // resets a pooled session when it is next used. Until then the idle session would still be listening, with
    // `LISTEN mt_events_appended` as its last statement, for as long as the pool keeps it. Unlisten first.
    private void unlisten(NpgsqlConnection connection)
    {
        if (connection.State != System.Data.ConnectionState.Open) return;

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"UNLISTEN {channel}";
            cmd.CommandTimeout = 5;
            cmd.ExecuteNonQuery();
        }
        catch (Exception e)
        {
            // Best effort: a broken connector is discarded by the pool rather than reused
            logger.LogDebug(e, "Unable to UNLISTEN PostgreSQL channel '{Channel}' while disposing the wakeup", channel);
        }
    }

    private async Task unlistenAsync(NpgsqlConnection connection)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"UNLISTEN {channel}";
            cmd.CommandTimeout = 5;
            await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Unable to UNLISTEN PostgreSQL channel '{Channel}' while disposing the wakeup", channel);
        }
    }

    private void onNotification(object sender, NpgsqlNotificationEventArgs e)
    {
        _signal.Writer.TryWrite(true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Signal the receive loop to exit before disposing the connection —
        // Npgsql throws NpgsqlOperationInProgressException if you Dispose a
        // connection that's still parked on conn.WaitAsync.
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // _lifetime may already be disposed if Dispose is called twice
            // by a defensive caller; nothing else to do.
        }

        // #6354: join any LISTEN being opened right now. It either finishes first and leaves its connection for us
        // below, or sees _disposed and closes the connection itself. Bounded, so a wedged open cannot hang a
        // shutdown; the cancellation above normally ends it at once.
        var locked = false;
        try
        {
#pragma warning disable MA0040
            locked = _connectionLock.Wait(TimeSpan.FromSeconds(5));
#pragma warning restore MA0040
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            // Best-effort wait for the receive loop to unwind. If the connector's
            // cancel is slow we'd rather risk a brief block here than throw out
            // of Dispose into a daemon shutdown path. No CT — we already cancelled
            // _lifetime above; this Wait is just a join barrier with a bound.
            try
            {
#pragma warning disable MA0040
                _receiveTask?.Wait(TimeSpan.FromSeconds(2));
#pragma warning restore MA0040
            }
            catch
            {
                // Ignore — receive loop has its own swallows; this guards
                // pathological connector states only.
            }

            var connection = Interlocked.Exchange(ref _connection, null);
            if (connection != null)
            {
                connection.Notification -= onNotification;
                unlisten(connection);
                try { connection.Dispose(); } catch { /* connector may already be in a torn-down state */ }
            }

            _signal.Writer.TryComplete();
        }
        finally
        {
            // _connectionLock and _lifetime are left undisposed: neither holds an unmanaged resource here (no
            // AvailableWaitHandle, no timer), and a WaitAsync racing this Dispose may still touch them. Disposing
            // them only turned that race into an ObjectDisposedException logged as a lost database connection.
            if (locked)
            {
                _connectionLock.Release();
            }
        }
    }
}
