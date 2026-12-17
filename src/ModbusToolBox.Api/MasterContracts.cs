using System.Text.Json;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Api;

/// <summary>A Modbus data table that can be read.</summary>
public enum ApiTable
{
    /// <summary>Holding registers (FC 03).</summary>
    Holding,
    /// <summary>Input registers (FC 04).</summary>
    Input,
    /// <summary>Coils (FC 01).</summary>
    Coils,
    /// <summary>Discrete inputs (FC 02).</summary>
    Discrete,
}

/// <summary>A Modbus data table that can be written.</summary>
public enum ApiWriteTable
{
    /// <summary>Holding registers (FC 06, or FC 16 for several).</summary>
    Holding,
    /// <summary>Coils (FC 05, or FC 15 for several).</summary>
    Coils,
}

/// <summary>Register order of 32- and 64-bit values: abcd is big-endian [MB-AP] §4.2; the others are vendor orders.</summary>
public enum ApiWordOrder { Abcd, Cdab, Badc, Dcba }

/// <summary>Read a range of one table, as <c>mbtb read</c>.</summary>
public sealed record ApiReadRequest
{
    /// <summary>Unit ID (slave address), 0–255.</summary>
    public int Unit { get; init; } = 1;

    /// <summary>The table to read.</summary>
    public ApiTable Table { get; init; } = ApiTable.Holding;

    /// <summary>First address, 0-based (register 40001 is address 0).</summary>
    public int Address { get; init; }

    /// <summary>Number of values of <c>type</c> (bits for coils and discrete inputs, registers for ascii).</summary>
    public int Count { get; init; } = 1;

    /// <summary>How registers are decoded into values; ignored for coils and discrete inputs.</summary>
    public ValueFormat Type { get; init; } = ValueFormat.U16;

    /// <summary>Register order for 32- and 64-bit types.</summary>
    public ApiWordOrder WordOrder { get; init; } = ApiWordOrder.Abcd;
}

/// <summary>The values read.</summary>
/// <param name="Connection">The connection used.</param>
/// <param name="Unit">The unit asked.</param>
/// <param name="Function">The function code sent, e.g. "ReadHoldingRegisters (0x03)".</param>
/// <param name="Address">The first address read.</param>
/// <param name="Quantity">Registers or bits read.</param>
/// <param name="Registers">The registers as received (register tables).</param>
/// <param name="Bits">The bits (coils and discrete inputs).</param>
/// <param name="Values">The registers decoded as the request's type (null for one that isn't valid, e.g. bad BCD). 64-bit integers beyond 2^53 lose precision; the registers are exact.</param>
/// <param name="Text">The text of an ascii read.</param>
/// <param name="RoundTripMs">From the end of the request to the first byte of the reply.</param>
/// <param name="Attempts">Tries it took, with the connection's retries.</param>
public sealed record ApiReadResult(string Connection, int Unit, string Function, int Address, int Quantity,
    ushort[]? Registers, bool[]? Bits, double?[]? Values, string? Text, double? RoundTripMs, int Attempts);

/// <summary>
/// Write coils or holding registers, as <c>mbtb write</c>. Give exactly one of <c>registers</c>,
/// <c>values</c>, <c>text</c> (holding registers) or <c>coils</c> (coils).
/// </summary>
public sealed record ApiWriteRequest
{
    /// <summary>Unit ID, 0–255. 0 on a serial line is a broadcast: nothing answers it.</summary>
    public int Unit { get; init; } = 1;

    /// <summary>The table to write.</summary>
    public ApiWriteTable Table { get; init; } = ApiWriteTable.Holding;

    /// <summary>First address, 0-based.</summary>
    public int Address { get; init; }

    /// <summary>Raw register values.</summary>
    public ushort[]? Registers { get; init; }

    /// <summary>Values of <c>type</c>, each encoded into its registers.</summary>
    public double[]? Values { get; init; }

    /// <summary>Text, two characters per register.</summary>
    public string? Text { get; init; }

    /// <summary>Coil states.</summary>
    public bool[]? Coils { get; init; }

    /// <summary>How <c>values</c> are encoded (hex and bin mean u16).</summary>
    public ValueFormat Type { get; init; } = ValueFormat.U16;

    /// <summary>Register order for 32- and 64-bit types.</summary>
    public ApiWordOrder WordOrder { get; init; } = ApiWordOrder.Abcd;

    /// <summary>Always use FC 15/16, even for one coil or register.</summary>
    public bool Multiple { get; init; }
}

/// <summary>A write that went through.</summary>
/// <param name="Connection">The connection used.</param>
/// <param name="Unit">The unit written to.</param>
/// <param name="Point">The point written, for a point write.</param>
/// <param name="Function">The function code sent.</param>
/// <param name="Address">The first address written.</param>
/// <param name="Quantity">Registers or coils written.</param>
/// <param name="Confirmed">The device confirmed it; false for a broadcast, which nothing answers.</param>
/// <param name="RoundTripMs">From the end of the request to the first byte of the reply.</param>
/// <param name="Attempts">Tries it took.</param>
public sealed record ApiWriteResult(string Connection, int Unit, string? Point, string Function, int Address, int Quantity,
    bool Confirmed, double? RoundTripMs, int Attempts);

/// <summary>Send any request PDU and get the reply PDU back.</summary>
public sealed record ApiRawRequest
{
    /// <summary>Unit ID, 0–255.</summary>
    public int Unit { get; init; } = 1;

    /// <summary>The request PDU in hex, function code first, e.g. "03 0000 000A". Spaces, '-' and ':' are ignored.</summary>
    public string Pdu { get; init; } = "";
}

/// <summary>What came back for a raw request. An exception reply is a reply: it comes with status 200.</summary>
/// <param name="Connection">The connection used.</param>
/// <param name="Unit">The unit asked.</param>
/// <param name="Function">The function code sent.</param>
/// <param name="RequestPdu">The PDU sent, in hex.</param>
/// <param name="ResponsePdu">The reply PDU in hex; null when no reply is expected (broadcast, listen-only).</param>
/// <param name="Outcome">success, exceptionResponse or noResponseExpected.</param>
/// <param name="ModbusException">The exception the device answered with, if it did.</param>
/// <param name="RoundTripMs">From the end of the request to the first byte of the reply.</param>
/// <param name="Attempts">Tries it took.</param>
public sealed record ApiRawResult(string Connection, int Unit, string Function, string RequestPdu, string? ResponsePdu,
    string Outcome, ApiModbusException? ModbusException, double? RoundTripMs, int Attempts);

/// <summary>A connection the API can use.</summary>
/// <param name="Name">Its name, used in the routes.</param>
/// <param name="Link">The link, e.g. "TCP 192.168.1.20:502".</param>
/// <param name="Source">The project's, or added through the API.</param>
/// <param name="AllowWrites">Writes are allowed on it.</param>
/// <param name="Open">Its link is open now.</param>
public sealed record ApiConnection(string Name, string Link, ApiConnectionSource Source, bool AllowWrites, bool Open);

/// <summary>A device of the project.</summary>
/// <param name="Name">Its name, used in the routes.</param>
/// <param name="Connection">Its connection.</param>
/// <param name="Unit">Its unit ID.</param>
/// <param name="Profile">Its profile (library:id or a path relative to the project).</param>
/// <param name="Points">The points of its tag map; null means all of the profile's.</param>
public sealed record ApiDevice(string Name, string? Connection, int Unit, string? Profile, IReadOnlyList<string>? Points);

/// <summary>A project file to open.</summary>
public sealed record ApiOpenProject
{
    /// <summary>Path of the .mbtb.json file; must be under a folder the API may open (relative paths start there).</summary>
    public string Path { get; init; } = "";
}

/// <summary>One point read through a device's profile.</summary>
/// <param name="Name">The point.</param>
/// <param name="Value">Engineering value (raw × scale + offset); null for text or when the read failed.</param>
/// <param name="Text">The text of an ascii point.</param>
/// <param name="Display">As the app shows it: "Running (1)", "230.5 V", or the error.</param>
/// <param name="Unit">Engineering unit, e.g. "V".</param>
/// <param name="Raw">The registers (or 0/1 for a bit) as received.</param>
/// <param name="Error">Why it has no value.</param>
public sealed record ApiPointValue(string Name, double? Value, string? Text, string Display, string? Unit, ushort[] Raw, string? Error);

/// <summary>Points read through a device's profile, in as few requests as the limits allow.</summary>
/// <param name="Device">The device.</param>
/// <param name="Connection">Its connection.</param>
/// <param name="Unit">Its unit ID.</param>
/// <param name="Profile">The profile's name.</param>
/// <param name="Points">The values; a point whose read failed has an error instead.</param>
public sealed record ApiPointsResult(string Device, string Connection, int Unit, string Profile, IReadOnlyList<ApiPointValue> Points);

/// <summary>A new value for a point.</summary>
public sealed record ApiPointWrite
{
    /// <summary>
    /// In engineering units (scaled back to raw by the profile), or an enum label, ON/OFF for a bit, 0x hex,
    /// or text for an ascii point. A JSON number, string or boolean.
    /// </summary>
    public JsonElement Value { get; init; }
}
