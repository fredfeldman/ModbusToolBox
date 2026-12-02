using System.Globalization;
using System.Text;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Discovery;

public enum FunctionSupport
{
    Supported,
    /// <summary>Exception 01 Illegal Function [MB-AP §7].</summary>
    NotSupported,
    /// <summary>No reply: some devices stay silent instead of answering exception 01.</summary>
    NoReply,
    /// <summary>Not tried: no harmless request exists for this code.</summary>
    NotTried,
    /// <summary>A gateway exception, a reply that didn't decode, or a link error.</summary>
    Unclear,
}

public sealed record FunctionProbeResult(byte Function, FunctionSupport Support, string Detail)
{
    public string Name => FunctionCodeInfo.Describe(Function);
    public override string ToString() => $"{Function:X2} {Name,-38} {Support,-13} {Detail}";
}

/// <summary>Addresses <see cref="Start"/>–<see cref="End"/> (inclusive) read without error.</summary>
public sealed record AddressRange(ushort Start, ushort End)
{
    public int Count => End - Start + 1;
    public override string ToString() => Start == End ? $"{Start}" : $"{Start}–{End} ({Count})";
}

public sealed record TableProbeResult(DataTable Table, IReadOnlyList<AddressRange> Ranges, int? MaxQuantity, int Requests, bool Truncated, IReadOnlyList<string> Notes);

public sealed record DeviceReport(
    byte Unit,
    IReadOnlyList<FunctionProbeResult> Functions,
    IReadOnlyList<TableProbeResult> Tables,
    IReadOnlyList<DeviceIdentificationObject> Identity,
    byte? ConformityLevel,
    byte[]? ServerId,
    IReadOnlyList<string> Notes,
    int Requests)
{
    /// <summary>A readable report for the console or a text box.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Unit {Unit}: {Requests} request(s).");
        if (Identity.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Device identification (FC 43/14, conformity level {ConformityLevel:X2}):");
            foreach (var o in Identity)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {(o.StandardId is { } id ? id.ToString() : $"Object {o.Id:X2}"),-22} {o.Text}");
        }
        if (ServerId is { } sid)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Server ID (FC 17): {Convert.ToHexString(sid)}  \"{Printable(sid)}\"");
        if (Functions.Count > 0)
        {
            sb.AppendLine("Function codes:");
            foreach (var f in Functions) sb.AppendLine("  " + f);
        }
        foreach (var t in Tables)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{t.Table}: ");
            sb.AppendLine(t.Ranges.Count == 0 ? "nothing readable" : string.Join(", ", t.Ranges));
            if (t.MaxQuantity is { } max) sb.AppendLine(CultureInfo.InvariantCulture, $"  Reads are limited to {max} per request.");
            foreach (var n in t.Notes) sb.AppendLine("  " + n);
        }
        foreach (var n in Notes) sb.AppendLine(n);
        return sb.ToString();
    }

    private static string Printable(byte[] b) => new([.. b.Select(c => c is >= 0x20 and < 0x7F ? (char)c : '.')]);
}

public sealed record ProbeOptions
{
    public bool Functions { get; init; } = true;
    public bool Ranges { get; init; } = true;
    public bool Identity { get; init; } = true;
    public ushort RangeStart { get; init; } = 0;
    public ushort RangeEnd { get; init; } = ushort.MaxValue;

    /// <summary>Spacing of the first pass of single reads. Readable blocks shorter than this, between two unreadable probe points, can be missed.</summary>
    public int Stride { get; init; } = 100;

    /// <summary>Stop exploring a table after this many requests.</summary>
    public int MaxRequestsPerTable { get; init; } = 3000;
}

/// <summary>
/// Finds what a device supports (PLAN.md §3.6): which function codes it implements (a real reply or any exception other
/// than 01 means yes), which addresses can be read (single reads on a grid, then binary search on the boundaries and
/// block reads to confirm), its FC 43/14 identity and FC 17 server ID. Never writes: write function codes are tested
/// with deliberately invalid requests (quantity 0, an illegal coil value), which a device must reject with exception 03
/// [MB-AP §6] if it implements the code, and FC 06 and FC 22 are not tried because no such request exists for them.
/// </summary>
public sealed class DeviceProbe(ModbusMaster master, ProbeOptions? options = null)
{
    public ProbeOptions Options { get; } = options ?? new ProbeOptions();

    /// <summary>Progress messages ("Function codes…", "Holding registers: 1200 requests…").</summary>
    public event Action<string>? Progress;

    private int _requests;

    /// <summary>Harmless requests per function code. Write codes use requests that must be rejected.</summary>
    public static IReadOnlyList<(byte Code, ModbusRequest? Request)> FunctionTests { get; } =
    [
        (0x01, new ReadBitsRequest(FunctionCode.ReadCoils, 0, 1)),
        (0x02, new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, 0, 1)),
        (0x03, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1)),
        (0x04, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 0, 1)),
        (0x05, new RawRequest(0x05, [0xFF, 0xFF, 0x12, 0x34])),             // value must be 0000 or FF00 → exception 03
        (0x06, null),                                                       // every value is legal: would write
        (0x07, new ReadExceptionStatusRequest()),
        (0x08, new DiagnosticsRequest(DiagnosticSubFunction.ReturnQueryData, [0xA5, 0x37])),
        (0x0B, new GetCommEventCounterRequest()),
        (0x0C, new GetCommEventLogRequest()),
        (0x0F, new RawRequest(0x0F, [0x00, 0x00, 0x00, 0x00, 0x00])),       // quantity 0 → exception 03
        (0x10, new RawRequest(0x10, [0x00, 0x00, 0x00, 0x00, 0x00])),       // quantity 0 → exception 03
        (0x11, new ReportServerIdRequest()),
        (0x14, new ReadFileRecordRequest([new FileRecordReference(1, 0, 1)])),
        (0x15, new RawRequest(0x15, [0x00])),                               // byte count 0 → exception 03
        (0x16, null),                                                       // any masks are legal: would write
        (0x17, new RawRequest(0x17, [0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00])), // write quantity 0 → exception 03
        (0x18, new ReadFifoQueueRequest(0)),
        (0x2B, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Basic)),
    ];

    public async Task<DeviceReport> ProbeAsync(byte unit, CancellationToken ct = default)
    {
        _requests = 0;
        var notes = new List<string>();
        var functions = new List<FunctionProbeResult>();
        if (Options.Functions)
        {
            Progress?.Invoke("Function codes…");
            foreach (var (code, request) in FunctionTests)
            {
                if (request is null)
                {
                    functions.Add(new(code, FunctionSupport.NotTried, "Not tried: every request would write."));
                    continue;
                }
                var t = await RunAsync(unit, request, ct).ConfigureAwait(false);
                functions.Add(ClassifyFunction(code, t));
                if (t.Outcome == TransactionOutcome.TransportError)
                {
                    notes.Add($"Stopped: {t.Error}");
                    return new DeviceReport(unit, functions, [], [], null, null, notes, _requests);
                }
            }
            if (functions.All(f => f.Support is FunctionSupport.NoReply or FunctionSupport.NotTried))
            {
                notes.Add("No function code got a reply: check the unit address and the link settings.");
                return new DeviceReport(unit, functions, [], [], null, null, notes, _requests);
            }
            if (functions.Count(f => f.Support == FunctionSupport.NoReply) > 2)
                notes.Add("Some codes got no reply: this device may stay silent instead of answering exception 01.");
        }

        var tables = new List<TableProbeResult>();
        if (Options.Ranges)
        {
            foreach (var (table, fc) in new[] { (DataTable.Coils, 0x01), (DataTable.DiscreteInputs, 0x02), (DataTable.HoldingRegisters, 0x03), (DataTable.InputRegisters, 0x04) })
            {
                if (functions.FirstOrDefault(f => f.Function == fc) is { Support: FunctionSupport.NotSupported })
                    continue;
                Progress?.Invoke($"{table}…");
                tables.Add(await FindRangesAsync(unit, table, ct).ConfigureAwait(false));
            }
        }

        var identity = new List<DeviceIdentificationObject>();
        byte? conformity = null;
        byte[]? serverId = null;
        if (Options.Identity)
        {
            Progress?.Invoke("Identity…");
            if (!Options.Functions || functions.Any(f => f.Function == 0x2B && f.Support == FunctionSupport.Supported))
                (conformity, identity) = await ReadIdentityAsync(unit, notes, ct).ConfigureAwait(false);
            if (!Options.Functions || functions.Any(f => f.Function == 0x11 && f.Support == FunctionSupport.Supported))
            {
                var t = await RunAsync(unit, new ReportServerIdRequest(), ct).ConfigureAwait(false);
                if (t.Response is ReportServerIdResponse r) serverId = r.Data;
            }
        }
        return new DeviceReport(unit, functions, tables, identity, conformity, serverId, notes, _requests);
    }

    private async Task<ModbusTransaction> RunAsync(byte unit, ModbusRequest request, CancellationToken ct)
    {
        _requests++;
        return await master.ExecuteAsync(unit, request, ct).ConfigureAwait(false);
    }

    public static FunctionProbeResult ClassifyFunction(byte code, ModbusTransaction t) => t.Outcome switch
    {
        TransactionOutcome.Success => new(code, FunctionSupport.Supported, "Normal reply."),
        TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse e => e.Code switch
        {
            ExceptionCode.IllegalFunction => new(code, FunctionSupport.NotSupported, "Exception 01 Illegal Function."),
            ExceptionCode.GatewayPathUnavailable or ExceptionCode.GatewayTargetDeviceFailedToRespond =>
                new(code, FunctionSupport.Unclear, $"Gateway exception {(byte)e.Code:X2} {e.Code}."),
            _ => new(code, FunctionSupport.Supported, $"Exception {(byte)e.Code:X2} {e.Code} (the code is implemented)."),
        },
        TransactionOutcome.InvalidResponse => new(code, FunctionSupport.Unclear, $"Reply didn't decode: {t.Error}"),
        TransactionOutcome.Timeout => new(code, FunctionSupport.NoReply, "No reply."),
        _ => new(code, FunctionSupport.Unclear, t.Error ?? t.Outcome.ToString()),
    };

    private async Task<(byte?, List<DeviceIdentificationObject>)> ReadIdentityAsync(byte unit, List<string> notes, CancellationToken ct)
    {
        var objects = new List<DeviceIdentificationObject>();
        byte? conformity = null;
        foreach (var code in new[] { ReadDeviceIdCode.Extended, ReadDeviceIdCode.Regular, ReadDeviceIdCode.Basic })
        {
            objects.Clear();
            byte next = 0;
            for (var i = 0; i < 32; i++)
            {
                var t = await RunAsync(unit, new ReadDeviceIdentificationRequest(code, next), ct).ConfigureAwait(false);
                if (t.Response is not ReadDeviceIdentificationResponse r) break;
                conformity = r.ConformityLevel;
                objects.AddRange(r.Objects.Where(o => objects.All(x => x.Id != o.Id)));
                if (!r.MoreFollows) return (conformity, objects);
                if (r.NextObjectId <= next && i > 0)
                {
                    notes.Add("FC 43/14: 'more follows' without progress; stopped reading identity.");
                    return (conformity, objects);
                }
                next = r.NextObjectId;
            }
            if (objects.Count > 0) return (conformity, objects);
        }
        return (conformity, objects);
    }

    // ---------------- readable address ranges ----------------

    private enum ReadOutcome { Ok, Bad, QuantityTooBig, Stop }

    private sealed class TableState(DataTable table, int maxQuantity, int budget)
    {
        public DataTable Table => table;
        public int MaxQuantity = maxQuantity;
        public bool Limited;
        public int Requests;
        public int Budget = budget;
        public bool Truncated;
        public int Timeouts;
        public readonly List<(int Start, int End)> Readable = [];
        public readonly Dictionary<int, bool> Single = [];
    }

    private async Task<TableProbeResult> FindRangesAsync(byte unit, DataTable table, CancellationToken ct)
    {
        var bits = table is DataTable.Coils or DataTable.DiscreteInputs;
        var s = new TableState(table, bits ? ModbusLimits.MaxReadBits : ModbusLimits.MaxReadRegisters, Options.MaxRequestsPerTable);
        int lo = Options.RangeStart, hi = Options.RangeEnd;
        var stride = Math.Max(1, Options.Stride);
        var notes = new List<string>();

        // 1. Single reads on a grid.
        var grid = new List<int>();
        for (var a = lo; a <= hi; a += stride) grid.Add(a);
        if (grid[^1] != hi) grid.Add(hi);
        foreach (var g in grid)
            if (await IsReadableAsync(unit, s, g, ct).ConfigureAwait(false) is null) break;

        // 2. Between neighbouring grid points: confirm runs, find the edges.
        for (var i = 0; i < grid.Count && !s.Truncated; i++)
        {
            if (!s.Single.TryGetValue(grid[i], out var here)) break;
            var nextKnown = i + 1 < grid.Count && s.Single.TryGetValue(grid[i + 1], out var n) ? n : (bool?)null;
            if (here && nextKnown == true)
            {
                // Run of readable grid points: confirm the whole run with block reads.
                var j = i + 1;
                while (j + 1 < grid.Count && s.Single.TryGetValue(grid[j + 1], out var more) && more) j++;
                await ConfirmAsync(unit, s, grid[i], grid[j], ct).ConfigureAwait(false);
                i = j - 1;
                continue;
            }
            if (here && nextKnown == false)
            {
                var end = await FindEdgeAsync(unit, s, grid[i], grid[i + 1], ct).ConfigureAwait(false);
                await ConfirmAsync(unit, s, grid[i], end, ct).ConfigureAwait(false);
            }
            else if (!here && nextKnown == true)
            {
                var start = await FindEdgeAsync(unit, s, grid[i + 1], grid[i], ct).ConfigureAwait(false);
                if (start < grid[i + 1]) await ConfirmAsync(unit, s, start, grid[i + 1] - 1, ct).ConfigureAwait(false);
            }
            else if (here && nextKnown is null)
            {
                s.Readable.Add((grid[i], grid[i]));
            }
        }

        if (s.Truncated) notes.Add($"Stopped after {s.Requests} requests; raise the limit or narrow the range.");
        if (s.Timeouts > 0) notes.Add($"{s.Timeouts} read(s) got no reply; this device may stay silent for unmapped addresses instead of answering exception 02.");
        if (stride > 1) notes.Add($"Blocks shorter than {stride} addresses lying between unreadable probe points may be missed.");
        _requests += s.Requests;
        return new TableProbeResult(table, Merge(s.Readable), s.Limited ? s.MaxQuantity : null, s.Requests, s.Truncated, notes);
    }

    /// <summary>Reads one address (cached). Null when the budget ran out.</summary>
    private async Task<bool?> IsReadableAsync(byte unit, TableState s, int address, CancellationToken ct)
    {
        if (s.Single.TryGetValue(address, out var known)) return known;
        var r = await ReadAsync(unit, s, address, 1, ct).ConfigureAwait(false);
        if (r == ReadOutcome.Stop) return null;
        var ok = r == ReadOutcome.Ok;
        s.Single[address] = ok;
        return ok;
    }

    /// <summary>
    /// Binary search between a readable address and an unreadable one (either order) for the last readable address
    /// on the readable side. Assumes one boundary between them.
    /// </summary>
    private async Task<int> FindEdgeAsync(byte unit, TableState s, int readable, int unreadable, CancellationToken ct)
    {
        int good = readable, bad = unreadable;
        while (Math.Abs(bad - good) > 1)
        {
            var mid = good + (bad - good) / 2;
            var ok = await IsReadableAsync(unit, s, mid, ct).ConfigureAwait(false);
            if (ok is null) break;
            if (ok.Value) good = mid; else bad = mid;
        }
        return good;
    }

    /// <summary>Reads [start, end] in blocks; splits failing blocks in half until the holes are found.</summary>
    private async Task ConfirmAsync(byte unit, TableState s, int start, int end, CancellationToken ct)
    {
        var a = start;
        while (a <= end && !s.Truncated)
        {
            var count = Math.Min(s.MaxQuantity, end - a + 1);
            await BlockAsync(unit, s, a, count, ct).ConfigureAwait(false);
            a += count;
        }
    }

    private async Task BlockAsync(byte unit, TableState s, int start, int count, CancellationToken ct)
    {
        while (true)
        {
            if (count == 1 && s.Single.TryGetValue(start, out var known))
            {
                if (known) s.Readable.Add((start, start));
                return;
            }
            var r = await ReadAsync(unit, s, start, count, ct).ConfigureAwait(false);
            switch (r)
            {
                case ReadOutcome.Ok:
                    s.Readable.Add((start, start + count - 1));
                    if (count == 1) s.Single[start] = true;
                    return;
                case ReadOutcome.QuantityTooBig when count > 1:
                    // The device limits the quantity per request below the [MB-AP] maximum: find the exact limit.
                    s.MaxQuantity = await FindMaxQuantityAsync(unit, s, start, count, ct).ConfigureAwait(false);
                    s.Limited = true;
                    for (var a = start; a < start + count; a += s.MaxQuantity)
                        await BlockAsync(unit, s, a, Math.Min(s.MaxQuantity, start + count - a), ct).ConfigureAwait(false);
                    return;
                case ReadOutcome.Stop:
                    return;
                default:
                    if (count == 1)
                    {
                        s.Single[start] = false;
                        return;
                    }
                    var half = count / 2;
                    await BlockAsync(unit, s, start, half, ct).ConfigureAwait(false);
                    start += half;
                    count -= half;
                    continue;
            }
        }
    }

    /// <summary>Largest quantity below <paramref name="tooBig"/> that the device accepts at <paramref name="start"/>.</summary>
    private async Task<int> FindMaxQuantityAsync(byte unit, TableState s, int start, int tooBig, CancellationToken ct)
    {
        int ok = 1, bad = tooBig;
        while (bad - ok > 1)
        {
            var mid = ok + (bad - ok) / 2;
            var r = await ReadAsync(unit, s, start, mid, ct).ConfigureAwait(false);
            if (r == ReadOutcome.Stop) break;
            if (r == ReadOutcome.Ok)
            {
                s.Readable.Add((start, start + mid - 1));
                ok = mid;
            }
            else bad = mid; // too big, or a hole: either way look lower
        }
        return ok;
    }

    private async Task<ReadOutcome> ReadAsync(byte unit, TableState s, int start, int count, CancellationToken ct)
    {
        if (s.Requests >= s.Budget)
        {
            s.Truncated = true;
            return ReadOutcome.Stop;
        }
        s.Requests++;
        if (s.Requests % 200 == 0) Progress?.Invoke($"{s.Table}: {s.Requests} requests…");
        ModbusRequest request = s.Table switch
        {
            DataTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, (ushort)start, (ushort)count),
            DataTable.DiscreteInputs => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, (ushort)start, (ushort)count),
            DataTable.HoldingRegisters => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, (ushort)start, (ushort)count),
            _ => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, (ushort)start, (ushort)count),
        };
        var t = await master.ExecuteAsync(unit, request, ct).ConfigureAwait(false);
        switch (t.Outcome)
        {
            case TransactionOutcome.Success:
                return ReadOutcome.Ok;
            case TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse { Code: ExceptionCode.IllegalDataValue } && count > 1:
                return ReadOutcome.QuantityTooBig;
            case TransactionOutcome.TransportError:
                s.Truncated = true;
                return ReadOutcome.Stop;
            case TransactionOutcome.Timeout:
                s.Timeouts++;
                return ReadOutcome.Bad;
            default:
                return ReadOutcome.Bad;
        }
    }

    private static List<AddressRange> Merge(List<(int Start, int End)> spans)
    {
        var result = new List<AddressRange>();
        foreach (var (start, end) in spans.OrderBy(x => x.Start))
        {
            if (result.Count > 0 && start <= result[^1].End + 1)
            {
                if (end > result[^1].End) result[^1] = result[^1] with { End = (ushort)end };
            }
            else
            {
                result.Add(new AddressRange((ushort)start, (ushort)end));
            }
        }
        return result;
    }
}
