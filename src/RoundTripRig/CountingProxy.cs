using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RoundTripRig;

/// <summary>
///     A TCP proxy between Npgsql and PostgreSQL that counts round trips: a round trip starts whenever the client
///     sends after the server last spoke on that connection. It also reads the frontend protocol far enough to
///     list the SQL sent in each round trip (Query and Parse messages), so a trace shows where a batch breaks.
/// </summary>
public sealed class CountingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly List<Flight> _flights = new();
    private volatile bool _recording;
    private int _connectionIds;

    public CountingProxy(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = acceptLoop();
    }

    public int Port { get; }

    public sealed record Flight(int Connection, List<string> Statements);

    public void Start()
    {
        lock (_lock) _flights.Clear();
        _recording = true;
    }

    public List<Flight> Stop()
    {
        _recording = false;
        lock (_lock) return _flights.Select(x => x with { Statements = x.Statements.ToList() }).ToList();
    }

    private async Task acceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }

            _ = Task.Run(() => pump(client));
        }
    }

    private async Task pump(TcpClient client)
    {
        var id = Interlocked.Increment(ref _connectionIds);
        using var _ = client;
        using var server = new TcpClient { NoDelay = true };
        client.NoDelay = true;
        await server.ConnectAsync(_targetHost, _targetPort);

        var state = new ConnectionState(id);
        var up = copy(client.GetStream(), server.GetStream(), state, true);
        var down = copy(server.GetStream(), client.GetStream(), state, false);
        await Task.WhenAny(up, down);
    }

    private async Task copy(NetworkStream from, NetworkStream to, ConnectionState state, bool fromClient)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer, _cts.Token);
                if (read == 0) return;

                if (fromClient) onClientBytes(state, buffer.AsSpan(0, read));
                else onServerBytes(state, buffer.AsSpan(0, read));

                await to.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
            }
        }
        catch
        {
            // a closed connection ends the pump
        }
    }

    // A round trip ends with the server's ReadyForQuery ('Z'). Counting on that rather than on any server bytes
    // keeps a large batch whose answers start arriving while the client is still writing as one round trip.
    private void onServerBytes(ConnectionState state, ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            var i = 0;
            while (i < bytes.Length)
            {
                if (state.ServerSkip > 0)
                {
                    var skip = Math.Min(state.ServerSkip, bytes.Length - i);
                    state.ServerSkip -= skip;
                    i += skip;
                    continue;
                }

                state.ServerHeader[state.ServerHeaderCount++] = bytes[i++];
                if (state.ServerHeaderCount < 5) continue;

                state.ServerHeaderCount = 0;
                if (state.ServerHeader[0] == (byte)'Z' && state.Outstanding > 0) state.Outstanding--;
                state.ServerSkip = BinaryPrimitives.ReadInt32BigEndian(state.ServerHeader.AsSpan(1, 4)) - 4;
            }
        }
    }

    private void onClientBytes(ConnectionState state, ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            // The client waited for the server when everything it had asked was answered and it was not in the middle
            // of a request: no unsynced extended-protocol messages, no partial message. Npgsql sends a prepended
            // DISCARD ALL or BEGIN as simple queries whose answers arrive while it is still writing the batch, so
            // a ReadyForQuery alone does not end a round trip.
            var idle = state.Outstanding == 0 && !state.OpenExtended && state.Pending.Count == 0;
            if (idle || state.Current == null)
            {
                state.Current = new Flight(state.Id, new List<string>());
                if (_recording) _flights.Add(state.Current);
            }

            state.Pending.AddRange(bytes.ToArray());
            parse(state);
        }
    }

    private static void parse(ConnectionState state)
    {
        var data = state.Pending;
        var offset = 0;
        while (true)
        {
            if (!state.StartedUp)
            {
                if (data.Count - offset < 8) break;
                var length = readInt(data, offset);
                if (data.Count - offset < length) break;
                var code = readInt(data, offset + 4);
                // 196608 = protocol 3.0 startup; SSL / GSS requests and cancels come before it
                if (code == 196608) state.StartedUp = true;
                offset += length;
                continue;
            }

            if (data.Count - offset < 5) break;
            var type = (char)data[offset];
            var messageLength = readInt(data, offset + 1);
            if (data.Count - offset < messageLength + 1) break;

            var body = data.GetRange(offset + 5, messageLength - 4).ToArray();
            switch (type)
            {
                case 'S':
                    state.OpenExtended = false;
                    state.Outstanding++;
                    break;
                case 'E' or 'D' or 'C' or 'H':
                    state.OpenExtended = true;
                    break;
                case 'Q':
                    state.Outstanding++;
                    state.Current!.Statements.Add(text(body, 0));
                    break;
                case 'P':
                    state.OpenExtended = true;
                    var nameEnd = Array.IndexOf(body, (byte)0);
                    state.Current!.Statements.Add(text(body, nameEnd + 1));
                    break;
                case 'B':
                    state.OpenExtended = true;
                    // a Bind of an already prepared statement, which carries no SQL
                    var portalEnd = Array.IndexOf(body, (byte)0);
                    var statementEnd = Array.IndexOf(body, (byte)0, portalEnd + 1);
                    var statement = Encoding.UTF8.GetString(body, portalEnd + 1, statementEnd - portalEnd - 1);
                    if (statement.Length > 0 && !state.Parsed(statement)) state.Current!.Statements.Add("<prepared " + statement + ">");
                    break;
            }

            if (type == 'P')
            {
                var nameEnd = Array.IndexOf(body, (byte)0);
                var name = Encoding.UTF8.GetString(body, 0, nameEnd);
                if (name.Length > 0) state.MarkParsedInThisFlight(name);
            }

            offset += messageLength + 1;
        }

        data.RemoveRange(0, offset);
    }

    private static string text(byte[] body, int start)
    {
        var end = Array.IndexOf(body, (byte)0, start);
        if (end < 0) end = body.Length;
        var sql = Encoding.UTF8.GetString(body, start, end - start).Replace('\n', ' ').Trim();
        return sql.Length > 90 ? sql[..90] : sql;
    }

    private static int readInt(List<byte> data, int offset)
    {
        Span<byte> four = stackalloc byte[4];
        for (var i = 0; i < 4; i++) four[i] = data[offset + i];
        return BinaryPrimitives.ReadInt32BigEndian(four);
    }

    private sealed class ConnectionState(int id)
    {
        private readonly HashSet<string> _parsedInFlight = new();
        private Flight? _current;

        public int Id { get; } = id;
        public int Outstanding;
        public bool OpenExtended;
        public bool StartedUp;
        public readonly byte[] ServerHeader = new byte[5];
        public int ServerHeaderCount;
        public int ServerSkip;
        public readonly List<byte> Pending = new();

        public Flight? Current
        {
            get => _current;
            set
            {
                _current = value;
                _parsedInFlight.Clear();
            }
        }

        public void MarkParsedInThisFlight(string name) => _parsedInFlight.Add(name);
        public bool Parsed(string name) => _parsedInFlight.Contains(name);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
    }
}
