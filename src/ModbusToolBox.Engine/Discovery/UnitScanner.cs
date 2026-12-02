using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Discovery;

public enum UnitScanStatus
{
    /// <summary>A device answered: a normal reply, or any exception other than the gateway ones.</summary>
    Present,
    /// <summary>No reply in time.</summary>
    Absent,
    /// <summary>A gateway answered 0A Gateway Path Unavailable: it has no route for this Unit ID [MB-AP §7].</summary>
    GatewayNoPath,
    /// <summary>A gateway answered 0B Gateway Target Device Failed to Respond: nothing there behind it [MB-AP §7].</summary>
    GatewayNoResponse,
    /// <summary>Bytes came back but no valid frame: likely wrong baud rate, parity or framing, or a bus fault.</summary>
    Garbled,
    /// <summary>The link itself failed (port missing, connection refused).</summary>
    LinkError,
}

public sealed record UnitScanResult(byte Unit, UnitScanStatus Status, string Detail, TimeSpan? RoundTrip = null)
{
    public bool Found => Status == UnitScanStatus.Present;

    public override string ToString() =>
        $"{Unit,3}  {Status,-17} {Detail}" + (RoundTrip is { } rt ? $" ({rt.TotalMilliseconds:0.#} ms)" : "");
}

public sealed record UnitScanReport(IReadOnlyList<UnitScanResult> Results, IReadOnlyList<string> Notes, bool Stopped)
{
    public IEnumerable<UnitScanResult> Found => Results.Where(r => r.Found);
}

/// <summary>
/// Finds which slave addresses (serial, 1–247 [MB-SL]) or Unit IDs (TCP, 0–255 [MB-TCP]) answer. Any reply, including an
/// exception, proves a device is there; gateway exceptions 0A/0B prove the opposite. Requests are reads only.
/// </summary>
public static class UnitScanner
{
    /// <summary>Read one holding register at address 0: the request nearly every device answers, if only with exception 02.</summary>
    public static IReadOnlyList<ModbusRequest> DefaultProbes { get; } =
        [new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1)];

    /// <summary>For devices that stay silent on function codes they don't implement instead of answering exception 01.</summary>
    public static IReadOnlyList<ModbusRequest> ThoroughProbes { get; } =
    [
        new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1),
        new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 0, 1),
        new ReadBitsRequest(FunctionCode.ReadCoils, 0, 1),
        new ReportServerIdRequest(),
    ];

    public static async Task<UnitScanReport> ScanAsync(ModbusMaster master, IEnumerable<byte> units,
        IReadOnlyList<ModbusRequest>? probes = null, Action<UnitScanResult>? progress = null, CancellationToken ct = default)
    {
        probes ??= DefaultProbes;
        var serial = master.Framing != FramingMode.Tcp;
        var results = new List<UnitScanResult>();
        var notes = new List<string>();
        var stopped = false;

        foreach (var unit in units)
        {
            ct.ThrowIfCancellationRequested();
            if (serial && unit == ModbusLimits.BroadcastAddress)
            {
                notes.Add("Address 0 skipped: it is the serial broadcast address and never answers [MB-SL].");
                continue;
            }
            var result = await ProbeUnitAsync(master, unit, probes, ct).ConfigureAwait(false);
            results.Add(result);
            progress?.Invoke(result);
            if (result.Status == UnitScanStatus.LinkError)
            {
                notes.Add($"Stopped at unit {unit}: {result.Detail}");
                stopped = true;
                break;
            }
        }

        var found = results.Count(r => r.Found);
        if (!serial && results.Count >= 3 && found == results.Count)
            notes.Add("Every Unit ID answered: this is a single TCP device that ignores the Unit Identifier, which [MB-TCP] allows. Use 255 or 1.");
        if (serial && results.Count(r => r.Status == UnitScanStatus.Garbled) is > 0 and var garbled)
            notes.Add($"{garbled} address(es) got garbled replies: check baud rate, parity and RTU/ASCII, then termination and biasing [TIA-485].");
        if (found == 0 && !stopped)
            notes.Add(serial
                ? "Nothing answered. Try 'detect' to search baud rates and parity, and check the A/B wiring."
                : "Nothing answered. A gateway may need more time per request: raise the timeout.");
        return new UnitScanReport(results, notes, stopped);
    }

    /// <summary>Tries each probe until one gets an answer.</summary>
    public static async Task<UnitScanResult> ProbeUnitAsync(ModbusMaster master, byte unit, IReadOnlyList<ModbusRequest> probes, CancellationToken ct)
    {
        UnitScanResult? last = null;
        foreach (var probe in probes)
        {
            var t = await master.ExecuteAsync(unit, probe, ct).ConfigureAwait(false);
            last = Classify(t);
            if (last.Status is not (UnitScanStatus.Absent or UnitScanStatus.Garbled)) return last;
        }
        return last ?? new UnitScanResult(unit, UnitScanStatus.Absent, "No probe requests given.");
    }

    public static UnitScanResult Classify(ModbusTransaction t)
    {
        var what = FunctionCodeInfo.Describe((byte)t.Request.Function);
        switch (t.Outcome)
        {
            case TransactionOutcome.Success:
                return new(t.UnitId, UnitScanStatus.Present, $"Answered {what}.", t.RoundTrip);
            case TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse e:
                return e.Code switch
                {
                    ExceptionCode.GatewayPathUnavailable => new(t.UnitId, UnitScanStatus.GatewayNoPath, "Gateway: no path to this Unit ID (exception 0A).", t.RoundTrip),
                    ExceptionCode.GatewayTargetDeviceFailedToRespond => new(t.UnitId, UnitScanStatus.GatewayNoResponse, "Gateway: no device answered behind it (exception 0B).", t.RoundTrip),
                    _ => new(t.UnitId, UnitScanStatus.Present, $"Answered {what} with exception {(byte)e.Code:X2} {e.Code}.", t.RoundTrip),
                };
            case TransactionOutcome.InvalidResponse:
                return new(t.UnitId, UnitScanStatus.Present, $"Replied to {what}, but the reply didn't decode: {t.Error}", t.RoundTrip);
            case TransactionOutcome.TransportError:
                return new(t.UnitId, UnitScanStatus.LinkError, t.Error ?? "Link error.");
            default:
                var errors = t.OtherEvents.OfType<FramingError>().ToList();
                if (errors.Count > 0)
                    return new(t.UnitId, UnitScanStatus.Garbled, $"No valid reply; {errors.Count} framing error(s), e.g. {errors[0].Message}");
                if (t.OtherEvents.OfType<FrameReceived>().FirstOrDefault() is { Frame: var other })
                    return new(t.UnitId, UnitScanStatus.Absent, $"No reply; a frame from address {other.UnitId} arrived instead (another master on the bus?).");
                return new(t.UnitId, UnitScanStatus.Absent, "No reply.");
        }
    }

    /// <summary>Parses "1-247", "1,2,5-7", "0x10". Throws <see cref="FormatException"/>.</summary>
    public static IReadOnlyList<byte> ParseUnits(string text)
    {
        var set = new SortedSet<byte>();
        foreach (var part in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = part.IndexOf('-', 1);
            var from = ParseByte(dash < 0 ? part : part[..dash]);
            var to = dash < 0 ? from : ParseByte(part[(dash + 1)..]);
            if (to < from) throw new FormatException($"Units '{part}': the range is backwards.");
            for (var u = from; u <= to; u++) set.Add((byte)u);
        }
        return set.Count > 0 ? [.. set] : throw new FormatException("Give at least one unit, e.g. 1-247.");

        static int ParseByte(string s)
        {
            var t = s.Trim();
            var ok = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(t[2..], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var v)
                : int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out v);
            return ok && v is >= 0 and <= 255 ? v : throw new FormatException($"Unit '{s}' must be 0–255.");
        }
    }
}
