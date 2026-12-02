using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>What a Modbus TCP simulator does with a Unit ID it doesn't simulate.</summary>
public enum UnknownUnitPolicy
{
    /// <summary>No reply (the master times out).</summary>
    Ignore,
    /// <summary>Exception 0A Gateway Path Unavailable [MB-AP] §7.</summary>
    GatewayPathUnavailable,
    /// <summary>Exception 0B Gateway Target Device Failed to Respond [MB-AP] §7.</summary>
    GatewayTargetFailedToRespond,
}

public enum ActivityKind { Request, FramingError, Connected, Disconnected }

/// <summary>Something the simulator saw or did, for logs and live views.</summary>
public sealed record SimulatorActivity(ActivityKind Kind, long TimestampUs, string Link)
{
    public byte? UnitId { get; init; }
    public bool Broadcast { get; init; }
    public byte[]? RequestAdu { get; init; }
    public ModbusRequest? Request { get; init; }

    /// <summary>The reply PDU as the device produced it (before faults changed the frame), or null for no reply.</summary>
    public byte[]? ResponsePdu { get; init; }

    /// <summary>The frame bytes actually sent, after faults, or null for no reply.</summary>
    public byte[]? ResponseAdu { get; init; }

    public IReadOnlyList<FaultRule> Faults { get; init; } = [];
    public string? Note { get; init; }
}

/// <summary>A running simulator endpoint (TCP listener, UDP socket, serial port). Dispose to stop it.</summary>
public sealed class SimulatorEndpoint : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Func<Task> _cleanup;
    private int _stopped;

    internal SimulatorEndpoint(string description, IPEndPoint? local, Task run, CancellationTokenSource cts, Func<Task> cleanup)
    {
        Description = description;
        LocalEndPoint = local;
        Completion = run;
        _cts = cts;
        _cleanup = cleanup;
    }

    public string Description { get; }
    public IPEndPoint? LocalEndPoint { get; }
    public int Port => LocalEndPoint?.Port ?? 0;

    /// <summary>Completes when the endpoint stops (after <see cref="StopAsync"/>, or when a serial port fails).</summary>
    public Task Completion { get; }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        await _cleanup().ConfigureAwait(false);
        try { await Completion.ConfigureAwait(false); } catch (Exception) { /* stopping */ }
        _cts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

/// <summary>
/// Slave (server) simulator: any number of <see cref="SimulatedDevice"/>s by unit address, served on
/// TCP, UDP or serial links with RTU, ASCII or MBAP framing, with fault injection on the replies.
/// Several endpoints can share one simulator (e.g. the same devices on TCP 502 and COM3).
/// </summary>
public sealed class ModbusSimulator
{
    private readonly ConcurrentDictionary<byte, SimulatedDevice> _devices = new();
    private readonly Func<long>? _clockUs;
    private readonly Random _random = new();

    public ModbusSimulator(Func<long>? clockUs = null) => _clockUs = clockUs;

    public IReadOnlyDictionary<byte, SimulatedDevice> Devices => _devices;
    public FaultInjector Faults { get; } = new();

    /// <summary>MBAP only: what to do with a Unit ID no device has. Serial framings always ignore other addresses.</summary>
    public UnknownUnitPolicy UnknownUnit { get; set; } = UnknownUnitPolicy.Ignore;

    public event Action<SimulatorActivity>? Activity;

    public SimulatedDevice AddDevice(byte unitId, DeviceProfile? profile = null)
    {
        if (unitId == ModbusLimits.BroadcastAddress)
            throw new ArgumentOutOfRangeException(nameof(unitId), "Address 0 is the serial broadcast address [MB-SL].");
        var device = new SimulatedDevice(unitId, profile, _clockUs);
        if (!_devices.TryAdd(unitId, device))
            throw new InvalidOperationException($"Unit {unitId} is already simulated.");
        return device;
    }

    public bool RemoveDevice(byte unitId) => _devices.TryRemove(unitId, out _);

    // ---------------- request handling ----------------

    /// <summary>The bytes to send for one request, with timing. Empty when nothing is sent.</summary>
    internal sealed record ReplyPlan(IReadOnlyList<(TimeSpan Delay, byte[] Data)> Steps, bool Close);

    private static readonly ReplyPlan NoReply = new([], false);

    /// <summary>Handles one received frame: routes it to the device(s), applies faults, and returns what to send.</summary>
    internal ReplyPlan Handle(ModbusFrame frame, FramingMode framing, string link, bool canClose)
    {
        var pdu = frame.Pdu;
        ModbusRequest? request = null;
        try { request = ModbusPdu.DecodeRequest(pdu); } catch (ModbusFormatException) { }

        var devices = _devices.Values.ToArray();
        foreach (var d in devices) d.ObserveBusMessage();

        var activity = new SimulatorActivity(ActivityKind.Request, frame.TimestampUs, link)
        {
            UnitId = frame.UnitId,
            RequestAdu = frame.Raw,
            Request = request,
        };

        if (framing != FramingMode.Tcp && frame.UnitId == ModbusLimits.BroadcastAddress)
        {
            foreach (var d in devices) d.Process(pdu, broadcast: true);
            Raise(activity with { Broadcast = true, Note = $"Broadcast to {devices.Length} device(s); no reply [MB-SL]." });
            return NoReply;
        }

        _devices.TryGetValue(frame.UnitId, out var device);
        if (device is null && framing == FramingMode.Tcp && frame.UnitId is 0 or 0xFF && devices.Length == 1)
            device = devices[0]; // [MB-TCP]: 0xFF (or 0) addresses the server itself when there's no gateway behind it

        var faults = Faults.Select(frame.UnitId, pdu[0], request);
        byte[]? responsePdu;
        string? note;
        TimeSpan delay = TimeSpan.Zero;
        if (device is not null)
        {
            var forced = faults.FirstOrDefault(f => f.Kind == FaultKind.Exception) is { } ex ? (byte?)ex.Parameter : null;
            var reply = device.Process(pdu, broadcast: false, forced);
            responsePdu = reply.ResponsePdu;
            note = reply.Note;
            var behaviour = device.Profile.Link;
            var jitter = behaviour.ReplyDelayJitterMs > 0 ? _random.Next(behaviour.ReplyDelayJitterMs + 1) : 0;
            delay = TimeSpan.FromMilliseconds(behaviour.ReplyDelayMs + jitter);
        }
        else if (framing == FramingMode.Tcp && UnknownUnit != UnknownUnitPolicy.Ignore)
        {
            var code = UnknownUnit == UnknownUnitPolicy.GatewayPathUnavailable
                ? ExceptionCode.GatewayPathUnavailable
                : ExceptionCode.GatewayTargetDeviceFailedToRespond;
            responsePdu = [(byte)(pdu[0] | FunctionCodeInfo.ExceptionFlag), (byte)code];
            note = $"Unit {frame.UnitId} isn't simulated.";
        }
        else
        {
            Raise(activity with { Note = $"Unit {frame.UnitId} isn't simulated; ignored." });
            return NoReply;
        }

        if (responsePdu is null)
        {
            Raise(activity with { Faults = faults, Note = note });
            return NoReply;
        }

        var plan = BuildReply(responsePdu, frame.UnitId, frame.TransactionId, framing, faults, delay, canClose, out var faultNote);
        Raise(activity with
        {
            ResponsePdu = responsePdu,
            ResponseAdu = plan.Steps.Count > 0 ? [.. plan.Steps.SelectMany(s => s.Data)] : null,
            Faults = faults,
            Note = Join(note, faultNote),
        });
        return plan;
    }

    private static string? Join(string? a, string? b) => a is null ? b : b is null ? a : $"{a} {b}";

    /// <summary>Encodes the reply ADU and applies the frame-level faults.</summary>
    internal static ReplyPlan BuildReply(byte[] responsePdu, byte unitId, ushort? transactionId, FramingMode framing,
        IReadOnlyList<FaultRule> faults, TimeSpan delay, bool canClose, out string? note)
    {
        note = null;
        FaultRule? Get(FaultKind k) => faults.FirstOrDefault(f => f.Kind == k);
        var notes = new List<string>();

        if (Get(FaultKind.Drop) is not null)
        {
            note = "Reply dropped (fault).";
            return NoReply;
        }
        if (Get(FaultKind.CloseConnection) is not null)
        {
            note = canClose ? "Connection closed instead of replying (fault)." : "Reply dropped (close fault on a link that can't be closed).";
            return new ReplyPlan([], canClose);
        }

        var pdu = (byte[])responsePdu.Clone();
        if (Get(FaultKind.WrongByteCount) is not null && !ApplyWrongByteCount(pdu))
            notes.Add("byte-count fault doesn't apply to this reply.");

        var unit = Get(FaultKind.WrongUnitId) is not null ? (byte)(unitId == 0xFF ? 0xFE : unitId + 1) : unitId;
        var tid = transactionId ?? 0;
        if (Get(FaultKind.WrongTransactionId) is not null) tid = unchecked((ushort)(tid + 1));

        var adu = framing switch
        {
            FramingMode.Rtu => RtuAdu.Encode(unit, pdu),
            FramingMode.Ascii => AsciiAdu.Encode(unit, pdu),
            _ => TcpAdu.Encode(tid, unit, pdu),
        };

        if (Get(FaultKind.WrongMbapLength) is { } lengthFault)
        {
            if (framing == FramingMode.Tcp)
            {
                var length = (ushort)((adu[4] << 8 | adu[5]) + lengthFault.Parameter);
                adu[4] = (byte)(length >> 8);
                adu[5] = (byte)length;
            }
            else notes.Add("mbap-length fault doesn't apply to serial framing.");
        }

        if (Get(FaultKind.BadChecksum) is not null)
        {
            switch (framing)
            {
                case FramingMode.Rtu: adu[^1] ^= 0xFF; break;
                case FramingMode.Ascii: adu[^3] = adu[^3] == (byte)'0' ? (byte)'1' : (byte)'0'; break; // low LRC digit
                default: notes.Add("MBAP frames have no checksum; crc fault ignored."); break;
            }
        }

        if (Get(FaultKind.Truncate) is { } truncate)
            adu = adu[..^Math.Clamp(truncate.Parameter, 1, adu.Length - 1)];

        if (Get(FaultKind.Delay) is { } d) delay += TimeSpan.FromMilliseconds(d.Parameter);

        var steps = new List<(TimeSpan, byte[])>();
        if (Get(FaultKind.InterCharacterGap) is { } gap && adu.Length > 1)
        {
            var half = adu.Length / 2;
            steps.Add((delay, adu[..half]));
            steps.Add((TimeSpan.FromMilliseconds(gap.Parameter), adu[half..]));
        }
        else steps.Add((delay, adu));

        if (Get(FaultKind.ReplyTwice) is not null)
        {
            var copy = steps.Select((s, i) => (i == 0 ? TimeSpan.FromMilliseconds(10) : s.Item1, s.Item2)).ToList();
            steps.AddRange(copy);
        }

        note = notes.Count > 0 ? string.Join(' ', notes) : null;
        return new ReplyPlan(steps, false);
    }

    private static bool ApplyWrongByteCount(byte[] pdu)
    {
        if ((pdu[0] & FunctionCodeInfo.ExceptionFlag) != 0 || pdu.Length < 2) return false;
        switch (pdu[0])
        {
            case 0x01 or 0x02 or 0x03 or 0x04 or 0x0C or 0x11 or 0x14 or 0x17:
                pdu[1]++;
                return true;
            case 0x18 when pdu.Length >= 3:
                pdu[2]++;
                return true;
            default:
                return false;
        }
    }

    private void Raise(SimulatorActivity a) => Activity?.Invoke(a);

    // ---------------- links ----------------

    private static IFrameParser NewParser(FramingMode framing, SerialTiming? timing) => framing switch
    {
        FramingMode.Rtu => new RtuStreamParser(timing, RtuSplitMode.Content, FrameDirection.Request),
        FramingMode.Ascii => new AsciiStreamParser(FrameDirection.Request),
        _ => new MbapStreamParser(FrameDirection.Request),
    };

    /// <summary>
    /// Serves requests arriving on one link (a serial port, or one accepted TCP connection) until the
    /// link closes or <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(IModbusTransport link, FramingMode framing, SerialTiming? timing = null, CancellationToken ct = default)
    {
        var parser = NewParser(framing, timing);
        var canClose = link is TcpServerConnection;
        var name = link.Description;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReceivedChunk chunk;
                if (parser is RtuStreamParser rtu && timing is not null)
                {
                    // Poll so a partial frame followed by silence is reported promptly.
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromMilliseconds(50));
                    try
                    {
                        chunk = await link.ReceiveAsync(idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (await ProcessAsync(rtu.CheckIdle(MonotonicClock.NowUs)).ConfigureAwait(false)) return;
                        continue;
                    }
                }
                else chunk = await link.ReceiveAsync(ct).ConfigureAwait(false);

                var events = new List<FramingEvent>(parser.Feed(chunk.Data, chunk.TimestampUs));
                if (link.IsDatagram) events.AddRange(parser.Flush(chunk.TimestampUs));
                if (await ProcessAsync(events).ConfigureAwait(false)) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (TransportClosedException) { }

        // Returns true when the link was closed by a fault.
        async Task<bool> ProcessAsync(IReadOnlyList<FramingEvent> events)
        {
            foreach (var ev in events)
            {
                if (ev is FramingError err)
                {
                    if (err.Kind is FramingErrorKind.CrcError or FramingErrorKind.LrcError)
                        foreach (var d in _devices.Values) d.ObserveCommunicationError();
                    Raise(new SimulatorActivity(ActivityKind.FramingError, err.TimestampUs, name)
                    {
                        RequestAdu = err.Bytes,
                        Note = $"{err.Kind}: {err.Message}",
                    });
                    continue;
                }
                if (ev is not FrameReceived { Frame: var frame }) continue;

                var plan = Handle(frame, framing, name, canClose);
                foreach (var (delay, data) in plan.Steps)
                {
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                    await link.SendAsync(data, ct).ConfigureAwait(false);
                }
                if (plan.Close)
                {
                    await link.CloseAsync().ConfigureAwait(false);
                    return true;
                }
                if (parser is AsciiStreamParser ascii && _devices.TryGetValue(frame.UnitId, out var dev))
                    ascii.LineFeed = dev.AsciiDelimiter; // FC 08/03 changes the input delimiter [MB-SL]
            }
            return false;
        }
    }

    /// <summary>Serves an already-created link, e.g. a serial port or an in-memory pipe in tests. Opens it if needed.</summary>
    public async Task<SimulatorEndpoint> StartAsync(IModbusTransport link, FramingMode framing, SerialTiming? timing = null)
    {
        if (!link.IsOpen) await link.OpenAsync().ConfigureAwait(false);
        var cts = new CancellationTokenSource();
        var run = Task.Run(() => RunAsync(link, framing, timing, cts.Token));
        return new SimulatorEndpoint($"{link.Description} ({framing} framing)", null, run, cts, () => link.CloseAsync());
    }

    /// <summary>Opens a serial port and serves it. Timing follows [MB-SL] for the port's baud rate.</summary>
    public Task<SimulatorEndpoint> StartSerialAsync(SerialSettings settings, FramingMode framing = FramingMode.Rtu)
    {
        if (framing == FramingMode.Tcp) throw new ArgumentException("MBAP framing isn't used on serial lines.", nameof(framing));
        return StartAsync(new SerialTransport(settings), framing, SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter));
    }

    /// <summary>Listens for TCP masters. Each connection is served independently; all share the same devices.</summary>
    public SimulatorEndpoint StartTcp(IPEndPoint endPoint, FramingMode framing = FramingMode.Tcp)
    {
        var listener = new TcpListener(endPoint);
        listener.Start();
        var local = (IPEndPoint)listener.LocalEndpoint;
        var cts = new CancellationTokenSource();
        var connections = new ConcurrentDictionary<TcpServerConnection, Task>();
        var name = $"TCP {local}";

        async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    var conn = new TcpServerConnection(client);
                    Raise(new SimulatorActivity(ActivityKind.Connected, MonotonicClock.NowUs, conn.Description));
                    connections[conn] = Task.Run(async () =>
                    {
                        await RunAsync(conn, framing, null, cts.Token).ConfigureAwait(false);
                        await conn.DisposeAsync().ConfigureAwait(false);
                        connections.TryRemove(conn, out _);
                        Raise(new SimulatorActivity(ActivityKind.Disconnected, MonotonicClock.NowUs, conn.Description));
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
        }

        return new SimulatorEndpoint($"{name} ({framing} framing)", local, AcceptLoopAsync(), cts, CleanupAsync);
    }

    /// <summary>Serves Modbus over UDP: each datagram is one request, and the reply goes back to its sender.</summary>
    public SimulatorEndpoint StartUdp(IPEndPoint endPoint, FramingMode framing = FramingMode.Tcp)
    {
        var udp = new UdpClient(endPoint);
        var local = (IPEndPoint)udp.Client.LocalEndPoint!;
        var cts = new CancellationTokenSource();
        var name = $"UDP {local}";

        async Task LoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult dgram;
                try
                {
                    dgram = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    continue; // ICMP port unreachable from an earlier reply
                }
                catch (Exception) when (cts.IsCancellationRequested)
                {
                    return;
                }

                var now = MonotonicClock.NowUs;
                var parser = NewParser(framing, null);
                var events = new List<FramingEvent>(parser.Feed(dgram.Buffer, now));
                events.AddRange(parser.Flush(now));
                var peer = $"UDP {dgram.RemoteEndPoint}";
                foreach (var ev in events)
                {
                    if (ev is FramingError err)
                    {
                        Raise(new SimulatorActivity(ActivityKind.FramingError, now, peer) { RequestAdu = err.Bytes, Note = $"{err.Kind}: {err.Message}" });
                        continue;
                    }
                    if (ev is not FrameReceived { Frame: var frame }) continue;
                    var plan = Handle(frame, framing, peer, canClose: false);
                    try
                    {
                        foreach (var (delay, data) in plan.Steps)
                        {
                            if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                            await udp.SendAsync(data, dgram.RemoteEndPoint, cts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception) when (cts.IsCancellationRequested)
                    {
                        return;
                    }
                }
            }
        }

        return new SimulatorEndpoint($"{name} ({framing} framing)", local, Task.Run(LoopAsync), cts, () =>
        {
            udp.Dispose();
            return Task.CompletedTask;
        });
    }
}
