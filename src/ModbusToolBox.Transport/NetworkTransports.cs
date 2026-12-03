using System.Net.Security;
using System.Net.Sockets;

namespace ModbusToolBox.Transport;

internal static class Endpoints
{
    /// <summary>Dual-mode sockets report IPv4 peers as ::ffff:a.b.c.d; show them as plain IPv4.</summary>
    public static System.Net.IPEndPoint? Normalize(System.Net.EndPoint? endPoint) => endPoint is System.Net.IPEndPoint ip
        ? ip.Address.IsIPv4MappedToIPv6 ? new System.Net.IPEndPoint(ip.Address.MapToIPv4(), ip.Port) : ip
        : null;
}

/// <summary>
/// TCP client link. Carries Modbus TCP (MBAP) on port 502 [MB-TCP], or raw RTU/ASCII frames
/// for serial-to-Ethernet converters ("RTU over TCP", not standardised). With <see cref="TlsClientOptions"/>
/// it is a Modbus/TCP Security session (TLS, port 802 [MB-SEC]).
/// </summary>
public sealed class TcpTransport : ChannelTransport
{
    public const int DefaultPort = 502;

    private readonly string _host;
    private readonly int _port;
    private readonly TimeSpan _connectTimeout;
    private readonly TlsClientOptions? _tls;
    private TcpClient? _client;
    private Stream? _stream;
    private CancellationTokenSource? _readCts;
    private Task? _readLoop;

    public TcpTransport(string host, int port = DefaultPort, TimeSpan? connectTimeout = null, TlsClientOptions? tls = null)
    {
        _host = host;
        _port = port;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
        _tls = tls;
    }

    public override string Description => $"{(_tls is null ? "TCP" : "TLS")} {_host}:{_port}";

    /// <summary>The TLS options, or null for plain TCP.</summary>
    public TlsClientOptions? Tls => _tls;

    /// <summary>What the TLS handshake agreed on, once open (null for plain TCP).</summary>
    public TlsSessionInfo? Session { get; private set; }
    public override bool IsOpen => _client?.Connected == true && _readLoop is { IsCompleted: false };

    /// <summary>The connection's endpoints once open.</summary>
    public System.Net.IPEndPoint? LocalEndPoint { get; private set; }
    public System.Net.IPEndPoint? RemoteEndPoint { get; private set; }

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
        Stream stream = client.GetStream();
        Session = null;
        if (_tls is not null)
        {
            try
            {
                (var ssl, Session) = await ModbusSecurity.AuthenticateAsClientAsync(stream, _host, _port, _tls, ct).ConfigureAwait(false);
                stream = ssl;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
        _client = client;
        LocalEndPoint = Endpoints.Normalize(client.Client.LocalEndPoint);
        RemoteEndPoint = Endpoints.Normalize(client.Client.RemoteEndPoint);
        _stream = stream;
        _readCts = new CancellationTokenSource();
        _readLoop = ReadLoopAsync(_stream, _readCts.Token);
    }

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var received = false;
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                var now = MonotonicClock.NowUs;
                if (n == 0)
                {
                    CompleteReceive($"{Description}: connection closed by the remote end.{RefusalHint(received)}");
                    return;
                }
                received = true;
                Publish(buffer.AsSpan(0, n), now);
            }
        }
        catch (OperationCanceledException)
        {
            CompleteReceive($"{Description} closed.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            CompleteReceive($"{Description}: {ex.Message}{RefusalHint(received)}", ex);
        }
    }

    /// <summary>
    /// In TLS 1.3 the server checks our certificate after the client's handshake has finished, so a
    /// refusal shows up as the session ending before the first reply.
    /// </summary>
    private string RefusalHint(bool received) => _tls is null || received ? "" : _tls.ClientCertificate is null
        ? " The server ended the TLS session before replying: it probably requires a client certificate (--cert)."
        : " The server ended the TLS session before replying: it may not trust our certificate.";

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
        if (_stream is SslStream ssl) await ssl.DisposeAsync().ConfigureAwait(false);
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
/// The server side of an accepted TCP or TLS connection (used by the slave simulator). It is open from
/// the start and can't be reopened; once closed, the remote master has to connect again.
/// </summary>
public sealed class TcpServerConnection : ChannelTransport
{
    private readonly TcpClient _client;
    private readonly Stream _stream;
    private readonly CancellationTokenSource _readCts = new();
    private readonly Task _readLoop;
    private int _closed;

    public TcpServerConnection(TcpClient client) : this(client, client.GetStream(), null) { }

    /// <summary>Runs the server side of the TLS handshake [MB-SEC] on an accepted client. Disposes it on failure.</summary>
    public static async Task<TcpServerConnection> AcceptTlsAsync(TcpClient client, TlsServerOptions options, CancellationToken ct = default)
    {
        client.NoDelay = true;
        var peer = Endpoints.Normalize(client.Client.RemoteEndPoint)?.ToString() ?? "client";
        try
        {
            var (ssl, info) = await ModbusSecurity.AuthenticateAsServerAsync(client.GetStream(), peer, options, ct).ConfigureAwait(false);
            return new TcpServerConnection(client, ssl, info);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private TcpServerConnection(TcpClient client, Stream stream, TlsSessionInfo? session)
    {
        Session = session;
        _client = client;
        _client.NoDelay = true;
        Remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        _remote = Endpoints.Normalize(client.Client.RemoteEndPoint);
        _local = Endpoints.Normalize(client.Client.LocalEndPoint);
        ResetReceiveQueue();
        _stream = stream;
        _readLoop = ReadLoopAsync();
    }

    public string Remote { get; }
    public System.Net.IPEndPoint? RemoteEndPoint => _remote;
    public System.Net.IPEndPoint? LocalEndPoint => _local;
    private readonly System.Net.IPEndPoint? _remote;
    private readonly System.Net.IPEndPoint? _local;

    /// <summary>The TLS session (protocol, client certificate, [MB-SEC] role), or null for plain TCP.</summary>
    public TlsSessionInfo? Session { get; }

    public override string Description => $"{(Session is null ? "TCP" : "TLS")} client {Remote}";
    public override bool IsOpen => Volatile.Read(ref _closed) == 0 && !_readLoop.IsCompleted;

    public override Task OpenAsync(CancellationToken ct = default) =>
        IsOpen ? Task.CompletedTask : throw new TransportClosedException($"{Description} has closed; the master must reconnect.");

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var n = await _stream.ReadAsync(buffer, _readCts.Token).ConfigureAwait(false);
                var now = MonotonicClock.NowUs;
                if (n == 0)
                {
                    CompleteReceive($"{Description} disconnected.");
                    return;
                }
                Publish(buffer.AsSpan(0, n), now);
            }
        }
        catch (OperationCanceledException)
        {
            CompleteReceive($"{Description} closed.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            CompleteReceive($"{Description}: {ex.Message}", ex);
        }
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        try
        {
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new TransportClosedException($"{Description}: send failed: {ex.Message}", ex);
        }
    }

    public override async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _readCts.Cancel();
        if (_stream is SslStream ssl) await ssl.DisposeAsync().ConfigureAwait(false);
        _client.Dispose();
        await _readLoop.ConfigureAwait(false);
        _readCts.Dispose();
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
