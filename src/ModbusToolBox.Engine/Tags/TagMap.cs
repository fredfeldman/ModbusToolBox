using System.Globalization;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Tags;

/// <summary>How the points of a tag map are grouped into read requests.</summary>
public sealed record TagPlanOptions
{
    /// <summary>Registers per read; 125 is the FC 03/04 limit [MB-AP] §6.3–6.4.</summary>
    public int MaxRegisters { get; init; } = 125;

    /// <summary>Bits per read; 2000 is the FC 01/02 limit [MB-AP] §6.1–6.2.</summary>
    public int MaxBits { get; init; } = 2000;

    /// <summary>
    /// Unused addresses a read may span to join two points. A device that answers such a read with exception
    /// 02 or 03 gets the points read one by one instead (see <see cref="TagMap.Apply"/>).
    /// </summary>
    public int MaxGap { get; init; } = 8;
}

/// <summary>One read request of a tag map and the points it covers.</summary>
public sealed class TagBlock
{
    internal TagBlock(DataTable table, ushort start, ushort count, IReadOnlyList<PointDefinition> points, int level)
    {
        Table = table;
        Start = start;
        Count = count;
        Points = points;
        Level = level;
    }

    /// <summary>Also the poll group Id when the block is polled by a <see cref="Poller"/>.</summary>
    public Guid Id { get; } = Guid.NewGuid();
    public DataTable Table { get; }
    public ushort Start { get; }
    public ushort Count { get; }
    public IReadOnlyList<PointDefinition> Points { get; }

    /// <summary>0: may span gaps; 1: split from a refused block, contiguous points only; 2: one point.</summary>
    public int Level { get; }

    public FunctionCode Function => Table switch
    {
        DataTable.Coils => FunctionCode.ReadCoils,
        DataTable.DiscreteInputs => FunctionCode.ReadDiscreteInputs,
        DataTable.InputRegisters => FunctionCode.ReadInputRegisters,
        _ => FunctionCode.ReadHoldingRegisters,
    };

    public ModbusRequest ToRequest() => Table is DataTable.Coils or DataTable.DiscreteInputs
        ? new ReadBitsRequest(Function, Start, Count)
        : new ReadRegistersRequest(Function, Start, Count);

    public PollGroup ToPollGroup(byte unit, TimeSpan interval) => new()
    {
        Id = Id,
        Name = $"Tags {Points[0].Name}{(Points.Count > 1 ? $" … {Points[^1].Name}" : "")}",
        UnitId = unit,
        Function = Function,
        Start = Start,
        Count = Count,
        Interval = interval,
    };

    public override string ToString() => $"{FunctionCodeInfo.Describe((byte)Function)} {Start} +{Count} ({Points.Count} point(s))";
}

/// <summary>The latest reading of one point.</summary>
public sealed record TagValue
{
    public required PointDefinition Point { get; init; }

    /// <summary>Engineering value (raw × scale + offset); null for text or when the read failed.</summary>
    public double? Value { get; init; }

    /// <summary>Text of an ascii point.</summary>
    public string? Text { get; init; }

    public ushort[] Raw { get; init; } = [];

    /// <summary>What to show: "Running (1)", "230.5 V", "\"ABC\"", or the error.</summary>
    public string Display { get; init; } = "";

    public string? Error { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;

    public bool IsOk => Error is null;

    public string RawText => string.Join(" ", Raw.Select(r => Point.IsBit ? r.ToString(CultureInfo.InvariantCulture) : r.ToString("X4", CultureInfo.InvariantCulture)));
}

/// <summary>
/// A device profile used as a tag map for a master (PLAN.md §3.10): the profile's points are grouped into as few
/// reads as the limits allow, and every reply is decoded into named, scaled, typed values with enum labels, with
/// the same decoding the emulator and test sequences use (<see cref="DeviceRuntime.Decode"/>).
/// </summary>
public sealed class TagMap
{
    private readonly object _gate = new();
    private List<TagBlock> _blocks;

    public TagMap(IEnumerable<PointDefinition> points, TagPlanOptions? options = null)
    {
        Options = options ?? new TagPlanOptions();
        Points = [.. points];
        _blocks = [.. Plan(Points, Options)];
    }

    /// <summary>The points of a profile; write-only points are left out of reads.</summary>
    public static TagMap FromProfile(DeviceProfile profile, IEnumerable<string>? only = null, TagPlanOptions? options = null)
    {
        var points = profile.Points.AsEnumerable();
        if (only?.ToList() is { Count: > 0 } names)
        {
            var missing = names.Where(n => !profile.Points.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0) throw new KeyNotFoundException($"No point {string.Join(", ", missing.Select(m => $"'{m}'"))} in {profile.Name}.");
            points = profile.Points.Where(p => names.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        }
        return new TagMap(points, options);
    }

    public TagPlanOptions Options { get; }
    public IReadOnlyList<PointDefinition> Points { get; }

    public IReadOnlyList<TagBlock> Blocks
    {
        get { lock (_gate) return [.. _blocks]; }
    }

    public PointDefinition? Find(string name) => Points.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Groups readable points by table and address into reads within the limits.</summary>
    public static IReadOnlyList<TagBlock> Plan(IEnumerable<PointDefinition> points, TagPlanOptions? options = null) => Plan(points, options ?? new TagPlanOptions(), 0);

    private static List<TagBlock> Plan(IEnumerable<PointDefinition> points, TagPlanOptions options, int level)
    {
        if (level >= 1) options = options with { MaxGap = 0 };
        if (level >= 2) return [.. points.Select(p => new TagBlock(p.Table, p.Address, (ushort)Math.Min(p.Width, 0x10000 - p.Address), [p], 2))];
        var blocks = new List<TagBlock>();
        foreach (var table in points.Where(p => p.Access != PointAccess.WriteOnly).GroupBy(p => p.Table))
        {
            var max = table.Key is DataTable.Coils or DataTable.DiscreteInputs ? options.MaxBits : options.MaxRegisters;
            var current = new List<PointDefinition>();
            int start = 0, end = 0; // end is exclusive
            foreach (var p in table.OrderBy(p => p.Address).ThenByDescending(p => p.Width))
            {
                var pEnd = Math.Min(0x10000, p.Address + p.Width);
                if (current.Count > 0 && p.Address <= end + options.MaxGap && Math.Max(end, pEnd) - start <= max)
                {
                    current.Add(p);
                    end = Math.Max(end, pEnd);
                    continue;
                }
                if (current.Count > 0) blocks.Add(new TagBlock(table.Key, (ushort)start, (ushort)(end - start), current, level));
                current = [p];
                start = p.Address;
                end = pEnd;
            }
            if (current.Count > 0) blocks.Add(new TagBlock(table.Key, (ushort)start, (ushort)(end - start), current, level));
        }
        return blocks;
    }

    /// <summary>
    /// Decodes the reply to a block's read into its points. When a device refuses a read of several points
    /// (exception 02 or 03, e.g. because the read spans an address it doesn't have), the block is split, first
    /// into runs of adjacent points, then into one read per point, and <paramref name="replanned"/> is true; the
    /// caller should then use <see cref="Blocks"/> again.
    /// </summary>
    public IReadOnlyList<TagValue> Apply(TagBlock block, ModbusTransaction t, out bool replanned)
    {
        replanned = false;
        var now = DateTime.Now;
        if (t.Response is ExceptionResponse ex && block.Points.Count > 1
            && ex.Code is ExceptionCode.IllegalDataAddress or ExceptionCode.IllegalDataValue)
        {
            lock (_gate)
            {
                var i = _blocks.IndexOf(block);
                if (i >= 0)
                {
                    // Adjacent runs first; when that changes nothing (the block was one run already), single points.
                    var parts = Plan(block.Points, Options, block.Level + 1);
                    if (parts.Count == 1 && block.Level == 0) parts = Plan(block.Points, Options, 2);
                    _blocks.RemoveAt(i);
                    _blocks.InsertRange(i, parts);
                    replanned = true;
                }
            }
        }

        ushort[]? raw = t.Response switch
        {
            ReadRegistersResponse r => r.Values,
            ReadBitsResponse b => [.. b.Values.Select(v => v ? (ushort)1 : (ushort)0)],
            _ => null,
        };
        if (raw is null || raw.Length < block.Count)
        {
            var error = t.Response is ExceptionResponse e ? $"Exception {(byte)e.Code:X2} {e.Code}"
                : t.Outcome == TransactionOutcome.Success ? "Short reply" : $"{t.Outcome}: {t.Error}";
            return [.. block.Points.Select(p => new TagValue { Point = p, Display = error, Error = error, Time = now })];
        }
        return [.. block.Points.Select(p => Decode(p, raw.AsSpan(p.Address - block.Start, p.Width), now))];
    }

    /// <summary>Decodes the registers (or bits as 0/1) of one point.</summary>
    public static TagValue Decode(PointDefinition p, ReadOnlySpan<ushort> regs, DateTime? time = null)
    {
        var raw = regs.ToArray();
        if (p.Type == ValueFormat.Ascii && !p.IsBit)
        {
            var text = RegisterConverter.ToAsciiString(raw).TrimEnd('\0', ' ');
            return new TagValue { Point = p, Text = text, Raw = raw, Display = $"\"{text}\"", Time = time ?? DateTime.Now };
        }
        var v = DeviceRuntime.Decode(p, raw);
        return new TagValue
        {
            Point = p,
            Value = double.IsNaN(v) ? null : v,
            Raw = raw,
            Display = PointFormat.Describe(p, v),
            Error = double.IsNaN(v) ? $"Not a valid {ValueFormats.Name(p.Type)} value" : null,
            Time = time ?? DateTime.Now,
        };
    }

    /// <summary>Reads every block once, in order, and returns the values in the order of <see cref="Points"/>.</summary>
    public async Task<IReadOnlyList<TagValue>> ReadAsync(ModbusMaster master, byte unit, CancellationToken ct = default)
    {
        var values = new Dictionary<PointDefinition, TagValue>(ReferenceEqualityComparer.Instance);
        var done = new HashSet<Guid>();
        while (Blocks.FirstOrDefault(b => !done.Contains(b.Id)) is { } block)
        {
            done.Add(block.Id);
            var t = await master.ExecuteAsync(unit, block.ToRequest(), ct).ConfigureAwait(false);
            foreach (var v in Apply(block, t, out var replanned))
                if (!replanned) values[v.Point] = v;
        }
        return [.. Points.Where(values.ContainsKey).Select(p => values[p])];
    }

    /// <summary>
    /// The write request for a new value of a point: FC 05 for a coil, FC 06 for one register, FC 16 for wider
    /// values and text. The value may be a number, an enum label, ON/OFF or 0x hex (see <see cref="DeviceRuntime.ParseValue"/>).
    /// </summary>
    public static ModbusRequest BuildWrite(PointDefinition p, string text, bool forceMultiple = false)
    {
        if (p.Access == PointAccess.ReadOnly) throw new InvalidOperationException($"{p.Name} is read-only.");
        if (p.Table is DataTable.InputRegisters or DataTable.DiscreteInputs)
            throw new InvalidOperationException($"{p.Name} is in the {(p.Table == DataTable.InputRegisters ? "input registers" : "discrete inputs")}, which can't be written [MB-AP] §4.3.");
        if (p.IsBit)
        {
            var on = DeviceRuntime.ParseValue(p, text) != 0;
            return forceMultiple ? new WriteMultipleCoilsRequest(p.Address, [on]) : WriteSingleCoilRequest.Create(p.Address, on);
        }
        var regs = p.Type == ValueFormat.Ascii
            ? RegisterConverter.FromAsciiString(text.Trim().Trim('"'), p.Width)
            : DeviceRuntime.Encode(p, DeviceRuntime.ParseValue(p, text));
        return regs.Length == 1 && !forceMultiple ? new WriteSingleRegisterRequest(p.Address, regs[0]) : new WriteMultipleRegistersRequest(p.Address, regs);
    }
}
