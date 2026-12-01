using System.Net.Sockets;

namespace ModbusToolBox.Transport;

/// <summary>
/// TCP client link. Carries Modbus TCP (MBAP) on port 502 [MB-TCP], or raw RTU/ASCII frames
/// for serial-to-Ethernet converters ("RTU over TCP", not standardised).
/// </summary>
public sealed class TcpTransport : ChannelTransport
{
    public const int DefaultPort = 502;

    private readonly string _host;
    private readonly int _port;
    private readonly TimeSpan _connectTimeout;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _readCts;
    private Task? _readLoop;

    public TcpTransport(string host, int port = DefaultPort, TimeSpan? connectTimeout = null)
    {
        _host = host;
        _port = port;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
    }

    public override string Description => $"TCP {_host}:{_port}";
    public override bool IsOpen => _client?.Connected == true && _readLoop is { IsCompleted: false };

    public override async Task OpenAsync(CancellationToken ct = default)
    {
        await CloseAsync().ConfigureAwait(false);
        ResetReceiveQueue();
        var client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_connectTimeout);
        try
        {
            await client.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"No connection to {_host}:{_port} within {_connectTimeout.TotalSeconds:0.#} s.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
        _client = client;
        _stream = client.GetStream();
        _readCts = new CancellationTokenSource();
        _readLoop = ReadLoopAsync(_stream, _readCts.Token);
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                var now = MonotonicClock.NowUs;
                if (n == 0)
                {
                    CompleteReceive($"{Description}: connection closed by the remote end.");
                    return;
                }
                Publish(buffer.AsSpan(0, n), now);
            }
        }
        catch (OperationCanceledException)
        {
            CompleteReceive($"{Description} closed.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            CompleteReceive($"{Description}: {ex.Message}", ex);
        }
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var stream = _stream ?? throw new TransportClosedException($"{Description} is not open.");
        try
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new TransportClosedException($"{Description}: send failed: {ex.Message}", ex);
        }
    }

    public override async Task CloseAsync()
    {
        _readCts?.Cancel();
        _client?.Dispose();
        if (_readLoop is not null)
            await _readLoop.ConfigureAwait(false);
        _readCts?.Dispose();
        _client = null;
        _stream = null;
        _readCts = null;
        _readLoop = null;
    }
}

/// <summary>
/// UDP link. Each datagram is one ADU. Port 502/udp is IANA-registered for Modbus, but [MB-TCP]
/// only specifies TCP, so device support varies.
/// </summary>
public sealed class UdpTransport(string host, int port = TcpTransport.DefaultPort) : ChannelTransport
{
    private UdpClient? _client;
    private CancellationTokenSource? _readCts;
    private Task? _readLoop;

    public override string Description => $"UDP {host}:{port}";
    public override bool IsOpen => _client is not null && _readLoop is { IsCompleted: false };
    public override bool IsDatagram => true;

    public override async Task OpenAsync(CancellationToken ct = default)
    {
        await CloseAsync().ConfigureAwait(false);
        ResetReceiveQueue();
        var client = new UdpClient();
        client.Connect(host, port);
        _client = client;
        _readCts = new CancellationTokenSource();
        _readLoop = ReadLoopAsync(client, _readCts.Token);
    }

    private async Task ReadLoopAsync(UdpClient client, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try
                {
                    var result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                    Publish(result.Buffer, MonotonicClock.NowUs);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // ICMP port unreachable: nothing is listening yet. Keep the socket; the request will time out.
                }
            }
        }
        catch (OperationCanceledException)
        {
            CompleteReceive($"{Description} closed.");
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            CompleteReceive($"{Description}: {ex.Message}", ex);
        }
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var client = _client ?? throw new TransportClosedException($"{Description} is not open.");
        await client.SendAsync(data, ct).ConfigureAwait(false);
    }

    public override async Task CloseAsync()
    {
        _readCts?.Cancel();
        _client?.Dispose();
        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch (ObjectDisposedException) { }
        }
        _readCts?.Dispose();
        _client = null;
        _readCts = null;
        _readLoop = null;
    }
}
