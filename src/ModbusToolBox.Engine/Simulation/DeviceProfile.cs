using System.Text.Json;
using System.Text.Json.Serialization;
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
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Name { get; init; } = "Generic device";
    public string? Description { get; init; }
    public DeviceIdentity Identity { get; init; } = new();
    public LinkBehaviour Link { get; init; } = new();

    /// <summary>Address ranges that exist. Addresses outside every block give exception 02.</summary>
    public List<RegisterBlock> Blocks { get; init; } = [];

    /// <summary>Files for FC 20/21 [MB-AP] §6.14–6.15. Unknown file numbers give exception 02.</summary>
    public List<FileDefinition> Files { get; init; } = [];

    /// <summary>FIFO queues for FC 24 [MB-AP] §6.18, keyed by the FIFO pointer address.</summary>
    public List<FifoDefinition> Fifos { get; init; } = [];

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
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static DeviceProfile FromJson(string json)
    {
        var profile = JsonSerializer.Deserialize<DeviceProfile>(json, JsonOptions)
                      ?? throw new FormatException("Profile JSON is empty.");
        if (profile.SchemaVersion > CurrentSchemaVersion)
            throw new FormatException($"Profile schema version {profile.SchemaVersion} is newer than this tool supports ({CurrentSchemaVersion}).");
        foreach (var b in profile.Blocks)
        {
            if (b.Count < 1 || b.Start + b.Count > 0x10000)
                throw new FormatException($"Block '{b.Name}' ({b.Table} {b.Start}, count {b.Count}) runs outside 0–65535.");
            if (b.Table is DataTable.DiscreteInputs or DataTable.InputRegisters && b.Access == PointAccess.WriteOnly)
                throw new FormatException($"Block '{b.Name}': {b.Table} can't be write-only; Modbus has no function to write them.");
        }
        return profile;
    }

    public static DeviceProfile Load(string path) => FromJson(File.ReadAllText(path));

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
