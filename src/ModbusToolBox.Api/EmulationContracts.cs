namespace ModbusToolBox.Api;

/// <summary>
/// Body of <c>POST /emulation/start</c> and <c>POST /simulator/start</c>. Give a plant file, or a listener
/// (<c>tcp</c> or <c>udp</c>) with an optional profile and units; with neither, the project's Emulation (or
/// Simulator) setup runs. Faults and value sources are added on top of any of them.
/// </summary>
public sealed record ApiPlantStart
{
    /// <summary>A plant file (JSON) under a folder the API may open.</summary>
    public string? Plant { get; init; }

    /// <summary>Without a plant: <c>library:ID</c>, a library ID or a profile file. Default: the generic device.</summary>
    public string? Profile { get; init; }

    /// <summary>Without a plant: listen for TCP masters on <c>[address:]port</c>; port 0 picks a free one.</summary>
    public string? Tcp { get; init; }

    /// <summary>Without a plant: listen for UDP requests on <c>[address:]port</c>.</summary>
    public string? Udp { get; init; }

    /// <summary>Without a plant: unit addresses, e.g. <c>1</c>, <c>1-4</c> or <c>1,2,7</c>. Default 1.</summary>
    public string? Units { get; init; }

    /// <summary>Without a plant: MBAP requests for units not served: <c>ignore</c>, <c>0a</c> or <c>0b</c>.</summary>
    public string? UnknownUnit { get; init; }

    /// <summary>Fault rules in the simulator's syntax (e.g. <c>exception=6,every=3</c>), on every endpoint.</summary>
    public List<string>? Faults { get; init; }

    /// <summary>Value sources, e.g. <c>hr:0=sine,max=1000,period=5000</c>, on every device.</summary>
    public List<string>? Sources { get; init; }
}

/// <summary>A running emulation or simulator (<c>GET /emulation</c>, <c>GET /simulator</c>).</summary>
/// <param name="Running">False when nothing runs; the other fields are then empty.</param>
/// <param name="Name">The plant's name.</param>
/// <param name="Endpoints">Where it listens.</param>
/// <param name="Devices">The devices, by the id the other routes use.</param>
/// <param name="Requests">Requests answered (or not) since it started.</param>
public sealed record ApiPlantStatus(bool Running, string? Name, IReadOnlyList<ApiPlantEndpoint> Endpoints, IReadOnlyList<ApiEmulatedDevice> Devices, long Requests);

/// <summary>One listener of a running plant.</summary>
/// <param name="Name">The endpoint's name or description.</param>
/// <param name="Listening">What it listens on, e.g. <c>TCP 127.0.0.1:1502</c>.</param>
/// <param name="Port">The TCP or UDP port it got (useful after port 0), else null.</param>
public sealed record ApiPlantEndpoint(string Name, string Listening, int? Port);

/// <summary>An emulated device.</summary>
/// <param name="Id">Its name in the plant, else its unit address; <c>-e2</c> etc. is added when two endpoints share one.</param>
/// <param name="Name">Its name in the plant file, if any.</param>
/// <param name="Unit">Unit address.</param>
/// <param name="Endpoint">The endpoint it answers on.</param>
/// <param name="Profile">The profile's name.</param>
/// <param name="State">The state machine's current state, or null without one.</param>
/// <param name="States">Every state of the state machine.</param>
/// <param name="Points">How many points the profile has.</param>
/// <param name="Replay">True when it replays a capture.</param>
public sealed record ApiEmulatedDevice(string Id, string? Name, int Unit, string Endpoint, string Profile, string? State,
    IReadOnlyList<string> States, int Points, bool Replay);

/// <summary>A point of an emulated device, as the device sees it.</summary>
/// <param name="Name">Point name.</param>
/// <param name="Value">Value in engineering units; null for text points.</param>
/// <param name="Text">The text of an ascii point.</param>
/// <param name="Display">As shown to people: scaled, with unit and enum label.</param>
/// <param name="Raw">The registers or bit behind it.</param>
/// <param name="Unit">Engineering unit.</param>
public sealed record ApiEmulatedPoint(string Name, double? Value, string? Text, string Display, string Raw, string? Unit);

/// <summary>Body of <c>POST …/devices/{id}/state</c>.</summary>
public sealed record ApiForceState(string State);

/// <summary>Body of <c>POST …/devices/{id}/faults</c>.</summary>
/// <param name="Rule">A fault in the simulator's syntax, e.g. <c>exception=6,every=3</c> or <c>delay=500,fc=3</c>; it applies to this device only.</param>
public sealed record ApiFaultAdd(string Rule);

/// <summary>A fault rule that applies to a device.</summary>
/// <param name="Rule">The rule in the simulator's syntax.</param>
/// <param name="Scope"><c>device</c> (only this unit; removed by <c>DELETE …/faults</c>) or <c>endpoint</c> (every unit on the endpoint).</param>
/// <param name="Fired">How often it has fired.</param>
public sealed record ApiFault(string Rule, string Scope, long Fired);

/// <summary>Body of <c>PUT …/devices/{id}/registers</c>: values put straight into a device's tables, with no write rules run.</summary>
public sealed record ApiRegisterWrite
{
    public ApiTable Table { get; init; } = ApiTable.Holding;
    public int Address { get; init; }

    /// <summary>Register values (holding or input).</summary>
    public ushort[]? Registers { get; init; }

    /// <summary>Bit values (coils or discrete inputs).</summary>
    public bool[]? Bits { get; init; }
}

/// <summary>A device's table contents.</summary>
public sealed record ApiRegisters(string Device, ApiTable Table, int Address, ushort[]? Registers, bool[]? Bits);

/// <summary>One entry of an activity log, and the payload of the <c>emulation</c> event topic.</summary>
/// <param name="Seq">Increasing number; pass the last one as <c>after</c> to get only newer entries.</param>
/// <param name="Time">UTC time (ISO 8601).</param>
/// <param name="TimestampUs">Microseconds since 1970, the clock of the traffic logs.</param>
/// <param name="Source"><c>emulation</c> or <c>simulator</c>.</param>
/// <param name="Endpoint">The endpoint it happened on.</param>
/// <param name="Device">The device id, when one device is concerned.</param>
/// <param name="Unit">Unit address of the request.</param>
/// <param name="Kind"><c>request</c>, <c>framingError</c>, <c>connected</c>, <c>disconnected</c> or <c>note</c> (state changes, write rules, power cycles).</param>
/// <param name="Link">The master's address, when known.</param>
/// <param name="Request">What was asked, e.g. "Read Holding Registers 0 ×10".</param>
/// <param name="Reply">What was answered, or "no reply".</param>
/// <param name="Faults">Faults that fired on this request.</param>
/// <param name="Note">Extra detail.</param>
public sealed record ApiActivity(long Seq, string Time, long TimestampUs, string Source, string Endpoint, string? Device, int? Unit,
    string Kind, string? Link, string? Request, string? Reply, IReadOnlyList<string> Faults, string? Note);

