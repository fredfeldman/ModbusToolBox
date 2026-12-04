using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine;

/// <summary>How frames are wrapped on the link, independent of the physical transport.</summary>
public enum FramingMode
{
    /// <summary>RTU: address + PDU + CRC [MB-SL]. Also "RTU over TCP/UDP" when used on a network transport.</summary>
    Rtu,
    /// <summary>ASCII: ':' hex LRC CR LF [MB-SL].</summary>
    Ascii,
    /// <summary>MBAP header [MB-TCP]. Normally on TCP; also used on UDP.</summary>
    Tcp,
}

public sealed record MasterOptions
{
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Extra attempts after a timeout, bad reply or link failure.</summary>
    public int Retries { get; init; }

    /// <summary>Wait after a serial broadcast so slaves can act on it ([MB-SL] turnaround delay, typically 100–200 ms).</summary>
    public TimeSpan BroadcastTurnaround { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Minimum quiet time between the end of one transaction and the next request.</summary>
    public TimeSpan DelayBetweenRequests { get; init; }

    /// <summary>Serial timing for RTU gap detection; null on network links.</summary>
    public SerialTiming? SerialTiming { get; init; }
}

public enum TransactionOutcome
{
    Success,
    /// <summary>The device answered with an exception response [MB-AP] §7.</summary>
    ExceptionResponse,
    /// <summary>No matching reply in time.</summary>
    Timeout,
    /// <summary>A matching reply arrived but didn't decode.</summary>
    InvalidResponse,
    /// <summary>No reply is defined: serial broadcast, or FC 08 Force Listen Only Mode.</summary>
    NoResponseExpected,
    /// <summary>The link failed or closed.</summary>
    TransportError,
}

public enum TrafficDirection { Sent, Received }

/// <summary>Raw bytes on the link, for trace output.</summary>
public sealed record TrafficEntry(TrafficDirection Direction, byte[] Data, long TimestampUs);

/// <summary>Everything about one request: what was sent, what came back and how long it took.</summary>
public sealed record ModbusTransaction
{
    public required byte UnitId { get; init; }
    public required ModbusRequest Request { get; init; }
    public required TransactionOutcome Outcome { get; init; }
    public ModbusResponse? Response { get; init; }
    public required byte[] RequestAdu { get; init; }
    public byte[]? ResponseAdu { get; init; }
    public ushort? TransactionId { get; init; }
    public long SentUs { get; init; }
    public long? ReceivedUs { get; init; }
    public int Attempts { get; init; }
    public string? Error { get; init; }

    /// <summary>Frames that didn't match the request and framing errors seen while waiting.</summary>
    public IReadOnlyList<FramingEvent> OtherEvents { get; init; } = [];

    /// <summary>From the end of sending the request to receipt of the reply's first chunk.</summary>
    public TimeSpan? RoundTrip => ReceivedUs is { } r ? TimeSpan.FromMicroseconds(r - SentUs) : null;

    public bool IsSuccess => Outcome == TransactionOutcome.Success;
}

/// <summary>Thrown by the convenience methods when a transaction doesn't succeed.</summary>
public sealed class ModbusTransactionException(ModbusTransaction transaction)
    : Exception(Describe(transaction))
{
    public ModbusTransaction Transaction { get; } = transaction;

    private static string Describe(ModbusTransaction t) => t.Outcome switch
    {
        TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse e =>
            $"Device {t.UnitId} returned exception {(byte)e.Code:X2} {e.Code} for {e.Function}.",
        _ => $"{t.Outcome}: {t.Error ?? "no detail"}",
    };
}

/// <summary>
/// Modbus master (client). One request at a time; replies are matched by unit address (serial)
/// or transaction ID (MBAP) and function code, and anything else seen meanwhile is kept for diagnosis.
/// </summary>
public sealed class ModbusMaster(IModbusTransport transport, FramingMode framing, MasterOptions? options = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ushort _transactionId;
    private long _lastActivityUs;
    private bool _disposed;

    public IModbusTransport Transport { get; } = transport;
    public FramingMode Framing { get; } = framing;
    public MasterOptions Options { get; } = options ?? new MasterOptions();

    /// <summary>Raised for every chunk sent or received.</summary>
    public event Action<TrafficEntry>? Traffic;

    /// <summary>Raised after every <see cref="ExecuteAsync"/>, with the final result (statistics, dashboards).</summary>
    public event Action<ModbusTransaction>? Completed;

    /// <summary>Raised when a <see cref="Completed"/> handler throws; the transaction still returns normally.</summary>
    public event Action<Exception>? HandlerFailed;

    // A listener (log, statistics) that fails must not turn a good transaction into an error or stop a poll loop.
    private void RaiseCompleted(ModbusTransaction t)
    {
        if (Completed is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<ModbusTransaction>>())
        {
            try { handler(t); }
            catch (Exception ex)
            {
                try { HandlerFailed?.Invoke(ex); } catch (Exception) { }
            }
        }
    }

    public async Task<ModbusTransaction> ExecuteAsync(byte unitId, ModbusRequest request, CancellationToken ct = default)
    {
        var pdu = request.ToPdu();
        var isSerialFraming = Framing != FramingMode.Tcp;
        var broadcast = isSerialFraming && unitId == ModbusLimits.BroadcastAddress;
        var noReply = broadcast || request is DiagnosticsRequest { SubFunction: DiagnosticSubFunction.ForceListenOnlyMode };

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var others = new List<FramingEvent>();
            ModbusTransaction? last = null;
            for (var attempt = 1; attempt <= Options.Retries + 1; attempt++)
            {
                last = await AttemptAsync(unitId, request, pdu, noReply, broadcast, attempt, others, ct).ConfigureAwait(false);
                _lastActivityUs = MonotonicClock.NowUs;
                if (last.Outcome is TransactionOutcome.Success or TransactionOutcome.ExceptionResponse or TransactionOutcome.NoResponseExpected)
                    break;
            }
            var done = last! with { OtherEvents = others };
            RaiseCompleted(done);
            return done;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<ModbusTransaction> AttemptAsync(
        byte unitId, ModbusRequest request, byte[] pdu, bool noReply, bool broadcast, int attempt,
        List<FramingEvent> others, CancellationToken ct)
    {
        ushort? tid = Framing == FramingMode.Tcp ? unchecked(++_transactionId) : null;
        var adu = Framing switch
        {
            FramingMode.Rtu => RtuAdu.Encode(unitId, pdu),
            FramingMode.Ascii => AsciiAdu.Encode(unitId, pdu),
            _ => TcpAdu.Encode(tid!.Value, unitId, pdu),
        };
        var result = new ModbusTransaction
        {
            UnitId = unitId,
            Request = request,
            RequestAdu = adu,
            TransactionId = tid,
            Attempts = attempt,
            Outcome = TransactionOutcome.Timeout,
        };

        // Disposed (disconnected) while this transaction waited or retried: don't open the link again.
        if (Volatile.Read(ref _disposed))
            return result with { Outcome = TransactionOutcome.TransportError, Error = $"{Transport.Description} was closed." };
        try
        {
            if (!Transport.IsOpen) await Transport.OpenAsync(ct).ConfigureAwait(false);
            await WaitForQuietAsync(ct).ConfigureAwait(false);
            Transport.DiscardInput();
            await Transport.SendAsync(adu, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TransportClosedException or IOException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException
            or System.Security.Authentication.AuthenticationException)
        {
            await CloseQuietlyAsync().ConfigureAwait(false);
            return result with { Outcome = TransactionOutcome.TransportError, Error = ex.Message };
        }
        var sentUs = MonotonicClock.NowUs;
        Traffic?.Invoke(new TrafficEntry(TrafficDirection.Sent, adu, sentUs));
        result = result with { SentUs = sentUs };

        if (noReply)
        {
            if (broadcast) await Task.Delay(Options.BroadcastTurnaround, ct).ConfigureAwait(false);
            return result with { Outcome = TransactionOutcome.NoResponseExpected };
        }

        IFrameParser parser = Framing switch
        {
            FramingMode.Rtu => new RtuStreamParser(Options.SerialTiming, RtuSplitMode.Content, FrameDirection.Response),
            FramingMode.Ascii => new AsciiStreamParser(FrameDirection.Response),
            _ => new MbapStreamParser(FrameDirection.Response),
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Options.ResponseTimeout);
        long? firstRx = null;
        try
        {
            while (true)
            {
                var chunk = await Transport.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                Traffic?.Invoke(new TrafficEntry(TrafficDirection.Received, chunk.Data, chunk.TimestampUs));
                firstRx ??= chunk.TimestampUs;

                var events = new List<FramingEvent>(parser.Feed(chunk.Data, chunk.TimestampUs));
                if (Transport.IsDatagram) events.AddRange(parser.Flush(chunk.TimestampUs));

                foreach (var ev in events)
                {
                    if (ev is not FrameReceived { Frame: var frame } || !Matches(frame, unitId, tid, request))
                    {
                        others.Add(ev);
                        continue;
                    }
                    var received = result with { ResponseAdu = frame.Raw, ReceivedUs = firstRx };
                    try
                    {
                        var response = ModbusPdu.DecodeResponse(frame.Pdu, request);
                        return received with
                        {
                            Response = response,
                            Outcome = response is ExceptionResponse ? TransactionOutcome.ExceptionResponse : TransactionOutcome.Success,
                        };
                    }
                    catch (ModbusFormatException ex)
                    {
                        return received with { Outcome = TransactionOutcome.InvalidResponse, Error = ex.Message };
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            others.AddRange(parser.Flush(MonotonicClock.NowUs));
            return result with
            {
                Outcome = TransactionOutcome.Timeout,
                ReceivedUs = firstRx,
                Error = firstRx is null
                    ? $"No reply within {Options.ResponseTimeout.TotalMilliseconds:0} ms."
                    : $"Bytes arrived but no valid matching reply within {Options.ResponseTimeout.TotalMilliseconds:0} ms.",
            };
        }
        catch (TransportClosedException ex)
        {
            await CloseQuietlyAsync().ConfigureAwait(false);
            return result with { Outcome = TransactionOutcome.TransportError, Error = ex.Message };
        }
    }

    private bool Matches(ModbusFrame frame, byte unitId, ushort? tid, ModbusRequest request)
    {
        if ((frame.FunctionCode & 0x7F) != (byte)request.Function) return false;
        return Framing == FramingMode.Tcp ? frame.TransactionId == tid : frame.UnitId == unitId;
    }

    private async Task WaitForQuietAsync(CancellationToken ct)
    {
        if (Options.DelayBetweenRequests <= TimeSpan.Zero || _lastActivityUs == 0) return;
        var remainingUs = (long)Options.DelayBetweenRequests.TotalMicroseconds - (MonotonicClock.NowUs - _lastActivityUs);
        if (remainingUs > 0) await Task.Delay(TimeSpan.FromMicroseconds(remainingUs), ct).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync()
    {
        try { await Transport.CloseAsync().ConfigureAwait(false); } catch (Exception) { /* already failing */ }
    }

    // ---- Convenience methods: throw ModbusTransactionException unless the device answered normally ----

    public async Task<bool[]> ReadCoilsAsync(byte unitId, ushort start, ushort count, CancellationToken ct = default) =>
        Expect<ReadBitsResponse>(await ExecuteAsync(unitId, new ReadBitsRequest(FunctionCode.ReadCoils, start, count), ct)).Values;

    public async Task<bool[]> ReadDiscreteInputsAsync(byte unitId, ushort start, ushort count, CancellationToken ct = default) =>
        Expect<ReadBitsResponse>(await ExecuteAsync(unitId, new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, start, count), ct)).Values;

    public async Task<ushort[]> ReadHoldingRegistersAsync(byte unitId, ushort start, ushort count, CancellationToken ct = default) =>
        Expect<ReadRegistersResponse>(await ExecuteAsync(unitId, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, start, count), ct)).Values;

    public async Task<ushort[]> ReadInputRegistersAsync(byte unitId, ushort start, ushort count, CancellationToken ct = default) =>
        Expect<ReadRegistersResponse>(await ExecuteAsync(unitId, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, start, count), ct)).Values;

    public async Task WriteSingleCoilAsync(byte unitId, ushort address, bool value, CancellationToken ct = default) =>
        ExpectWrite(await ExecuteAsync(unitId, WriteSingleCoilRequest.Create(address, value), ct));

    public async Task WriteSingleRegisterAsync(byte unitId, ushort address, ushort value, CancellationToken ct = default) =>
        ExpectWrite(await ExecuteAsync(unitId, new WriteSingleRegisterRequest(address, value), ct));

    public async Task WriteMultipleCoilsAsync(byte unitId, ushort start, bool[] values, CancellationToken ct = default) =>
        ExpectWrite(await ExecuteAsync(unitId, new WriteMultipleCoilsRequest(start, values), ct));

    public async Task WriteMultipleRegistersAsync(byte unitId, ushort start, ushort[] values, CancellationToken ct = default) =>
        ExpectWrite(await ExecuteAsync(unitId, new WriteMultipleRegistersRequest(start, values), ct));

    private static T Expect<T>(ModbusTransaction t) where T : ModbusResponse =>
        t.Response as T ?? throw new ModbusTransactionException(t);

    private static void ExpectWrite(ModbusTransaction t)
    {
        if (t.Outcome is not (TransactionOutcome.Success or TransactionOutcome.NoResponseExpected))
            throw new ModbusTransactionException(t);
    }

    /// <summary>
    /// Closes the link. A transaction still running (a write sent just before disconnecting) ends with a transport
    /// error rather than an exception; the lock isn't disposed under it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // The SemaphoreSlim is left undisposed on purpose: it holds no OS handle, and disposing it under a running
        // or queued transaction would throw from its Release or leave the waiter hanging.
        Volatile.Write(ref _disposed, true);
        await Transport.DisposeAsync().ConfigureAwait(false);
    }
}
