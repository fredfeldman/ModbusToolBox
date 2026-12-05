using System.Diagnostics;
using System.Globalization;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Testing;

public sealed record ComplianceOptions
{
    public byte Unit { get; init; } = 1;

    /// <summary>An address the device is known to answer, in <see cref="Table"/>.</summary>
    public ushort Address { get; init; }

    /// <summary>Holding (FC 03) or input registers (FC 04): which the device's known-good address is in.</summary>
    public DataTable Table { get; init; } = DataTable.HoldingRegisters;

    /// <summary>An address that isn't in the device's map, to check exception 02. Skipped when absent.</summary>
    public ushort? UnmappedAddress { get; init; }

    /// <summary>
    /// Allow checks that write: the register at <see cref="Address"/> is read and written back with the
    /// same value (FC 06 and FC 16 echo), and malformed writes that a compliant device must refuse.
    /// </summary>
    public bool AllowWrites { get; init; }

    /// <summary>Requests timed for the reply-time check.</summary>
    public int TimingSamples { get; init; } = 20;

    /// <summary>Slowest acceptable reply; the master's response timeout when absent.</summary>
    public TimeSpan? MaxReplyTime { get; init; }

    /// <summary>How long to listen for a reply that must not come (bad CRC, broadcast) or for a second copy of a reply.</summary>
    public TimeSpan? SilenceWindow { get; init; }
}

/// <summary>
/// Built-in compliance check (PLAN.md §3.8): exception codes for a bad function, address and quantity;
/// the [MB-AP] quantity limits; one reply per request; silence on bad CRC/LRC and on broadcast reads
/// [MB-SL]; MBAP transaction and Unit ID echo [MB-TCP]; reply time. Reads only, unless
/// <see cref="ComplianceOptions.AllowWrites"/> is set, and then only writes back the value it read.
/// </summary>
public sealed class ComplianceCheck
{
    /// <summary>A public function code that [MB-AP] leaves unassigned, so a device must answer exception 01.</summary>
    public const byte UnassignedFunction = 0x37;

    private readonly ModbusMaster _master;
    private readonly ComplianceOptions _o;
    private readonly List<TestCaseResult> _results = [];
    private readonly Action<TestCaseResult>? _progress;
    private readonly Stopwatch _clock = new();
    private readonly FunctionCode _readFc;
    private bool IsSerialFraming => _master.Framing != FramingMode.Tcp;
    private TimeSpan Window => _o.SilenceWindow ?? TimeSpan.FromMilliseconds(Math.Min(500, _master.Options.ResponseTimeout.TotalMilliseconds));

    private ComplianceCheck(ModbusMaster master, ComplianceOptions options, Action<TestCaseResult>? progress)
    {
        _master = master;
        _o = options;
        _progress = progress;
        _readFc = options.Table == DataTable.InputRegisters ? FunctionCode.ReadInputRegisters : FunctionCode.ReadHoldingRegisters;
        if (options.Table is not (DataTable.HoldingRegisters or DataTable.InputRegisters))
            throw new ArgumentException("The known-good address must be in holding or input registers.", nameof(options));
    }

    public static async Task<TestReport> RunAsync(ModbusMaster master, ComplianceOptions? options = null,
        Action<TestCaseResult>? progress = null, CancellationToken ct = default)
    {
        var check = new ComplianceCheck(master, options ?? new ComplianceOptions(), progress);
        var started = DateTimeOffset.Now;
        check._clock.Start();
        var notes = new List<string>();
        var cancelled = false;
        try
        {
            await check.RunAllAsync(notes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        return new TestReport
        {
            Name = "Modbus compliance check",
            Kind = "compliance",
            Target = $"{master.Transport.Description}, {master.Framing} framing, unit {check._o.Unit}",
            Started = started,
            Duration = check._clock.Elapsed,
            Cases = check._results,
            Notes = notes,
            Cancelled = cancelled,
        };
    }

    private async Task RunAllAsync(List<string> notes, CancellationToken ct)
    {
        var unit = _o.Unit;
        var basic = await Case("Basic", $"Reads {TableText} {_o.Address}", "[MB-AP] §6.3/§6.4", async () =>
        {
            var t = await Read(_o.Address, 1, ct);
            return t.IsSuccess ? Pass($"Answered in {Ms(t)}") : Fail($"Expected a normal reply, got {Describe(t)}", t);
        });
        if (basic.Status != TestStatus.Passed)
        {
            notes.Add("The device doesn't answer a plain read, so the other checks were skipped. Check the link, the unit and the address.");
            foreach (var name in new[] { "One reply per request", "Exceptions", "Framing", "Timing" })
                Add(new TestCaseResult { Name = name, Group = "Skipped", Status = TestStatus.Skipped, Message = "The basic read failed." });
            return;
        }

        await Case("Basic", "One reply per request", null, async () =>
        {
            var t = await Read(_o.Address, 1, ct);
            if (!t.IsSuccess) return Fail($"Got {Describe(t)}", t);
            var extra = await ListenAsync(Window, ct);
            return extra.Bytes == 0 ? Pass($"Nothing more within {Window.TotalMilliseconds:0} ms")
                : Fail($"{extra.Bytes} more byte(s) arrived after the reply: {Summarise(extra.Events)}");
        });

        await Case("Basic", $"Reads the maximum quantity (125 registers)", "[MB-AP] §6.3", async () =>
        {
            var t = await Read(_o.Address, ModbusLimits.MaxReadRegisters, ct);
            if (t.Response is ReadRegistersResponse { Values.Length: 125 }) return Pass($"125 registers in {Ms(t)}");
            if (t.Response is ExceptionResponse { Code: ExceptionCode.IllegalDataAddress })
                return Skip($"The map ends before {_o.Address}+125 (exception 02); use an address with 125 registers after it to check this.");
            return Fail($"[MB-AP] allows 1–125 registers per read; got {Describe(t)}", t);
        });

        // ---- exception codes ----
        await ExpectException("Unassigned function code 0x37 → exception 01", "[MB-AP] §7", ExceptionCode.IllegalFunction,
            () => _master.ExecuteAsync(unit, new RawRequest(UnassignedFunction, [0, 0, 0, 1]), ct));
        await ExpectException("Read quantity 0 → exception 03", "[MB-AP] §6.3", ExceptionCode.IllegalDataValue,
            () => Read(_o.Address, 0, ct));
        await ExpectException("Read quantity 126 → exception 03", "[MB-AP] §6.3", ExceptionCode.IllegalDataValue,
            () => Read(_o.Address, ModbusLimits.MaxReadRegisters + 1, ct));
        await ExpectException("Start + quantity past 65535 → exception 02", "[MB-AP] §6.3", ExceptionCode.IllegalDataAddress,
            () => Read(0xFFFF, 2, ct));
        await Case("Exceptions", "Coil read quantity 2001 → exception 03", "[MB-AP] §6.1", async () =>
        {
            var t = await _master.ExecuteAsync(unit, new ReadBitsRequest(FunctionCode.ReadCoils, 0, ModbusLimits.MaxReadBits + 1), ct);
            if (t.Response is ExceptionResponse { Code: ExceptionCode.IllegalFunction }) return Skip("The device doesn't support FC 01 (exception 01).");
            return IsException(t, ExceptionCode.IllegalDataValue);
        });
        if (_o.UnmappedAddress is { } bad)
            await ExpectException($"Unmapped address {bad} → exception 02", "[MB-AP] §7", ExceptionCode.IllegalDataAddress, () => Read(bad, 1, ct));
        else
            Add(new TestCaseResult { Name = "Unmapped address → exception 02", Group = "Exceptions", Status = TestStatus.Skipped, Message = "Give an address outside the map to check this." });

        // ---- writes (opt-in) ----
        var before = _o.AllowWrites && _o.Table == DataTable.HoldingRegisters ? await Read(_o.Address, 1, ct) : null;
        if (before is not null && before.Response is not ReadRegistersResponse { Values.Length: > 0 })
        {
            // Writing back needs the current value; never write a made-up one.
            Add(new TestCaseResult { Name = "Write checks", Group = "Writes", Status = TestStatus.Skipped,
                Message = $"Reading the value to write back got {Describe(before)}, so nothing was written." });
        }
        else if (before?.Response is ReadRegistersResponse current)
        {
            var value = current.Values[0];
            await Case("Writes", $"FC 06 echoes the request (writes back {value})", "[MB-AP] §6.6", async () =>
            {
                var t = await _master.ExecuteAsync(unit, new WriteSingleRegisterRequest(_o.Address, value), ct);
                return t.Response is WriteSingleRegisterResponse w && w.Address == _o.Address && w.Value == value
                    ? Pass($"Echoed in {Ms(t)}") : Fail($"Expected an echo of address {_o.Address} value {value}, got {Describe(t)}", t);
            });
            await Case("Writes", $"FC 16 answers start and quantity (writes back {value})", "[MB-AP] §6.12", async () =>
            {
                var t = await _master.ExecuteAsync(unit, new WriteMultipleRegistersRequest(_o.Address, [value]), ct);
                if (t.Response is ExceptionResponse { Code: ExceptionCode.IllegalFunction }) return Skip("The device doesn't support FC 16.");
                return t.Response is WriteMultipleRegistersResponse w && w.StartAddress == _o.Address && w.Quantity == 1
                    ? Pass($"Answered in {Ms(t)}") : Fail($"Expected start {_o.Address} quantity 1, got {Describe(t)}", t);
            });
            await Case("Writes", "FC 16 byte count that doesn't match the quantity → exception 03", "[MB-AP] §6.12", async () =>
            {
                var t = await _master.ExecuteAsync(unit, new RawRequest(0x10, [(byte)(_o.Address >> 8), (byte)_o.Address, 0, 1, 3, (byte)(value >> 8), (byte)value, 0]), ct);
                if (t.Response is ExceptionResponse { Code: ExceptionCode.IllegalFunction }) return Skip("The device doesn't support FC 16.");
                return IsException(t, ExceptionCode.IllegalDataValue);
            });
            await Case("Writes", "FC 05 value other than FF00/0000 → exception 03", "[MB-AP] §6.5", async () =>
            {
                var t = await _master.ExecuteAsync(unit, new WriteSingleCoilRequest(_o.Address, 0x1234), ct);
                if (t.Response is ExceptionResponse { Code: ExceptionCode.IllegalFunction or ExceptionCode.IllegalDataAddress } e)
                    return Skip($"The device doesn't have coil {_o.Address} (exception {(byte)e.Code:X2}).");
                return IsException(t, ExceptionCode.IllegalDataValue);
            });
        }
        else
        {
            Add(new TestCaseResult { Name = "Write checks", Group = "Writes", Status = TestStatus.Skipped,
                Message = _o.AllowWrites ? "Writes need a holding-register address." : "Not allowed; enable writes to check FC 06/16 echo and malformed writes (it only writes back the value it read)." });
        }

        // ---- framing ----
        if (IsSerialFraming)
        {
            await Case("Framing", $"Silent on a bad {(_master.Framing == FramingMode.Ascii ? "LRC" : "CRC")}", "[MB-SL] §2.5", async () =>
            {
                var adu = Encode(unit, ReadPdu(_o.Address, 1));
                if (_master.Framing == FramingMode.Ascii) adu[^4] = (byte)(adu[^4] == (byte)'0' ? '1' : '0'); // LRC's first hex digit
                else adu[^1] ^= 0xFF;
                var heard = await ExchangeAsync(adu, _master.Options.ResponseTimeout, ct);
                if (heard.Bytes > 0) return Fail($"The device answered a frame with a bad checksum: {Summarise(heard.Events)}");
                var after = await Read(_o.Address, 1, ct);
                return after.IsSuccess ? Pass("No reply, and the next good request was answered")
                    : Fail($"Silent as required, but the next good request got {Describe(after)}", after);
            });
            await Case("Framing", "Silent on a broadcast read (address 0)", "[MB-SL] §2.1", async () =>
            {
                var heard = await ExchangeAsync(Encode(0, ReadPdu(_o.Address, 1)), _master.Options.ResponseTimeout, ct);
                return heard.Bytes == 0 ? Pass("No reply") : Fail($"Something answered a broadcast: {Summarise(heard.Events)}");
            });
        }
        else
        {
            await Case("Framing", "Echoes the MBAP transaction ID, protocol ID and Unit ID", "[MB-TCP] §3.1.3", async () =>
            {
                const ushort tid = 0xA5C3;
                var heard = await ExchangeAsync(TcpAdu.Encode(tid, unit, ReadPdu(_o.Address, 1)), _master.Options.ResponseTimeout, ct, stopAfterFrames: 1);
                var frame = heard.Events.OfType<FrameReceived>().Select(f => f.Frame).FirstOrDefault();
                if (frame is null) return Fail($"No reply to a read with transaction ID 0x{tid:X4}{(heard.Bytes > 0 ? ": " + Summarise(heard.Events) : "")}");
                var problems = new List<string>();
                if (frame.TransactionId != tid) problems.Add($"transaction ID 0x{frame.TransactionId:X4}, sent 0x{tid:X4}");
                if (frame.UnitId != unit) problems.Add($"Unit ID {frame.UnitId}, sent {unit}");
                if (frame.Raw.Length >= 4 && (frame.Raw[2] | frame.Raw[3]) != 0) problems.Add($"protocol ID {(frame.Raw[2] << 8) | frame.Raw[3]}, must be 0");
                return problems.Count == 0 ? Pass("All three echoed") : Fail("Reply has " + string.Join(", ", problems), details: [$"RX {TestSequenceRunner.Hex(frame.Raw)}"]);
            });
            await Case("Framing", "Answers two requests sent back to back", "[MB-TCP] §4.1", async () =>
            {
                byte[] both = [.. TcpAdu.Encode(0x1001, unit, ReadPdu(_o.Address, 1)), .. TcpAdu.Encode(0x1002, unit, ReadPdu(_o.Address, 1))];
                var heard = await ExchangeAsync(both, _master.Options.ResponseTimeout, ct, stopAfterFrames: 2);
                var tids = heard.Events.OfType<FrameReceived>().Select(f => f.Frame.TransactionId).ToList();
                return tids.Contains((ushort)0x1001) && tids.Contains((ushort)0x1002) ? Pass("Both answered")
                    : Fail($"Answered {(tids.Count == 0 ? "neither" : string.Join(", ", tids.Select(t => $"0x{t:X4}")))} of 0x1001 and 0x1002");
            });
        }

        // ---- timing ----
        await Case("Timing", $"Reply time over {_o.TimingSamples} reads", null, async () =>
        {
            var times = new List<double>();
            for (var i = 0; i < Math.Max(1, _o.TimingSamples); i++)
            {
                var t = await Read(_o.Address, 1, ct);
                if (!t.IsSuccess) return Fail($"Read {i + 1} got {Describe(t)}", t);
                times.Add(t.RoundTrip!.Value.TotalMilliseconds);
            }
            var limit = (_o.MaxReplyTime ?? _master.Options.ResponseTimeout).TotalMilliseconds;
            var text = string.Create(CultureInfo.InvariantCulture, $"min {times.Min():0.0} / avg {times.Average():0.0} / max {times.Max():0.0} ms");
            notes.Add($"Reply time: {text}.");
            return times.Max() <= limit ? Pass(text) : Fail(string.Create(CultureInfo.InvariantCulture, $"{text}; limit {limit:0} ms"));
        });
    }

    // ---------------- helpers ----------------

    private string TableText => _o.Table == DataTable.InputRegisters ? "input register" : "holding register";

    private byte[] ReadPdu(ushort start, ushort count) => new ReadRegistersRequest(_readFc, start, count).ToPdu();

    private Task<ModbusTransaction> Read(ushort start, int count, CancellationToken ct) =>
        _master.ExecuteAsync(_o.Unit, new ReadRegistersRequest(_readFc, start, (ushort)count), ct);

    private byte[] Encode(byte unit, byte[] pdu) => _master.Framing == FramingMode.Ascii ? AsciiAdu.Encode(unit, pdu) : RtuAdu.Encode(unit, pdu);

    private Task ExpectException(string name, string spec, ExceptionCode code, Func<Task<ModbusTransaction>> send) =>
        Case("Exceptions", name, spec, async () => IsException(await send(), code));

    private static Outcome IsException(ModbusTransaction t, ExceptionCode code) =>
        t.Response is ExceptionResponse e && e.Code == code
            ? Pass($"Exception {(byte)code:X2} {code}")
            : Fail($"Expected exception {(byte)code:X2} {code}, got {Describe(t)}", t);

    private sealed record Outcome(TestStatus Status, string Message, IReadOnlyList<string> Details);

    private static Outcome Pass(string message) => new(TestStatus.Passed, message, []);
    private static Outcome Skip(string message) => new(TestStatus.Skipped, message, []);

    private static Outcome Fail(string message, ModbusTransaction? t = null, IReadOnlyList<string>? details = null) =>
        new(TestStatus.Failed, message, details ?? (t is null ? [] :
            [$"TX {TestSequenceRunner.Hex(t.RequestAdu)}", .. t.ResponseAdu is { } rx ? [$"RX {TestSequenceRunner.Hex(rx)}"] : Array.Empty<string>(),
             .. t.OtherEvents.Select(e => e switch { FramingError f => $"Framing: {f.Message}", FrameReceived r => $"Other frame: {TestSequenceRunner.Hex(r.Frame.Raw)}", _ => e.ToString() })]));

    private async Task<TestCaseResult> Case(string group, string name, string? spec, Func<Task<Outcome>> body)
    {
        var start = _clock.Elapsed;
        Outcome o;
        try
        {
            o = await body().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TransportClosedException or IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            o = new Outcome(TestStatus.Error, $"Link error: {ex.Message}", []);
        }
        var r = new TestCaseResult { Name = name, Group = group, SpecRef = spec, Status = o.Status, Message = o.Message, Details = o.Details, Duration = _clock.Elapsed - start };
        Add(r);
        return r;
    }

    private void Add(TestCaseResult r)
    {
        _results.Add(r);
        _progress?.Invoke(r);
    }

    private static string Ms(ModbusTransaction t) => t.RoundTrip is { } rt ? $"{rt.TotalMilliseconds:0.0} ms" : "?";

    private static string Describe(ModbusTransaction t) => t.Outcome switch
    {
        TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse e => $"exception {(byte)e.Code:X2} {e.Code}",
        TransactionOutcome.Success => $"a normal reply ({t.Response!.GetType().Name.Replace("Response", "")})",
        TransactionOutcome.Timeout when t.OtherEvents.Count > 0 => $"no valid reply ({Summarise(t.OtherEvents)})",
        TransactionOutcome.Timeout => "no reply",
        TransactionOutcome.InvalidResponse => $"an invalid reply: {t.Error}",
        TransactionOutcome.TransportError => $"a link error: {t.Error}",
        _ => t.Outcome.ToString(),
    };

    private static string Summarise(IReadOnlyList<FramingEvent> events) =>
        events.Count == 0 ? "bytes that didn't form a frame" :
        string.Join("; ", events.Take(3).Select(e => e switch
        {
            FrameReceived f => $"frame {TestSequenceRunner.Hex(f.Frame.Raw)}",
            FramingError f => f.Message,
            _ => e.ToString(),
        }));

    private readonly record struct Heard(int Bytes, IReadOnlyList<FramingEvent> Events);

    /// <summary>Sends raw bytes on the master's link and collects whatever comes back within the window.</summary>
    private async Task<Heard> ExchangeAsync(byte[] adu, TimeSpan window, CancellationToken ct, int stopAfterFrames = int.MaxValue)
    {
        var transport = _master.Transport;
        if (!transport.IsOpen) await transport.OpenAsync(ct).ConfigureAwait(false);
        transport.DiscardInput();
        await transport.SendAsync(adu, ct).ConfigureAwait(false);
        return await CollectAsync(window, stopAfterFrames, ct).ConfigureAwait(false);
    }

    /// <summary>Listens without sending.</summary>
    private Task<Heard> ListenAsync(TimeSpan window, CancellationToken ct) => CollectAsync(window, int.MaxValue, ct);

    private async Task<Heard> CollectAsync(TimeSpan window, int stopAfterFrames, CancellationToken ct)
    {
        IFrameParser parser = _master.Framing switch
        {
            FramingMode.Rtu => new RtuStreamParser(_master.Options.SerialTiming, RtuSplitMode.Content, FrameDirection.Response),
            FramingMode.Ascii => new AsciiStreamParser(FrameDirection.Response),
            _ => new MbapStreamParser(FrameDirection.Response),
        };
        var events = new List<FramingEvent>();
        var bytes = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(window);
        try
        {
            while (events.OfType<FrameReceived>().Count() < stopAfterFrames)
            {
                var chunk = await _master.Transport.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                bytes += chunk.Data.Length;
                events.AddRange(parser.Feed(chunk.Data, chunk.TimestampUs));
                if (_master.Transport.IsDatagram) events.AddRange(parser.Flush(chunk.TimestampUs));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        events.AddRange(parser.Flush(MonotonicClock.NowUs));
        return new Heard(bytes, events);
    }
}
