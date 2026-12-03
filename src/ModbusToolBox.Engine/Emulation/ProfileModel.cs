using System.Text.Json.Serialization;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Emulation;

public enum OutOfRangeBehaviour
{
    /// <summary>Exception 03 Illegal Data Value; nothing is written.</summary>
    Reject,
    /// <summary>Write the nearest allowed value, as some devices silently do.</summary>
    Clamp,
}

/// <summary>
/// One named value in the register map (PLAN.md §3.3): where it is, its type and scaling, who may write it
/// and within what range, and where its value comes from. Engineering value = raw × Scale + Offset.
/// </summary>
public sealed record PointDefinition
{
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public string? Unit { get; init; }
    public DataTable Table { get; init; } = DataTable.HoldingRegisters;
    public ushort Address { get; init; }

    /// <summary>Register type: u16, s16, u32, s32, f32, u64, s64, f64, bcd, hex, bin or ascii. Ignored for coils and discrete inputs.</summary>
    public ValueFormat Type { get; init; } = ValueFormat.U16;

    /// <summary>Word order for 32/64-bit types: abcd (big-endian, [MB-AP] §4.2), cdab, badc or dcba.</summary>
    public string Order { get; init; } = "abcd";

    /// <summary>Registers used by an ascii point (2 characters each).</summary>
    public int? Size { get; init; }

    public double Scale { get; init; } = 1;
    public double Offset { get; init; }
    public PointAccess Access { get; init; } = PointAccess.ReadWrite;

    /// <summary>Allowed range for writes, in engineering units.</summary>
    public double? Min { get; init; }
    public double? Max { get; init; }
    public OutOfRangeBehaviour OutOfRange { get; init; } = OutOfRangeBehaviour.Reject;

    /// <summary>A multi-register value that must be read or written as a whole; partial access gives an exception.</summary>
    public bool WholeOnly { get; init; }

    /// <summary>Starting value in engineering units (numeric types), or <see cref="Text"/> for ascii.</summary>
    public double? Value { get; init; }
    public string? Text { get; init; }

    /// <summary>Where the value comes from when it isn't just what was last written.</summary>
    public PointSource? Source { get; init; }

    /// <summary>Kept over a power cycle (settings); other points go back to <see cref="Value"/>.</summary>
    public bool NonVolatile { get; init; }

    /// <summary>Labels for values, e.g. {"0": "Stopped", "1": "Running"}.</summary>
    public Dictionary<string, string>? Enum { get; init; }

    /// <summary>Names of single bits, e.g. {"Overtemperature": 3}.</summary>
    public Dictionary<string, int>? Bits { get; init; }

    [JsonIgnore]
    public bool IsBit => Table is DataTable.Coils or DataTable.DiscreteInputs;

    /// <summary>Addresses the point uses.</summary>
    [JsonIgnore]
    public int Width => IsBit ? 1 : Type == ValueFormat.Ascii ? Math.Max(1, Size ?? 1) : ValueFormats.Width(Type);

    [JsonIgnore]
    public WordOrder WordOrder => ValueFormats.ParseWordOrder(Order);

    public bool Covers(DataTable table, int address) => table == Table && address >= Address && address < Address + Width;

    public bool Overlaps(DataTable table, int start, int count) =>
        table == Table && start < Address + Width && Address < start + count;

    public override string ToString() => $"{Name} ({Table} {Address}{(Width > 1 ? $"–{Address + Width - 1}" : "")})";
}

public enum PointSourceKind
{
    /// <summary>Keeps whatever was last written.</summary>
    Fixed,
    /// <summary>Counts up by one every period between Min and Max, then wraps.</summary>
    Counter,
    /// <summary>Linear Min → Max over one period, then restarts.</summary>
    Ramp,
    /// <summary>Sine between Min and Max with the given period.</summary>
    Sine,
    /// <summary>A new random value between Min and Max on every read.</summary>
    Random,
    /// <summary>Wanders by up to ±Step every period, staying between Min and Max.</summary>
    RandomWalk,
    /// <summary>Computed from other points, t, state … (see <see cref="Expression"/>).</summary>
    Formula,
    /// <summary>Plays back a CSV column, one row every period, looping.</summary>
    Playback,
}

/// <summary>A generated value, in engineering units, worked out before each request.</summary>
public sealed record PointSource
{
    public PointSourceKind Kind { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double PeriodMs { get; init; } = 10_000;
    public double Step { get; init; } = 1;
    public string? Formula { get; init; }

    /// <summary>Playback: CSV file (relative to the profile file) and column name or 0-based index.</summary>
    public string? File { get; init; }
    public string? Column { get; init; }
}

/// <summary>
/// States the device moves through (e.g. Stopped → Starting → Running → Fault). Transitions fire on
/// timers or conditions; write rules can also move the device to a state.
/// </summary>
public sealed record StateMachineDefinition
{
    /// <summary>Point that shows the current state's <see cref="StateDefinition.Value"/>.</summary>
    public string? Point { get; init; }
    public string Initial { get; init; } = "";
    public List<StateDefinition> States { get; init; } = [];
    public List<TransitionDefinition> Transitions { get; init; } = [];
}

public sealed record StateDefinition
{
    public string Name { get; init; } = "";

    /// <summary>Written to the state point on entry.</summary>
    public double? Value { get; init; }

    /// <summary>While in this state every request gets this exception (06 Busy, 04 Failure …) [MB-AP] §7.</summary>
    public ExceptionCode? Exception { get; init; }

    /// <summary>Points set on entry: point name → formula.</summary>
    public Dictionary<string, Formula>? Set { get; init; }
}

public sealed record TransitionDefinition
{
    /// <summary>State the transition leaves, or "*" for any state.</summary>
    public string From { get; init; } = "*";
    public string To { get; init; } = "";

    /// <summary>Fires this long after entering the From state.</summary>
    public double? AfterMs { get; init; }

    /// <summary>Fires when this formula is true (checked before every request). With AfterMs, both must hold.</summary>
    public string? When { get; init; }
}

/// <summary>What happens when a master writes a point: command registers, latches, self-clearing bits.</summary>
public sealed record WriteRule
{
    public string Point { get; init; } = "";

    /// <summary>Only when the written value equals this (engineering units). Null matches any write.</summary>
    public double? WhenValue { get; init; }

    /// <summary>Only when this formula is true, e.g. state == "Stopped". "value" is what was written.</summary>
    public string? Condition { get; init; }

    public List<WriteAction> Actions { get; init; } = [];
}

public sealed record WriteAction
{
    /// <summary>Point to set to <see cref="Value"/> (a formula; "value" is what was written).</summary>
    public string? Set { get; init; }
    public Formula? Value { get; init; }

    /// <summary>Go to this state.</summary>
    public string? State { get; init; }

    /// <summary>Set the written point back to 0 (a command register that clears itself).</summary>
    public bool Clear { get; init; }

    /// <summary>Power-cycle the device: volatile points back to their start values, counters cleared.</summary>
    public bool PowerCycle { get; init; }
}

/// <summary>Non-compliant behaviour some real devices have (PLAN.md §3.3).</summary>
public enum QuirkKind
{
    /// <summary>Answers every Unit ID on Modbus/TCP, not only its own.</summary>
    IgnoresUnitId,
    /// <summary>Replies to serial broadcasts (address 0).</summary>
    AnswersBroadcast,
    /// <summary>On Modbus/TCP only answers the Unit IDs in <see cref="Quirk.Units"/> (often 1 or 255).</summary>
    AcceptedUnitIds,
    /// <summary>Waits <see cref="Quirk.Value"/> ms more before answering writes.</summary>
    ExtraWriteDelay,
    /// <summary>Byte count off by one in read replies for more than <see cref="Quirk.Value"/> registers or bits.</summary>
    WrongByteCountAbove,
    /// <summary>Closes the TCP connection after <see cref="Quirk.Value"/> seconds without a request.</summary>
    IdleDisconnect,
    /// <summary>Accepts only one TCP client at a time; others are closed straight away.</summary>
    SingleTcpClient,
}

public sealed record Quirk
{
    public QuirkKind Kind { get; init; }
    public int Value { get; init; }
    public List<byte>? Units { get; init; }
    public string? Note { get; init; }

    /// <summary>The rule the quirk breaks.</summary>
    [JsonIgnore]
    public string Breaks => Kind switch
    {
        QuirkKind.IgnoresUnitId => "[MB-TCP]: a server behind a gateway must route by Unit ID; a direct server should still answer only the IDs it serves.",
        QuirkKind.AnswersBroadcast => "[MB-SL]: broadcast requests (address 0) never get a reply.",
        QuirkKind.AcceptedUnitIds => "[MB-TCP]: a direct server should accept 0xFF (or any ID) and not insist on one value.",
        QuirkKind.ExtraWriteDelay => "Not a rule break, but slower than masters with tight timeouts expect.",
        QuirkKind.WrongByteCountAbove => "[MB-AP] §6.1–6.4: the byte count must equal the data that follows.",
        QuirkKind.IdleDisconnect => "[MB-TCP]: a server should keep connections open; masters may poll slowly.",
        QuirkKind.SingleTcpClient => "[MB-TCP] recommends serving several connections at once.",
        _ => "",
    };

    public override string ToString() => Kind switch
    {
        QuirkKind.AcceptedUnitIds => $"{Kind} {string.Join(",", Units ?? [])}",
        QuirkKind.ExtraWriteDelay => $"{Kind} {Value} ms",
        QuirkKind.WrongByteCountAbove => $"{Kind} {Value}",
        QuirkKind.IdleDisconnect => $"{Kind} {Value} s",
        _ => Kind.ToString(),
    };
}

/// <summary>Default serial settings of the device, for plant files and documentation.</summary>
public sealed record SerialDefaults
{
    public int BaudRate { get; init; } = 19200;
    public string Parity { get; init; } = "even";
    public int DataBits { get; init; } = 8;
    public int StopBits { get; init; } = 1;
}
