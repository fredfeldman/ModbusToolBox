using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Monitoring;

/// <summary>Where the proxy forwards requests: the real device (slave) side.</summary>
/// <param name="Create">Makes the link. Called once for a shared link (serial line), or once per master connection.</param>
/// <param name="Shared">True for a serial line: all masters' requests go over one link, one at a time.</param>
public sealed record ProxyTarget(Func<IModbusTransport> Create, FramingMode Framing, SerialTiming? Timing = null, bool Shared = false)
{
    public static ProxyTarget Tcp(string host, int port, FramingMode framing = FramingMode.Tcp) =>
        new(() => new TcpTransport(host, port), framing);

    public static ProxyTarget Serial(SerialSettings settings, FramingMode framing = FramingMode.Rtu) =>
        new(() => new SerialTransport(settings), framing, SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter), Shared: true);
}

/// <summary>Gateway routing: requests for Unit IDs <paramref name="First"/>–<paramref name="Last"/> go to <paramref name="Target"/> [MB-TCP].</summary>
public sealed record GatewayRoute(byte First, byte Last, ProxyTarget Target)
{
    public bool Contains(byte unit) => unit >= First && unit <= Last;

    public override string ToString() => $"{(First == Last ? $"{First}" : $"{First}-{Last}")} → {Target.Create().Description} ({Target.Framing})";
}

/// <summary>
/// Man-in-the-middle proxy (PLAN.md §3.4): sits between a master and a slave (TCP↔TCP, serial↔serial,
/// TCP↔RTU), forwards every request, logs both sides into a <see cref="BusMonitor"/>, and can inject the
/// simulator's faults (§3.2) into the replies on their way back. When both sides use the same framing and no
/// fault fires, frames pass through byte for byte. When the framing differs, the PDU is re-framed; a TCP
/// master's transaction ID is kept for its reply [MB-TCP].
/// </summary>
public sealed class ModbusProxy(BusMonitor monitor)
{
    private readonly ConcurrentDictionary<string, Downstream> _shared = new();

    public BusMonitor Monitor { get; } = monitor;
    public FaultInjector Faults { get; } = new();

    /// <summary>How long to wait for the device. On timeout the master gets no reply, as it would without the proxy.</summary>
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Wait after forwarding a serial broadcast before the next request [MB-SL].</summary>
    public TimeSpan BroadcastTurnaround { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gateway behaviour [MB-AP] §7 / [MB-TCP]: answer exception 0B (Gateway Target Device Failed to Respond)
    /// when the device stays silent, and 0A (Gateway Path Unavailable) when its link can't be opened or no route
    /// matches the Unit ID. Off for a transparent proxy, which stays silent like the missing device would.
    /// </summary>
    public bool GatewayExceptions { get; set; }

    /// <summary>Listens for TCP masters and forwards to <paramref name="target"/>.</summary>
    public SimulatorEndpoint StartTcp(IPEndPoint listen, ProxyTarget target, FramingMode masterFraming = FramingMode.Tcp) =>
        Listen(listen, masterFraming, $"Proxy TCP {{0}} ({masterFraming} framing) → {Describe(target)}", () =>
        {
            if (target.Shared)
            {
                var shared = SharedDownstream(target);
                return (_ => shared, null);
            }
            var own = new Downstream(target);
            return (_ => own, own);
        });

    /// <summary>
    /// Modbus TCP → RTU/ASCII (or TCP) gateway (PLAN.md §3.5): routes each request by Unit ID to the first matching
    /// route. Unit IDs with no route are answered with exception 0A, silent devices with 0B.
    /// </summary>
    public SimulatorEndpoint StartGateway(IPEndPoint listen, IReadOnlyList<GatewayRoute> routes, FramingMode masterFraming = FramingMode.Tcp)
    {
        if (routes.Count == 0) throw new ArgumentException("Give at least one route.", nameof(routes));
        GatewayExceptions = true;
        var downs = routes.Select(r => (Route: r, Down: SharedDownstream(r.Target))).ToList();
        return Listen(listen, masterFraming, $"Gateway TCP {{0}} ({masterFraming} framing): {string.Join("; ", routes)}", () =>
            (unit => downs.FirstOrDefault(d => d.Route.Contains(unit)).Down, null));
    }

    private SimulatorEndpoint Listen(IPEndPoint listen, FramingMode masterFraming, string description,
        Func<(Func<byte, Downstream?> Route, Downstream? Own)> connect)
    {
        var listener = new TcpListener(listen);
        listener.Start();
        var local = (IPEndPoint)listener.LocalEndpoint;
        var cts = new CancellationTokenSource();
        var connections = new ConcurrentDictionary<TcpServerConnection, Task>();

        async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    var acceptedUs = CaptureClock.NowUs;
                    var conn = new TcpServerConnection(client);
                    connections[conn] = Task.Run(async () =>
                    {
                        Downstream? own = null;
                        try
                        {
                            (var route, own) = connect();
                            await ServeAsync(conn, masterFraming, null, route, cts.Token, acceptedUs).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
                            await conn.DisposeAsync().ConfigureAwait(false);
                            connections.TryRemove(conn, out _);
                        }
                    });
                }
            }
            catch (Exception) when (cts.IsCancellationRequested) { }
        }

        async Task CleanupAsync()
        {
            listener.Stop();
            foreach (var conn in connections.Keys) await conn.CloseAsync().ConfigureAwait(false);
            await Task.WhenAll(connections.Values).ConfigureAwait(false);
            await DisposeSharedAsync().ConfigureAwait(false);
        }

        return new SimulatorEndpoint(string.Format(System.Globalization.CultureInfo.InvariantCulture, description, local), local, AcceptLoopAsync(), cts, CleanupAsync);
    }

    /// <summary>Serves masters on an existing link (a serial port, or a pipe in tests) and forwards to <paramref name="target"/>.</summary>
    public async Task<SimulatorEndpoint> StartAsync(IModbusTransport masterLink, FramingMode masterFraming, ProxyTarget target, SerialTiming? masterTiming = null)
    {
        if (masterFraming == FramingMode.Tcp && masterLink is SerialTransport)
            throw new ArgumentException("MBAP framing isn't used on serial lines.", nameof(masterFraming));
        if (!masterLink.IsOpen) await masterLink.OpenAsync().ConfigureAwait(false);
        var down = new Downstream(target);
        var cts = new CancellationTokenSource();
        var run = Task.Run(() => ServeAsync(masterLink, masterFraming, masterTiming, _ => down, cts.Token));
        return new SimulatorEndpoint($"Proxy {masterLink.Description} ({masterFraming} framing) → {Describe(target)}", null, run, cts, async () =>
        {
            await masterLink.CloseAsync().ConfigureAwait(false);
            await down.DisposeAsync().ConfigureAwait(false);
        });
    }

    /// <summary>Opens a serial port for masters and forwards to <paramref name="target"/>.</summary>
    public Task<SimulatorEndpoint> StartSerialAsync(SerialSettings settings, FramingMode masterFraming, ProxyTarget target) =>
        StartAsync(new SerialTransport(settings), masterFraming, target, SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter));

    // Creating a transport doesn't open anything, so asking a fresh one for its description is cheap.
    private static string Describe(ProxyTarget target) => $"{target.Create().Description} ({target.Framing} framing)";

    private Downstream SharedDownstream(ProxyTarget target)
    {
        var key = target.Create().Description;
        return _shared.GetOrAdd(key, _ => new Downstream(target));
    }

    private async Task DisposeSharedAsync()
    {
        foreach (var d in _shared.Values) await d.DisposeAsync().ConfigureAwait(false);
        _shared.Clear();
    }

    // ---------------- forwarding ----------------

    private static IFrameParser NewParser(FramingMode framing, SerialTiming? timing, FrameDirection expect) => framing switch
    {
        FramingMode.Rtu => new RtuStreamParser(timing, RtuSplitMode.Content, expect),
        FramingMode.Ascii => new AsciiStreamParser(expect),
        _ => new MbapStreamParser(expect),
    };

    private static FrameFormat Format(FramingMode m) => m switch { FramingMode.Rtu => FrameFormat.Rtu, FramingMode.Ascii => FrameFormat.Ascii, _ => FrameFormat.Tcp };

    /// <summary>Serves one master link; returns why it closed on its own, or null when stopped.</summary>
    private async Task<string?> ServeAsync(IModbusTransport master, FramingMode masterFraming, SerialTiming? timing, Func<byte, Downstream?> route, CancellationToken ct,
        long? connectedUs = null)
    {
        var parser = NewParser(masterFraming, timing, FrameDirection.Request);
        var tcpMaster = master as TcpServerConnection;
        var masterName = tcpMaster?.RemoteEndPoint?.ToString() ?? (master is SerialTransport s ? s.Settings.PortName : master.Description);
        var conversation = $"proxy {masterName}";
        var multiplexed = masterFraming == FramingMode.Tcp;
        // Replies are logged on the master's connection (proxy → master) so each request and its reply
        // share one conversation in exports; the Link text still says which device answered.
        var toMaster = tcpMaster?.LocalEndPoint;
        var masterEnd = tcpMaster?.RemoteEndPoint;
        Monitor.AddEvent(conversation, $"Master connected: {master.Description}", connectedUs ?? CaptureClock.NowUs, masterEnd, toMaster);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReceivedChunk chunk;
                if (parser is RtuStreamParser rtu && timing is not null)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromMilliseconds(20));
                    try { chunk = await master.ReceiveAsync(idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (await HandleAsync(rtu.CheckIdle(MonotonicClock.NowUs)).ConfigureAwait(false)) return null;
                        continue;
                    }
                }
                else chunk = await master.ReceiveAsync(ct).ConfigureAwait(false);

                if (await HandleAsync(parser.Feed(chunk.Data, chunk.TimestampUs)).ConfigureAwait(false)) return null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (TransportClosedException ex) when (!ct.IsCancellationRequested) { return ex.Message; }
        catch (TransportClosedException) { }
        finally
        {
            Monitor.AddEvent(conversation, $"Master disconnected: {master.Description}", CaptureClock.NowUs);
        }
        return null;

        // Returns true when a fault closed the master's connection.
        async Task<bool> HandleAsync(IReadOnlyList<FramingEvent> events)
        {
            foreach (var ev in events)
            {
                if (ev is FramingError err)
                {
                    Monitor.AddFramingError(conversation, $"{masterName} → proxy", err with { TimestampUs = CaptureClock.FromMonotonic(err.TimestampUs) },
                        Format(masterFraming), tcpMaster?.RemoteEndPoint, tcpMaster?.LocalEndPoint);
                    continue;
                }
                if (ev is not FrameReceived { Frame: var frame }) continue;
                if (await ForwardAsync(frame).ConfigureAwait(false)) return true;
            }
            return false;
        }

        async Task<bool> ForwardAsync(ModbusFrame frame)
        {
            var reqRecord = Monitor.AddFrame(conversation, $"{masterName} → proxy", frame with { TimestampUs = CaptureClock.FromMonotonic(frame.TimestampUs) },
                FrameDirection.Request, multiplexed, tcpMaster?.RemoteEndPoint, tcpMaster?.LocalEndPoint);

            ModbusRequest? request = null;
            try { request = ModbusPdu.DecodeRequest(frame.Pdu); } catch (ModbusFormatException) { }
            var faults = Faults.Select(frame.UnitId, frame.Pdu[0], request);
            if (faults.Count > 0) Monitor.AddIssue(reqRecord, $"Fault injected: {FaultText.Describe(faults)}");

            byte[]? replyPdu;
            byte[]? replyRaw = null;
            var forwarded = true;
            var localName = "proxy (fault) → master";
            var down = route(frame.UnitId);
            byte[] LocalException(ExceptionCode code) => [(byte)(frame.Pdu[0] | FunctionCodeInfo.ExceptionFlag), (byte)code];

            if (faults.FirstOrDefault(f => f.Kind == FaultKind.Exception) is { } exFault)
            {
                // Answer for the device without forwarding, as the simulator does for this fault.
                replyPdu = LocalException((ExceptionCode)exFault.Parameter);
                forwarded = false;
            }
            else if (down is null)
            {
                Monitor.AddIssue(reqRecord, $"No route for unit {frame.UnitId}: answered exception 0A Gateway Path Unavailable [MB-AP §7].");
                replyPdu = LocalException(ExceptionCode.GatewayPathUnavailable);
                forwarded = false;
                localName = "gateway → master";
            }
            else
            {
                var broadcast = down.Framing != FramingMode.Tcp && frame.UnitId == ModbusLimits.BroadcastAddress;
                var passthrough = down.Framing == masterFraming ? frame.Raw : null;
                var result = await down.ExchangeAsync(frame, passthrough, !broadcast, ResponseTimeout, BroadcastTurnaround, ct).ConfigureAwait(false);
                var downName = $"{down.Name} → proxy";
                foreach (var other in result.Others)
                {
                    if (other is FramingError e)
                        Monitor.AddFramingError(conversation, downName, e with { TimestampUs = CaptureClock.FromMonotonic(e.TimestampUs) }, Format(down.Framing));
                    else if (other is FrameReceived { Frame: var stray })
                        Monitor.AddFrame(conversation, downName, stray with { TimestampUs = CaptureClock.FromMonotonic(stray.TimestampUs) }, FrameDirection.Response, multiplexed, toMaster, masterEnd);
                }
                if (result.Error is { } error && !GatewayExceptions)
                {
                    Monitor.ExpireRequest(conversation, reqRecord, result.Sent ? $"No reply: {error}" : $"Not forwarded: {error}", CaptureClock.NowUs);
                    return false;
                }
                if (broadcast)
                {
                    Monitor.AddIssue(reqRecord, masterFraming == FramingMode.Tcp
                        ? "Unit 0 forwarded as a serial broadcast; the TCP master gets no reply."
                        : "Broadcast forwarded; no reply [MB-SL].");
                    return false;
                }
                if (result.Error is { } lostError && result.Sent)
                {
                    // Forwarded, but the device's link closed before it answered: the device failed to respond.
                    Monitor.AddIssue(reqRecord, $"Forwarded, but no reply: {lostError}. Answered exception 0B Gateway Target Device Failed to Respond [MB-AP §7].");
                    replyPdu = LocalException(ExceptionCode.GatewayTargetDeviceFailedToRespond);
                    forwarded = false;
                    localName = "gateway → master";
                }
                else if (result.Error is { } openError)
                {
                    Monitor.AddIssue(reqRecord, $"Not forwarded: {openError}. Answered exception 0A Gateway Path Unavailable [MB-AP §7].");
                    replyPdu = LocalException(ExceptionCode.GatewayPathUnavailable);
                    forwarded = false;
                    localName = "gateway → master";
                }
                else if (result.Reply is not { } reply)
                {
                    var why = $"No reply from {down.Name} within {ResponseTimeout.TotalMilliseconds:0} ms";
                    if (!GatewayExceptions)
                    {
                        Monitor.ExpireRequest(conversation, reqRecord, $"{why}; the master gets no reply.", CaptureClock.NowUs);
                        return false;
                    }
                    Monitor.AddIssue(reqRecord, $"{why}: answered exception 0B Gateway Target Device Failed to Respond [MB-AP §7].");
                    replyPdu = LocalException(ExceptionCode.GatewayTargetDeviceFailedToRespond);
                    forwarded = false;
                    localName = "gateway → master";
                }
                else
                {
                    Monitor.AddFrame(conversation, downName, reply with { TimestampUs = CaptureClock.FromMonotonic(reply.TimestampUs) },
                        FrameDirection.Response, multiplexed, toMaster, masterEnd);
                    replyPdu = reply.Pdu;
                    if (down.Framing == masterFraming && (masterFraming != FramingMode.Tcp || reply.TransactionId == frame.TransactionId))
                        replyRaw = reply.Raw;
                }
            }

            // Back to the master: untouched when possible, otherwise re-framed with any faults applied.
            IReadOnlyList<(TimeSpan Delay, byte[] Data)> steps;
            var close = false;
            if (replyRaw is not null && faults.Count == 0)
            {
                steps = [(TimeSpan.Zero, replyRaw)];
            }
            else
            {
                var plan = ModbusSimulator.BuildReply(replyPdu, frame.UnitId, frame.TransactionId, masterFraming, faults, TimeSpan.Zero,
                    canClose: master is TcpServerConnection, out var note);
                steps = plan.Steps;
                close = plan.Close;
                if (!forwarded)
                {
                    Monitor.AddFrame(conversation, localName,
                        new ModbusFrame(Format(masterFraming), frame.UnitId, replyPdu, plan.Steps.FirstOrDefault().Data ?? [], CaptureClock.NowUs) { TransactionId = frame.TransactionId },
                        FrameDirection.Response, multiplexed, tcpMaster?.LocalEndPoint, tcpMaster?.RemoteEndPoint);
                }
                if (note is not null) Monitor.AddIssue(reqRecord, note);
            }
            foreach (var (delay, data) in steps)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                await master.SendAsync(data, ct).ConfigureAwait(false);
            }
            if (close)
            {
                await master.CloseAsync().ConfigureAwait(false);
                return true;
            }
            return false;
        }
    }

    /// <summary>The device side: one link, used by one request at a time.</summary>
    private sealed class Downstream(ProxyTarget target) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private IModbusTransport? _link;
        private ushort _tid;

        public FramingMode Framing => target.Framing;
        public string Name => _link is SerialTransport s ? s.Settings.PortName : (_link as TcpTransport)?.RemoteEndPoint?.ToString() ?? _link?.Description ?? "device";
        public IPEndPoint? Remote => (_link as TcpTransport)?.RemoteEndPoint;
        public IPEndPoint? Local => (_link as TcpTransport)?.LocalEndPoint;

        /// <param name="Sent">The request reached the device's link (an <paramref name="Error"/> then came while waiting).</param>
        public sealed record Result(ModbusFrame? Reply, IReadOnlyList<FramingEvent> Others, string? Error, bool Sent = false);

        public async Task<Result> ExchangeAsync(ModbusFrame request, byte[]? passthrough, bool expectReply, TimeSpan timeout, TimeSpan broadcastWait, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                try
                {
                    _link ??= target.Create();
                    if (!_link.IsOpen) await _link.OpenAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _link = null;
                    return new Result(null, [], $"can't open {target.Create().Description}: {ex.Message}");
                }

                _link.DiscardInput();
                var tid = request.TransactionId ?? ++_tid;
                var adu = passthrough ?? target.Framing switch
                {
                    FramingMode.Rtu => RtuAdu.Encode(request.UnitId, request.Pdu),
                    FramingMode.Ascii => AsciiAdu.Encode(request.UnitId, request.Pdu),
                    _ => TcpAdu.Encode(tid, request.UnitId, request.Pdu),
                };
                try
                {
                    await _link.SendAsync(adu, ct).ConfigureAwait(false);
                }
                catch (TransportClosedException ex)
                {
                    await _link.CloseAsync().ConfigureAwait(false);
                    return new Result(null, [], ex.Message);
                }
                if (!expectReply)
                {
                    await Task.Delay(broadcastWait, ct).ConfigureAwait(false);
                    return new Result(null, [], null);
                }

                var parser = NewParser(target.Framing, target.Timing, FrameDirection.Response);
                var others = new List<FramingEvent>();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(timeout);
                var fc = (byte)(request.Pdu[0] & 0x7F);
                try
                {
                    while (true)
                    {
                        var chunk = await _link.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                        var events = parser.Feed(chunk.Data, chunk.TimestampUs);
                        for (var i = 0; i < events.Count; i++)
                        {
                            var ev = events[i];
                            if (ev is FrameReceived { Frame: var f } && f.UnitId == request.UnitId && (f.FunctionCode & 0x7F) == fc &&
                                (target.Framing != FramingMode.Tcp || f.TransactionId == tid))
                            {
                                others.AddRange(events.Skip(i + 1));
                                return new Result(f, others, null);
                            }
                            others.Add(ev);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    others.AddRange(parser.Flush(MonotonicClock.NowUs));
                    return new Result(null, others, null);
                }
                catch (TransportClosedException ex)
                {
                    others.AddRange(parser.Flush(MonotonicClock.NowUs));
                    await _link.CloseAsync().ConfigureAwait(false);
                    return new Result(null, others, ex.Message, Sent: true);
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_link is not null) await _link.DisposeAsync().ConfigureAwait(false);
            _link = null;
        }
    }
}
