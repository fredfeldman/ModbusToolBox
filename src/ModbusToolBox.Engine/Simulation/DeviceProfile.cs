using System.Text.Json;
using System.Text.Json.Serialization;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>The four Modbus data tables [MB-AP] §4.3.</summary>
public enum DataTable { Coils, DiscreteInputs, HoldingRegisters, InputRegisters }

public enum PointAccess { ReadWrite, ReadOnly, WriteOnly }

/// <summary>
/// Describes how a simulated device behaves: identity, link behaviour and register map. Saved as JSON.
/// This is the first version of the device-emulation profile schema (PLAN.md §3.3); the M3 simulator
/// runs everything as a profile, and <see cref="Generic"/> is the "answer everything" device.
/// </summary>
public sealed record DeviceProfile
{
    /// <summary>1: M3 simulator profiles. 2: M7 emulation (points, state machine, write rules, quirks); 1 still loads.</summary>
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Name { get; init; } = "Generic device";
    public string? Description { get; init; }
    public DeviceIdentity Identity { get; init; } = new();
    public LinkBehaviour Link { get; init; } = new();

    /// <summary>Where the map came from: "vendor manual", "learned from device", "SunSpec models", …</summary>
    public string? Source { get; init; }

    /// <summary>How the profile was checked against the real device, if it was.</summary>
    public string? Checked { get; init; }

    /// <summary>A draft (e.g. learned) that hasn't been verified against the real device yet.</summary>
    public bool Draft { get; init; }

    /// <summary>Address ranges that exist. Addresses outside every block give exception 02.</summary>
    public List<RegisterBlock> Blocks { get; init; } = [];

    /// <summary>Files for FC 20/21 [MB-AP] §6.14–6.15. Unknown file numbers give exception 02.</summary>
    public List<FileDefinition> Files { get; init; } = [];

    /// <summary>FIFO queues for FC 24 [MB-AP] §6.18, keyed by the FIFO pointer address.</summary>
    public List<FifoDefinition> Fifos { get; init; } = [];

    /// <summary>Named, typed values. Each point's addresses also exist in the map with the point's access.</summary>
    public List<PointDefinition> Points { get; init; } = [];

    public StateMachineDefinition? StateMachine { get; init; }

    /// <summary>Side effects of writes (command registers, latches, self-clearing bits).</summary>
    public List<WriteRule> OnWrite { get; init; } = [];

    /// <summary>Known non-compliant behaviour of the real device.</summary>
    public List<Quirk> Quirks { get; init; } = [];

    /// <summary>
    /// C# script (.csx, relative to the profile file) for behaviour the rest of the profile can't declare.
    /// It runs with the user's permissions, so it only runs once allowed (see <see cref="DeviceScripts"/>).
    /// </summary>
    public string? Script { get; init; }

    /// <summary>Folder of the file the profile was loaded from; playback CSV paths are relative to it.</summary>
    [JsonIgnore]
    public string? BaseDirectory { get; init; }

    public bool HasQuirk(QuirkKind kind) => Quirks.Any(q => q.Kind == kind);

    public Quirk? GetQuirk(QuirkKind kind) => Quirks.FirstOrDefault(q => q.Kind == kind);

    /// <summary>The blocks the data store is built from: <see cref="Blocks"/> plus one block per point.</summary>
    public IEnumerable<RegisterBlock> AllBlocks() => Blocks.Concat(Points.Select(p => new RegisterBlock
    {
        Table = p.Table,
        Start = p.Address,
        Count = p.Width,
        Access = p.Access,
        Name = p.Name,
    }));

    /// <summary>
    /// A device that implements every public function code over the whole address space:
    /// all four tables 0–65535 read/write, files 1–10, and the FIFO from the [MB-AP] §6.18 example.
    /// </summary>
    public static DeviceProfile Generic() => new()
    {
        Name = "Generic device",
        Description = "Every public function code; all four tables cover addresses 0–65535.",
        Blocks =
        [
            new RegisterBlock { Table = DataTable.Coils, Start = 0, Count = 65536, Name = "Coils" },
            new RegisterBlock { Table = DataTable.DiscreteInputs, Start = 0, Count = 65536, Name = "Discrete inputs" },
            new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 0, Count = 65536, Name = "Holding registers" },
            new RegisterBlock { Table = DataTable.InputRegisters, Start = 0, Count = 65536, Name = "Input registers" },
        ],
        Files = [.. Enumerable.Range(1, 10).Select(n => new FileDefinition { FileNumber = (ushort)n })],
        Fifos = [new FifoDefinition { PointerAddress = 0x04DE, Values = [0x01B8, 0x1284] }],
    };

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver { Modifiers = { SkipDefaults } },
    };

    /// <summary>
    /// Keeps files short and diff-friendly: a property is left out when it equals the value a new object
    /// has (its initializer), so it reads back the same. A null where the default isn't null is written
    /// as null, so it reads back as null. The schema version is always written.
    /// </summary>
    private static void SkipDefaults(System.Text.Json.Serialization.Metadata.JsonTypeInfo info)
    {
        if (info.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object
            || info.Type.Namespace?.StartsWith("ModbusToolBox", StringComparison.Ordinal) != true
            || info.Type.GetConstructor(Type.EmptyTypes) is null)
            return;
        var defaults = Activator.CreateInstance(info.Type)!;
        foreach (var p in info.Properties)
        {
            if (p.Get is not { } get || p.Name == "schemaVersion") continue;
            var fallback = get(defaults);
            p.ShouldSerialize = (_, value) => !SameAsDefault(value, fallback);
        }
    }

    private static bool SameAsDefault(object? value, object? fallback) => (value, fallback) switch
    {
        (null, null) => true,
        (System.Collections.ICollection a, System.Collections.ICollection b) => a.Count == 0 && b.Count == 0,
        (System.Collections.ICollection a, null) => a.Count == 0,
        _ => Equals(value, fallback),
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static DeviceProfile FromJson(string json)
    {
        var profile = JsonSerializer.Deserialize<DeviceProfile>(json, JsonOptions)
                      ?? throw new FormatException("Profile JSON is empty.");
        if (profile.SchemaVersion > CurrentSchemaVersion)
            throw new FormatException($"Profile schema version {profile.SchemaVersion} is newer than this tool supports ({CurrentSchemaVersion}).");
        var errors = ProfileValidator.Validate(profile);
        if (errors.Count > 0)
            throw new FormatException(errors.Count == 1 ? errors[0] : $"{errors.Count} problems:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", errors));
        return profile;
    }

    public static DeviceProfile Load(string path) =>
        FromJson(File.ReadAllText(path)) with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) };

    public void Save(string path) => File.WriteAllText(path, ToJson());
}

/// <summary>What the device reports about itself (FC 43/14, FC 17, FC 07).</summary>
public sealed record DeviceIdentity
{
    // FC 43 / MEI 14 objects [MB-AP] §6.21. 0x00–0x02 are mandatory (Basic); 0x03–0x06 Regular.
    public string VendorName { get; init; } = "Modbus Tool Box";
    public string ProductCode { get; init; } = "MBTB-SIM";
    public string MajorMinorRevision { get; init; } = "0.3";
    public string? VendorUrl { get; init; } = "https://example.invalid/modbus-toolbox";
    public string? ProductName { get; init; } = "Modbus simulator";
    public string? ModelName { get; init; } = "Generic";
    public string? UserApplicationName { get; init; } = "mbtb simulate";

    /// <summary>Extended objects 0x80–0xFF (ASCII text).</summary>
    public Dictionary<byte, string>? PrivateObjects { get; init; }

    /// <summary>Report Server ID (FC 17) server ID bytes, as hex. Device specific [MB-AP] §6.13.</summary>
    public string ServerIdHex { get; init; } = "4D";

    /// <summary>Run indicator in FC 17: true = 0xFF (ON), false = 0x00 (OFF).</summary>
    public bool RunIndicator { get; init; } = true;

    /// <summary>Additional ASCII data after the run indicator in FC 17.</summary>
    public string? AdditionalData { get; init; } = "Modbus Tool Box simulator";

    /// <summary>Initial value of the FC 07 exception status byte.</summary>
    public byte ExceptionStatus { get; init; }
}

/// <summary>How the device behaves on the link.</summary>
public sealed record LinkBehaviour
{
    /// <summary>Function codes the device implements; null means every public code. Others give exception 01.</summary>
    public List<byte>? SupportedFunctions { get; init; }

    /// <summary>The device's own quantity limit per function code, often lower than [MB-AP]. Over the limit gives exception 03.</summary>
    public Dictionary<byte, int>? MaxQuantity { get; init; }

    /// <summary>Fixed reply delay in ms, plus up to <see cref="ReplyDelayJitterMs"/> random extra.</summary>
    public int ReplyDelayMs { get; init; }
    public int ReplyDelayJitterMs { get; init; }

    /// <summary>Exception returned when a master writes a read-only point (devices differ: 02 or 03).</summary>
    public ExceptionCode ReadOnlyWriteException { get; init; } = ExceptionCode.IllegalDataAddress;

    /// <summary>Exception for reading or writing only part of a whole-only point.</summary>
    public ExceptionCode PartialAccessException { get; init; } = ExceptionCode.IllegalDataAddress;

    /// <summary>Requests that arrive sooner than this after the previous one are ignored (the device isn't ready).</summary>
    public int MinRequestGapMs { get; init; }

    /// <summary>The device's factory slave address / Unit ID.</summary>
    public byte? DefaultUnitId { get; init; }

    /// <summary>Links the real device has: "rtu", "ascii", "tcp".</summary>
    public List<string>? Transports { get; init; }

    public SerialDefaults? Serial { get; init; }
}

/// <summary>A run of addresses in one table.</summary>
public sealed record RegisterBlock
{
    public DataTable Table { get; init; }
    public ushort Start { get; init; }
    public int Count { get; init; } = 1;
    public PointAccess Access { get; init; } = PointAccess.ReadWrite;
    public string? Name { get; init; }

    /// <summary>Initial values from <see cref="Start"/>; shorter lists leave the rest 0. For bits, non-zero is ON.</summary>
    public ushort[]? Values { get; init; }

    /// <summary>Makes every address in the block follow a generated value.</summary>
    public ValueSource? Source { get; init; }
}

public enum ValueSourceKind
{
    /// <summary>Keeps whatever was last written.</summary>
    Fixed,
    /// <summary>Counts up by one every period, wrapping from Max back to Min.</summary>
    Counter,
    /// <summary>Linear Min → Max over one period, then restarts.</summary>
    Ramp,
    /// <summary>Sine between Min and Max with the given period.</summary>
    Sine,
    /// <summary>A new random value between Min and Max on every read.</summary>
    Random,
    /// <summary>
    /// Computed by <see cref="ValueSource.Formula"/> on every read: <c>t</c> (seconds), <c>value</c> (what was
    /// last written to the address), hr(n)/ir(n)/coil(n)/di(n) (other addresses), s16(), rand() …
    /// </summary>
    Formula,
}

/// <summary>
/// A generated value, evaluated when the point is read. Negative results are stored as 16-bit two's
/// complement. For bit tables the result is ON when non-zero.
/// </summary>
public sealed record ValueSource
{
    public ValueSourceKind Kind { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double PeriodMs { get; init; } = 10_000;

    /// <summary>For <see cref="ValueSourceKind.Formula"/>, e.g. "hr(0) * 2" or "value + t".</summary>
    public string? Formula { get; init; }

    private static readonly string[] Kinds = ["fixed", "counter", "ramp", "sine", "random"];

    /// <summary>
    /// The text form used by the Simulator tab, <c>mbtb simulate --source</c> and project files:
    /// <c>sine,min=0,max=1000,period=5000</c> (counter, ramp, sine, random, fixed; period in ms), or a formula
    /// such as <c>hr(100) / 10</c>.
    /// </summary>
    public static ValueSource Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0) throw new FormatException("Give a function (counter, ramp, sine, random) or a formula.");
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        var kind = Array.IndexOf(Kinds, parts[0].ToLowerInvariant());
        if (kind < 0)
        {
            var error = Emulation.Expression.TryParse(text, out var expr, out var e) ? null : e;
            if (error is not null) throw new FormatException(error);
            if (expr!.Names.Count > 0)
                throw new FormatException($"'{expr.Names.First()}' isn't a function or something a formula can read here; use counter, ramp, sine, random, or a formula with t, value, hr(n), ir(n), coil(n), di(n).");
            return new ValueSource { Kind = ValueSourceKind.Formula, Formula = text };
        }

        var source = new ValueSource { Kind = (ValueSourceKind)kind };
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=');
            var key = (eq < 0 ? part : part[..eq]).Trim().ToLowerInvariant();
            var valueText = eq < 0 ? "" : part[(eq + 1)..].Trim();
            if (!double.TryParse(valueText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                throw new FormatException($"'{part}': give {key}=NUMBER.");
            source = key switch
            {
                "min" => source with { Min = v },
                "max" => source with { Max = v },
                "period" or "periodms" => v > 0 ? source with { PeriodMs = v } : throw new FormatException("period must be above 0 ms."),
                _ => throw new FormatException($"'{key}' isn't a setting; use min, max and period (ms)."),
            };
        }
        return source;
    }

    public override string ToString()
    {
        if (Kind == ValueSourceKind.Formula) return Formula ?? "";
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return Kind switch
        {
            ValueSourceKind.Fixed => "fixed",
            ValueSourceKind.Random => string.Create(ci, $"random,min={Min},max={Max}"),
            _ => string.Create(ci, $"{Kind.ToString().ToLowerInvariant()},min={Min},max={Max},period={PeriodMs}"),
        };
    }
}

/// <summary>
/// A value source for a run of addresses, as typed: <c>hr:100=sine,min=0,max=1000,period=5000</c>,
/// <c>ir:0-9=random,max=50</c> or <c>hr:5=hr(4) * 2</c>. Tables: hr, ir, coil, di.
/// </summary>
public sealed record SourceRule(DataTable Table, ushort Start, int Count, ValueSource Source)
{
    public static SourceRule Parse(string text)
    {
        var eq = text.IndexOf('=');
        var colon = text.IndexOf(':');
        if (colon < 0 || eq < colon)
            throw new FormatException($"'{text}': use TABLE:ADDRESS[-END]=SOURCE, e.g. hr:100=sine,max=1000 or hr:5=hr(4) * 2.");
        var table = text[..colon].Trim().ToLowerInvariant() switch
        {
            "hr" or "holding" => DataTable.HoldingRegisters,
            "ir" or "input" => DataTable.InputRegisters,
            "coil" or "coils" => DataTable.Coils,
            "di" or "discrete" => DataTable.DiscreteInputs,
            var t => throw new FormatException($"'{t}' isn't a table; use hr, ir, coil or di."),
        };
        var range = text[(colon + 1)..eq].Trim();
        var dash = range.IndexOf('-');
        var start = Address(dash < 0 ? range : range[..dash]);
        var end = dash < 0 ? start : Address(range[(dash + 1)..]);
        if (end < start) throw new FormatException($"'{range}': the end address is before the start.");
        return new SourceRule(table, (ushort)start, end - start + 1, ValueSource.Parse(text[(eq + 1)..]));
    }

    private static int Address(string text)
    {
        text = text.Trim();
        var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var a)
            : int.TryParse(text, System.Globalization.NumberStyles.None, null, out a);
        return ok && a is >= 0 and <= 0xFFFF ? a : throw new FormatException($"'{text}' isn't an address 0–65535.");
    }

    /// <summary>Attaches the source to every address in the range.</summary>
    public void ApplyTo(DataStore data)
    {
        for (var i = 0; i < Count; i++) data.SetSource(Table, (ushort)(Start + i), Source);
    }

    /// <summary>
    /// Takes the source off every address in the range that still has it; where the profile's own block
    /// has a source, that one applies again.
    /// </summary>
    public void RemoveFrom(DataStore data, DeviceProfile? profile = null)
    {
        for (var i = 0; i < Count; i++)
        {
            var a = Start + i;
            if (data.GetSource(Table, (ushort)a) != Source) continue;
            var own = profile?.Blocks.LastOrDefault(b => b.Table == Table && a >= b.Start && a < b.Start + b.Count && b.Source is not null)?.Source;
            data.SetSource(Table, (ushort)a, own);
        }
    }

    public static string TableName(DataTable table) => table switch
    {
        DataTable.HoldingRegisters => "hr",
        DataTable.InputRegisters => "ir",
        DataTable.Coils => "coil",
        _ => "di",
    };

    public override string ToString() =>
        $"{TableName(Table)}:{Start}{(Count > 1 ? $"-{Start + Count - 1}" : "")}={Source}";
}

public sealed record FileDefinition
{
    public ushort FileNumber { get; init; } = 1;

    /// <summary>Number of records (registers); the most [MB-AP] allows is 10000 (0–9999).</summary>
    public int Records { get; init; } = ModbusLimits.MaxFileRecordNumber + 1;
}

public sealed record FifoDefinition
{
    public ushort PointerAddress { get; init; }
    public ushort[] Values { get; init; } = [];
}
