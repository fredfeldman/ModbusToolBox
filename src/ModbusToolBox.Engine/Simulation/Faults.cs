using System.Globalization;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>Faults the simulator can inject into its replies (PLAN.md §3.2).</summary>
public enum FaultKind
{
    /// <summary>Reply with exception code <see cref="FaultRule.Parameter"/> instead of executing the request [MB-AP] §7.</summary>
    Exception,
    /// <summary>Wait <see cref="FaultRule.Parameter"/> ms before replying.</summary>
    Delay,
    /// <summary>Don't reply.</summary>
    Drop,
    /// <summary>Send the reply twice.</summary>
    ReplyTwice,
    /// <summary>Corrupt the RTU CRC or ASCII LRC. MBAP frames have no checksum, so it has no effect on them.</summary>
    BadChecksum,
    /// <summary>Reply from a different slave address / Unit ID.</summary>
    WrongUnitId,
    /// <summary>Add one to the byte count field of replies that have one (FC 01–04, 12, 17, 20, 23, 24).</summary>
    WrongByteCount,
    /// <summary>Leave the last <see cref="FaultRule.Parameter"/> bytes (default 1) off the frame.</summary>
    Truncate,
    /// <summary>Pause <see cref="FaultRule.Parameter"/> ms (default 20) in the middle of the frame: over t1.5 on any serial line.</summary>
    InterCharacterGap,
    /// <summary>Add <see cref="FaultRule.Parameter"/> (default 1) to the MBAP length field [MB-TCP].</summary>
    WrongMbapLength,
    /// <summary>Reply with a different MBAP transaction ID [MB-TCP].</summary>
    WrongTransactionId,
    /// <summary>Close the TCP connection instead of replying. On serial and UDP links this is the same as <see cref="Drop"/>.</summary>
    CloseConnection,
}

/// <summary>
/// One fault and when it fires. A request matches when the unit, function code and address filters all
/// match; then the rule fires on every <see cref="Every"/>th match, with probability <see cref="Probability"/>,
/// at most <see cref="MaxTimes"/> times.
/// </summary>
public sealed record FaultRule
{
    public required FaultKind Kind { get; init; }
    public int Parameter { get; init; }

    public byte? UnitId { get; init; }
    public byte? FunctionCode { get; init; }
    public ushort? AddressFrom { get; init; }
    public ushort? AddressTo { get; init; }
    public int Every { get; init; } = 1;
    public double Probability { get; init; } = 1.0;
    public int? MaxTimes { get; init; }

    public override string ToString()
    {
        var parts = new List<string> { Names.First(n => n.Value == Kind).Key + (HasParameter(Kind) ? $"={Parameter}" : "") };
        if (UnitId is { } u) parts.Add($"unit={u}");
        if (FunctionCode is { } f) parts.Add($"fc={f}");
        if (AddressFrom is { } a) parts.Add(AddressTo is { } b && b != a ? $"address={a}-{b}" : $"address={a}");
        if (Every != 1) parts.Add($"every={Every}");
        if (Probability < 1) parts.Add($"percent={Probability * 100:0.##}");
        if (MaxTimes is { } t) parts.Add($"times={t}");
        return string.Join(',', parts);
    }

    private static readonly Dictionary<string, FaultKind> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exception"] = FaultKind.Exception,
        ["delay"] = FaultKind.Delay,
        ["drop"] = FaultKind.Drop,
        ["twice"] = FaultKind.ReplyTwice,
        ["crc"] = FaultKind.BadChecksum,
        ["lrc"] = FaultKind.BadChecksum,
        ["checksum"] = FaultKind.BadChecksum,
        ["wrong-unit"] = FaultKind.WrongUnitId,
        ["byte-count"] = FaultKind.WrongByteCount,
        ["truncate"] = FaultKind.Truncate,
        ["gap"] = FaultKind.InterCharacterGap,
        ["mbap-length"] = FaultKind.WrongMbapLength,
        ["tid"] = FaultKind.WrongTransactionId,
        ["close"] = FaultKind.CloseConnection,
    };

    /// <summary>Fault names accepted by <see cref="Parse"/>.</summary>
    public static IEnumerable<string> KindNames => Names.Keys;

    private static bool HasParameter(FaultKind k) => k is FaultKind.Exception or FaultKind.Delay or FaultKind.Truncate
        or FaultKind.InterCharacterGap or FaultKind.WrongMbapLength;

    /// <summary>
    /// Parses <c>kind[=value][,key=value]...</c>, e.g. <c>exception=6,every=3</c>, <c>delay=500,fc=3</c>,
    /// <c>drop,percent=20</c>, <c>crc,unit=2,times=1</c>, <c>exception=2,address=100-199</c>.
    /// Numbers are decimal or 0x hex. Throws <see cref="FormatException"/>.
    /// </summary>
    public static FaultRule Parse(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new FormatException("Empty fault.");
        var (name, value) = SplitPair(parts[0]);
        if (!Names.TryGetValue(name, out var kind))
            throw new FormatException($"Unknown fault '{name}'. Known: {string.Join(", ", Names.Keys)}.");

        var parameter = kind switch
        {
            FaultKind.Exception when value is null => throw new FormatException("exception needs a code, e.g. exception=6."),
            FaultKind.Delay when value is null => throw new FormatException("delay needs milliseconds, e.g. delay=500."),
            FaultKind.Truncate or FaultKind.WrongMbapLength when value is null => 1,
            FaultKind.InterCharacterGap when value is null => 20,
            _ when value is null => 0,
            _ when !HasParameter(kind) => throw new FormatException($"{name} takes no value."),
            _ => (int)Number(value, name),
        };
        if (kind == FaultKind.Exception && parameter is < 1 or > 255)
            throw new FormatException($"Exception code {parameter} is outside 1–255.");
        if (parameter < 0) throw new FormatException($"{name} value can't be negative.");

        var rule = new FaultRule { Kind = kind, Parameter = parameter };
        foreach (var p in parts.Skip(1))
        {
            var (key, v) = SplitPair(p);
            if (v is null) throw new FormatException($"'{key}' needs a value.");
            rule = key.ToLowerInvariant() switch
            {
                "unit" => rule with { UnitId = (byte)Range(Number(v, key), 0, 255, key) },
                "fc" => rule with { FunctionCode = (byte)Range(Number(v, key), 1, 127, key) },
                "address" => WithAddress(rule, v),
                "every" => rule with { Every = (int)Range(Number(v, key), 1, int.MaxValue, key) },
                "percent" => rule with { Probability = Range(double.Parse(v, CultureInfo.InvariantCulture), 0, 100, key) / 100 },
                "times" => rule with { MaxTimes = (int)Range(Number(v, key), 1, int.MaxValue, key) },
                _ => throw new FormatException($"Unknown fault option '{key}'. Use unit, fc, address, every, percent or times."),
            };
        }
        return rule;
    }

    private static FaultRule WithAddress(FaultRule rule, string v)
    {
        var dash = v.IndexOf('-');
        var from = (ushort)Range(Number(dash < 0 ? v : v[..dash], "address"), 0, 65535, "address");
        var to = dash < 0 ? from : (ushort)Range(Number(v[(dash + 1)..], "address"), from, 65535, "address");
        return rule with { AddressFrom = from, AddressTo = to };
    }

    private static (string Key, string? Value) SplitPair(string s)
    {
        var eq = s.IndexOf('=');
        return eq < 0 ? (s, null) : (s[..eq].Trim(), s[(eq + 1)..].Trim());
    }

    private static long Number(string s, string what)
    {
        var ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            : long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
        return ok ? v : throw new FormatException($"{what}: '{s}' is not a number.");
    }

    private static double Range(double v, double min, double max, string what) =>
        v >= min && v <= max ? v : throw new FormatException($"{what} {v} is outside {min}–{max}.");
}

/// <summary>Holds the active fault rules and decides which fire for each request. Thread-safe.</summary>
public sealed class FaultInjector
{
    private sealed class State(FaultRule rule)
    {
        public FaultRule Rule = rule;
        public long Matches;
        public long Fired;
    }

    private readonly List<State> _rules = [];
    private readonly Random _random;

    public FaultInjector(Random? random = null) => _random = random ?? new Random();

    public IReadOnlyList<FaultRule> Rules
    {
        get { lock (_rules) return _rules.Select(s => s.Rule).ToArray(); }
    }

    public void Add(FaultRule rule) { lock (_rules) _rules.Add(new State(rule)); }

    public bool Remove(FaultRule rule)
    {
        lock (_rules) return _rules.RemoveAll(s => ReferenceEquals(s.Rule, rule)) > 0;
    }

    public void Clear() { lock (_rules) _rules.Clear(); }

    /// <summary>How many times a rule has fired.</summary>
    public long FiredCount(FaultRule rule)
    {
        lock (_rules) return _rules.FirstOrDefault(s => ReferenceEquals(s.Rule, rule))?.Fired ?? 0;
    }

    /// <summary>Returns the rules that fire for this request, updating their counters.</summary>
    public IReadOnlyList<FaultRule> Select(byte unitId, byte functionCode, ModbusRequest? request)
    {
        lock (_rules)
        {
            if (_rules.Count == 0) return [];
            var fired = new List<FaultRule>();
            foreach (var s in _rules)
            {
                var r = s.Rule;
                if (r.UnitId is { } u && u != unitId) continue;
                if (r.FunctionCode is { } f && f != (functionCode & 0x7F)) continue;
                if (r.AddressFrom is { } from && !Overlaps(request, from, r.AddressTo ?? from)) continue;
                if (r.MaxTimes is { } max && s.Fired >= max) continue;
                s.Matches++;
                if (s.Matches % r.Every != 0) continue;
                if (r.Probability < 1 && _random.NextDouble() >= r.Probability) continue;
                s.Fired++;
                fired.Add(r);
            }
            return fired;
        }
    }

    private static bool Overlaps(ModbusRequest? request, ushort from, ushort to)
    {
        foreach (var (start, count) in AddressRanges(request))
            if (start <= to && start + count - 1 >= from) return true;
        return false;
    }

    /// <summary>The data addresses a request touches (empty for requests without addresses).</summary>
    public static IEnumerable<(int Start, int Count)> AddressRanges(ModbusRequest? request) => request switch
    {
        ReadBitsRequest r => [(r.StartAddress, r.Quantity)],
        ReadRegistersRequest r => [(r.StartAddress, r.Quantity)],
        WriteSingleCoilRequest w => [(w.Address, 1)],
        WriteSingleRegisterRequest w => [(w.Address, 1)],
        WriteMultipleCoilsRequest w => [(w.StartAddress, w.Values.Length)],
        WriteMultipleRegistersRequest w => [(w.StartAddress, w.Values.Length)],
        MaskWriteRegisterRequest m => [(m.Address, 1)],
        ReadWriteMultipleRegistersRequest rw => [(rw.ReadStartAddress, rw.ReadQuantity), (rw.WriteStartAddress, rw.WriteValues.Length)],
        ReadFifoQueueRequest q => [(q.FifoPointerAddress, 1)],
        _ => [],
    };
}
