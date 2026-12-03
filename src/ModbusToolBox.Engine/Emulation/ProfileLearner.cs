using System.Globalization;
using System.Text;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Emulation;

public sealed record LearnOptions
{
    public ProbeOptions Probe { get; init; } = new();

    /// <summary>Read the current values of every readable address into the profile.</summary>
    public bool ReadValues { get; init; } = true;

    /// <summary>Up to this many readable addresses become named points ("HR_100" …) for the editor; above it, blocks with values.</summary>
    public int MaxPoints { get; init; } = 1000;

    public string? Name { get; init; }
}

/// <summary>
/// Builds a draft profile from a real device (PLAN.md §3.3 "learn from a real device"): either live, with
/// the discovery probe (supported function codes, readable ranges, limits, identity) plus a read of every
/// readable value and the reply time; or from a capture of the device's traffic (Monitor/Proxy), using what
/// was asked and answered. Learned profiles are marked as drafts until checked against the device.
/// </summary>
public static class ProfileLearner
{
    private static readonly Dictionary<DataTable, byte> ReadCode = new()
    {
        [DataTable.Coils] = 0x01,
        [DataTable.DiscreteInputs] = 0x02,
        [DataTable.HoldingRegisters] = 0x03,
        [DataTable.InputRegisters] = 0x04,
    };

    public static async Task<DeviceProfile> LearnAsync(ModbusMaster master, byte unit, LearnOptions? options = null,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        options ??= new LearnOptions();
        var probe = new DeviceProbe(master, options.Probe);
        if (progress is not null) probe.Progress += progress;
        var report = await probe.ProbeAsync(unit, ct).ConfigureAwait(false);

        var values = new Dictionary<DataTable, SortedDictionary<ushort, ushort>>();
        var times = new List<double>();
        var notes = new List<string>();
        foreach (var t in report.Tables)
        {
            var map = values[t.Table] = [];
            foreach (var range in t.Ranges)
            {
                if (!options.ReadValues)
                {
                    for (var a = (int)range.Start; a <= range.End; a++) map[(ushort)a] = 0;
                    continue;
                }
                progress?.Invoke($"Reading {t.Table} {range}…");
                var bits = t.Table is DataTable.Coils or DataTable.DiscreteInputs;
                var chunk = Math.Min(t.MaxQuantity ?? int.MaxValue, bits ? 2000 : 125);
                for (var a = (int)range.Start; a <= range.End; a += chunk)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = (ushort)Math.Min(chunk, range.End - a + 1);
                    ModbusRequest request = t.Table switch
                    {
                        DataTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, (ushort)a, count),
                        DataTable.DiscreteInputs => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, (ushort)a, count),
                        DataTable.HoldingRegisters => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, (ushort)a, count),
                        _ => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, (ushort)a, count),
                    };
                    var tx = await master.ExecuteAsync(unit, request, ct).ConfigureAwait(false);
                    if (tx.RoundTrip is { } rt) times.Add(rt.TotalMilliseconds);
                    switch (tx.Response)
                    {
                        case ReadRegistersResponse r:
                            for (var i = 0; i < r.Values.Length; i++) map[(ushort)(a + i)] = r.Values[i];
                            break;
                        case ReadBitsResponse r:
                            for (var i = 0; i < count; i++) map[(ushort)(a + i)] = r.Values[i] ? (ushort)1 : (ushort)0;
                            break;
                        default:
                            notes.Add($"{t.Table} {a}+{count}: {tx.Outcome}{(tx.Error is null ? "" : $" ({tx.Error})")}; left at 0.");
                            for (var i = 0; i < count; i++) map[(ushort)(a + i)] = 0;
                            break;
                    }
                }
            }
        }

        var supported = report.Functions.Where(f => f.Support == FunctionSupport.Supported).Select(f => f.Function).ToList();
        if (report.Functions.Count == 0)
            supported = [.. report.Tables.Where(t => t.Ranges.Count > 0).Select(t => ReadCode[t.Table])];
        // Write codes the probe can't try safely: assume the device has them if it has the matching read.
        if (supported.Contains(0x03) && report.Functions.Any(f => f.Function == 0x06 && f.Support == FunctionSupport.NotTried))
        {
            supported.Add(0x06);
            notes.Add("FC 06 was not tried (any request would write); assumed supported because FC 03 is.");
        }

        var maxQuantity = report.Tables.Where(t => t.MaxQuantity is not null).ToDictionary(t => ReadCode[t.Table], t => t.MaxQuantity!.Value);
        notes.AddRange(report.Notes);
        notes.AddRange(report.Tables.SelectMany(t => t.Notes.Select(n => $"{t.Table}: {n}")));

        return Build(options.Name ?? Name(report.Identity, unit), "learned from device (discovery probe)", values, [.. supported.Order()],
            maxQuantity, report.Identity, report.ServerId, times, notes, options.MaxPoints, unit);
    }

    /// <summary>A draft profile from captured traffic for one unit (e.g. the proxy's records or a capture file).</summary>
    public static DeviceProfile FromRecords(IEnumerable<MonitorRecord> records, byte unit, string? name = null, int maxPoints = 1000)
    {
        var list = records.OrderBy(r => r.Sequence).ToList();
        var bySequence = list.ToDictionary(r => r.Sequence);
        var values = new Dictionary<DataTable, SortedDictionary<ushort, ushort>>();
        var supported = new SortedSet<byte>();
        var unsupported = new SortedSet<byte>();
        var maxQuantity = new Dictionary<byte, int>();
        var times = new List<double>();
        var identity = new List<DeviceIdentificationObject>();
        byte[]? serverId = null;
        var notes = new List<string>();
        var exceptions = new SortedDictionary<string, int>();

        foreach (var r in list.Where(r => r.IsRequest && r.UnitId == unit && r.Frame is not null))
        {
            if (r.PairedSequence is not { } seq || !bySequence.TryGetValue(seq, out var reply) || reply.Frame is not { } rf) continue;
            if (reply.ReplyTimeMs is { } ms) times.Add(ms);
            ModbusRequest request;
            try { request = ModbusPdu.DecodeRequest(r.Frame!.Pdu); }
            catch (ModbusFormatException) { continue; }

            var fc = (byte)request.Function;
            if (FunctionCodeInfo.IsException(rf.FunctionCode))
            {
                var code = rf.Pdu.Length > 1 ? rf.Pdu[1] : (byte)0;
                if (code == (byte)ExceptionCode.IllegalFunction) unsupported.Add(fc);
                else supported.Add(fc);
                var key = $"FC {fc:X2} → exception {code:X2}";
                exceptions[key] = exceptions.GetValueOrDefault(key) + 1;
                continue;
            }
            supported.Add(fc);

            ModbusResponse response;
            try { response = ModbusPdu.DecodeResponse(rf.Pdu, request); }
            catch (ModbusFormatException) { continue; }

            switch (request, response)
            {
                case (ReadRegistersRequest q, ReadRegistersResponse a):
                {
                    var table = q.Function == FunctionCode.ReadHoldingRegisters ? DataTable.HoldingRegisters : DataTable.InputRegisters;
                    Store(table, q.StartAddress, a.Values);
                    maxQuantity[fc] = Math.Max(maxQuantity.GetValueOrDefault(fc), q.Quantity);
                    break;
                }
                case (ReadBitsRequest q, ReadBitsResponse a):
                {
                    var table = q.Function == FunctionCode.ReadCoils ? DataTable.Coils : DataTable.DiscreteInputs;
                    Store(table, q.StartAddress, [.. a.Values.Take(q.Quantity).Select(b => b ? (ushort)1 : (ushort)0)]);
                    maxQuantity[fc] = Math.Max(maxQuantity.GetValueOrDefault(fc), q.Quantity);
                    break;
                }
                case (WriteSingleRegisterRequest w, _):
                    Store(DataTable.HoldingRegisters, w.Address, [w.Value]);
                    break;
                case (WriteMultipleRegistersRequest w, _):
                    Store(DataTable.HoldingRegisters, w.StartAddress, w.Values);
                    break;
                case (WriteSingleCoilRequest w, _):
                    Store(DataTable.Coils, w.Address, [w.Value ? (ushort)1 : (ushort)0]);
                    break;
                case (WriteMultipleCoilsRequest w, _):
                    Store(DataTable.Coils, w.StartAddress, [.. w.Values.Select(b => b ? (ushort)1 : (ushort)0)]);
                    break;
                case (_, ReadDeviceIdentificationResponse id):
                    foreach (var o in id.Objects.Where(o => identity.All(x => x.Id != o.Id))) identity.Add(o);
                    break;
                case (_, ReportServerIdResponse s):
                    serverId = s.Data;
                    break;
            }
        }

        foreach (var (what, count) in exceptions) notes.Add($"Seen in the capture: {what} ({count}×).");
        if (unsupported.Count > 0) notes.Add($"Not supported (exception 01): {string.Join(", ", unsupported.Select(f => f.ToString("X2", CultureInfo.InvariantCulture)))}.");
        notes.Add("Only what the capture asked for is in the map, and limits are the largest requests seen, not the device's real limits.");

        return Build(name ?? Name(identity, unit), "learned from captured traffic", values, [.. supported], maxQuantity,
            identity, serverId, times, notes, maxPoints, unit);

        void Store(DataTable table, ushort start, IReadOnlyList<ushort> data)
        {
            if (!values.TryGetValue(table, out var map)) values[table] = map = [];
            for (var i = 0; i < data.Count && start + i <= 0xFFFF; i++) map[(ushort)(start + i)] = data[i];
        }
    }

    private static string Name(IReadOnlyList<DeviceIdentificationObject> identity, byte unit)
    {
        string? Get(DeviceIdObject id) => identity.FirstOrDefault(o => o.Id == (byte)id)?.Text;
        var parts = new[] { Get(DeviceIdObject.VendorName), Get(DeviceIdObject.ProductName) ?? Get(DeviceIdObject.ProductCode) }
            .Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        return parts.Count > 0 ? $"{string.Join(" ", parts)} (learned)" : $"Unit {unit} (learned)";
    }

    private static DeviceProfile Build(string name, string source, Dictionary<DataTable, SortedDictionary<ushort, ushort>> values,
        List<byte> supported, Dictionary<byte, int> maxQuantity, IReadOnlyList<DeviceIdentificationObject> identity, byte[]? serverId,
        List<double> times, List<string> notes, int maxPoints, byte unit)
    {
        var blocks = new List<RegisterBlock>();
        var points = new List<PointDefinition>();
        var total = values.Values.Sum(v => v.Count);
        var asPoints = total <= maxPoints;
        foreach (var (table, map) in values.OrderBy(kv => kv.Key))
        {
            foreach (var run in Runs(map.Keys))
            {
                blocks.Add(new RegisterBlock
                {
                    Table = table,
                    Start = run.Start,
                    Count = run.Count,
                    Access = table is DataTable.Coils or DataTable.HoldingRegisters ? PointAccess.ReadWrite : PointAccess.ReadOnly,
                    Name = $"{Prefix(table)} {run.Start}–{run.Start + run.Count - 1}",
                    Values = asPoints ? null : [.. Enumerable.Range(run.Start, run.Count).Select(a => map[(ushort)a])],
                });
            }
            if (asPoints)
                points.AddRange(map.Select(kv => new PointDefinition
                {
                    Name = $"{Prefix(table)}_{kv.Key}",
                    Table = table,
                    Address = kv.Key,
                    Access = table is DataTable.Coils or DataTable.HoldingRegisters ? PointAccess.ReadWrite : PointAccess.ReadOnly,
                    Value = kv.Value,
                }));
        }

        string? Get(DeviceIdObject id) => identity.FirstOrDefault(o => o.Id == (byte)id)?.Text;
        var (sid, running, extra) = SplitServerId(serverId);
        var defaults = new DeviceIdentity();
        var id = new DeviceIdentity
        {
            VendorName = Get(DeviceIdObject.VendorName) ?? "",
            ProductCode = Get(DeviceIdObject.ProductCode) ?? "",
            MajorMinorRevision = Get(DeviceIdObject.MajorMinorRevision) ?? "",
            VendorUrl = Get(DeviceIdObject.VendorUrl),
            ProductName = Get(DeviceIdObject.ProductName),
            ModelName = Get(DeviceIdObject.ModelName),
            UserApplicationName = Get(DeviceIdObject.UserApplicationName),
            PrivateObjects = identity.Where(o => o.Id >= 0x80).ToDictionary(o => o.Id, o => o.Text) is { Count: > 0 } p ? p : null,
            ServerIdHex = sid ?? defaults.ServerIdHex,
            RunIndicator = running ?? true,
            AdditionalData = serverId is null ? defaults.AdditionalData : extra,
        };

        times.Sort();
        var median = times.Count > 0 ? times[times.Count / 2] : 0;
        var sb = new StringBuilder($"Draft learned from unit {unit} on {DateTime.Now:yyyy-MM-dd}. Name the points and fill in types, scaling and access, then verify against the device.");
        if (times.Count > 0) sb.Append(CultureInfo.InvariantCulture, $" Reply time: median {median:0.#} ms, max {times[^1]:0.#} ms over {times.Count} replies.");
        foreach (var n in notes.Distinct()) sb.Append(' ').Append(n);

        return new DeviceProfile
        {
            Name = name,
            Description = sb.ToString(),
            Source = source,
            Draft = true,
            Identity = id,
            Link = new LinkBehaviour
            {
                SupportedFunctions = supported.Count > 0 ? supported : null,
                MaxQuantity = maxQuantity.Count > 0 ? maxQuantity : null,
                ReplyDelayMs = (int)Math.Round(median),
                DefaultUnitId = unit,
            },
            Blocks = blocks,
            Points = points,
            Files = [],
            Fifos = [],
        };
    }

    /// <summary>FC 17 data is server ID, run indicator (00/FF), then device-specific data [MB-AP] §6.13; the split is a guess.</summary>
    private static (string? Id, bool? Run, string? Extra) SplitServerId(byte[]? data)
    {
        if (data is null || data.Length == 0) return (null, null, null);
        var runAt = Array.FindIndex(data, 1, b => b is 0x00 or 0xFF);
        if (runAt < 0) return (Convert.ToHexString(data), true, null);
        var extra = data.Length > runAt + 1 ? Encoding.ASCII.GetString(data, runAt + 1, data.Length - runAt - 1) : null;
        return (Convert.ToHexString(data, 0, runAt), data[runAt] == 0xFF, extra);
    }

    private static string Prefix(DataTable t) => t switch
    {
        DataTable.Coils => "C",
        DataTable.DiscreteInputs => "DI",
        DataTable.HoldingRegisters => "HR",
        _ => "IR",
    };

    private static IEnumerable<(ushort Start, int Count)> Runs(IEnumerable<ushort> sorted)
    {
        int? start = null;
        var prev = -2;
        foreach (var a in sorted)
        {
            if (a != prev + 1)
            {
                if (start is { } s) yield return ((ushort)s, prev - s + 1);
                start = a;
            }
            prev = a;
        }
        if (start is { } last) yield return ((ushort)last, prev - last + 1);
    }
}
