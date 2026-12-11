using System.Globalization;
using System.IO.Ports;
using System.Net;
using System.Text.Json;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>
/// A plant file (PLAN.md §3.3): many emulated devices together. Each endpoint is one link (a TCP port,
/// a UDP port or a serial port) with the devices behind it: several slave IDs on one RS-485 port
/// (multi-drop), several Unit IDs behind one TCP port (gateway-style), or one device per TCP port.
/// </summary>
public sealed record PlantFile
{
    public string Name { get; init; } = "Plant";
    public string? Description { get; init; }
    public List<PlantEndpoint> Endpoints { get; init; } = [];

    /// <summary>Folder of the plant file; profile, replay and playback paths are relative to it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BaseDirectory { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, DeviceProfile.JsonOptions);

    public static PlantFile FromJson(string json)
    {
        var plant = JsonSerializer.Deserialize<PlantFile>(json, DeviceProfile.JsonOptions) ?? throw new FormatException("Plant JSON is empty.");
        var errors = plant.Validate();
        if (errors.Count > 0) throw new FormatException(string.Join(Environment.NewLine, errors));
        return plant;
    }

    public static PlantFile Load(string path) =>
        FromJson(File.ReadAllText(path)) with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) };

    public void Save(string path) => File.WriteAllText(path, ToJson());

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Endpoints.Count == 0) errors.Add("The plant has no endpoints.");
        foreach (var (e, i) in Endpoints.Select((e, i) => (e, i + 1)))
        {
            var where = $"Endpoint {i}{(e.Name is null ? "" : $" ({e.Name})")}";
            var links = new[] { e.Tcp, e.Udp, e.Tls, e.Serial }.Count(x => x is not null);
            if (links != 1) errors.Add($"{where}: give exactly one of tcp, udp, tls or serial.");
            if (e.Tls is not null && e.Security?.Certificate is null) errors.Add($"{where}: a tls endpoint needs security.certificate.");
            if (e.Tls is null && e.Security is not null) errors.Add($"{where}: security is only used with tls.");
            if (e.Security?.Roles is { Count: > 0 } roles)
            {
                try { RoleAuthorization.Parse(roles); }
                catch (FormatException ex) { errors.Add($"{where}: {ex.Message}"); }
            }
            if (e.Framing is not null and not ("rtu" or "ascii" or "tcp")) errors.Add($"{where}: framing must be rtu, ascii or tcp.");
            if (e.Serial is not null && e.Framing == "tcp") errors.Add($"{where}: MBAP (tcp) framing isn't used on serial lines.");
            if (e.UnknownUnit is not ("ignore" or "0a" or "0b")) errors.Add($"{where}: unknownUnit must be ignore, 0a or 0b.");
            if (e.Parity is not ("none" or "even" or "odd")) errors.Add($"{where}: parity must be none, even or odd.");
            if (e.Devices.Count == 0) errors.Add($"{where} has no devices.");
            foreach (var dup in e.Devices.GroupBy(d => d.Unit).Where(g => g.Count() > 1))
                errors.Add($"{where}: unit {dup.Key} is used twice.");
            foreach (var d in e.Devices)
            {
                if (d.Unit == 0) errors.Add($"{where}: unit 0 is the broadcast address.");
                if (e.Serial is not null && d.Unit > 247) errors.Add($"{where}: serial addresses are 1–247 [MB-SL], not {d.Unit}.");
                if (d.Profile is not null && d.Replay is not null && !d.ReplayFallback)
                    errors.Add($"{where}, unit {d.Unit}: a profile with a replay is only used with replayFallback: true.");
            }
        }
        return errors;
    }
}

public sealed record PlantEndpoint
{
    public string? Name { get; init; }

    /// <summary>"[address:]port" to listen for Modbus/TCP masters, e.g. "1502" or "127.0.0.1:1502".</summary>
    public string? Tcp { get; init; }
    public string? Udp { get; init; }

    /// <summary>"[address:]port" to listen for Modbus/TCP Security [MB-SEC] masters (TLS), normally 802. Needs <see cref="Security"/>.</summary>
    public string? Tls { get; init; }

    /// <summary>Certificates and roles for a <see cref="Tls"/> endpoint.</summary>
    public PlantSecurity? Security { get; init; }

    /// <summary>Serial port name, e.g. "COM3".</summary>
    public string? Serial { get; init; }
    public int BaudRate { get; init; } = 19200;
    public string Parity { get; init; } = "even";
    public int? DataBits { get; init; }
    public int? StopBits { get; init; }

    /// <summary>rtu, ascii or tcp (MBAP). Default: rtu on serial, tcp on TCP/UDP.</summary>
    public string? Framing { get; init; }

    /// <summary>MBAP requests for Unit IDs not in the list: ignore, 0a or 0b.</summary>
    public string UnknownUnit { get; init; } = "ignore";

    /// <summary>Faults for every device on the endpoint, in the simulator's syntax (exception=6,every=10 …).</summary>
    public List<string>? Faults { get; init; }

    public List<PlantDevice> Devices { get; init; } = [];

    public FramingMode FramingMode => Framing switch
    {
        "rtu" => FramingMode.Rtu,
        "ascii" => FramingMode.Ascii,
        "tcp" => FramingMode.Tcp,
        _ => Serial is not null ? FramingMode.Rtu : FramingMode.Tcp,
    };

    public SerialSettings ToSerialSettings()
    {
        var parity = Parity switch { "none" => System.IO.Ports.Parity.None, "odd" => System.IO.Ports.Parity.Odd, _ => System.IO.Ports.Parity.Even };
        var stop = StopBits ?? (parity == System.IO.Ports.Parity.None ? 2 : 1);
        return new SerialSettings(Serial!, BaudRate, parity, DataBits ?? (FramingMode == FramingMode.Ascii ? 7 : 8),
            stop == 2 ? System.IO.Ports.StopBits.Two : System.IO.Ports.StopBits.One);
    }

    public string Describe() => Name ?? (Tcp is not null ? $"TCP {Tcp}" : Udp is not null ? $"UDP {Udp}" : Tls is not null ? $"TLS {Tls}" : $"{Serial} {BaudRate}");
}

/// <summary>[MB-SEC] settings of a TLS endpoint. File paths are relative to the plant file.</summary>
public sealed record PlantSecurity
{
    /// <summary>Server certificate with its key: .pfx/.p12, or PEM (key in the same file or <see cref="Key"/>).</summary>
    public string? Certificate { get; init; }
    public string? Key { get; init; }
    public string? Password { get; init; }

    /// <summary>CA certificate(s) client certificates must chain to (PEM, DER or PFX). Default: Windows trusted roots.</summary>
    public string? ClientCa { get; init; }

    /// <summary>[MB-SEC] mutual authentication; false lets clients without a certificate in (testing only).</summary>
    public bool RequireClientCertificate { get; init; } = true;

    /// <summary>Role rules, e.g. "operator=read,6", "engineer=*". None = any trusted client may do anything.</summary>
    public List<string>? Roles { get; init; }

    public TlsServerOptions ToServerOptions(string? baseDirectory)
    {
        string Full(string p) => Path.IsPathRooted(p) || baseDirectory is null ? p : Path.Combine(baseDirectory, p);
        return new TlsServerOptions
        {
            Certificate = ModbusSecurity.LoadCertificate(Full(Certificate!), Password, Key is null ? null : Full(Key)),
            TrustedClientRoots = ClientCa is null ? null : ModbusSecurity.LoadAuthorities(Full(ClientCa)),
            RequireClientCertificate = RequireClientCertificate,
        };
    }
}

public sealed record PlantDevice
{
    public byte Unit { get; init; } = 1;
    public string? Name { get; init; }

    /// <summary>library:id, a profile file (relative to the plant file), or null for the generic device.</summary>
    public string? Profile { get; init; }

    /// <summary>A capture (pcap/pcapng) whose device side is replayed instead of running the profile.</summary>
    public string? Replay { get; init; }

    /// <summary>Unit ID in the capture to replay (default: the busiest one).</summary>
    public byte? ReplayUnit { get; init; }

    /// <summary>Requests the capture doesn't have are answered by the profile instead of getting no reply.</summary>
    public bool ReplayFallback { get; init; }

    /// <summary>Faults for this device only (the unit filter is added for you).</summary>
    public List<string>? Faults { get; init; }

    /// <summary>Start values by point name, overriding the profile.</summary>
    public Dictionary<string, string>? Values { get; init; }

    /// <summary>Start state, overriding the profile's initial state.</summary>
    public string? State { get; init; }
}

/// <summary>One running endpoint of a plant.</summary>
public sealed record PlantEndpointRun(PlantEndpoint Definition, ModbusSimulator Simulator, SimulatorEndpoint Endpoint,
    IReadOnlyList<(PlantDevice Definition, SimulatedDevice Device)> Devices)
{
    public string Name => Definition.Describe();
}

/// <summary>Starts every endpoint of a plant file and stops them together.</summary>
public sealed class PlantRunner : IAsyncDisposable
{
    private readonly List<PlantEndpointRun> _endpoints = [];

    private PlantRunner(PlantFile plant) => Plant = plant;

    public PlantFile Plant { get; }
    public IReadOnlyList<PlantEndpointRun> Endpoints => _endpoints;

    /// <summary>Everything every endpoint does.</summary>
    public event Action<PlantEndpointRun, SimulatorActivity>? Activity;

    /// <summary>
    /// Starts the plant. <paramref name="openSerial"/> replaces real serial ports (tests use in-memory pipes).
    /// If one endpoint fails to start, the ones already started are stopped and the error is thrown.
    /// </summary>
    public static async Task<PlantRunner> StartAsync(PlantFile plant, Func<SerialSettings, IModbusTransport>? openSerial = null)
    {
        var errors = plant.Validate();
        if (errors.Count > 0) throw new FormatException(string.Join(Environment.NewLine, errors));

        var runner = new PlantRunner(plant);
        try
        {
            foreach (var e in plant.Endpoints) await runner.StartEndpointAsync(e, openSerial).ConfigureAwait(false);
        }
        catch
        {
            await runner.StopAsync().ConfigureAwait(false);
            throw;
        }
        return runner;
    }

    private async Task StartEndpointAsync(PlantEndpoint e, Func<SerialSettings, IModbusTransport>? openSerial)
    {
        var sim = new ModbusSimulator
        {
            UnknownUnit = e.UnknownUnit switch
            {
                "0a" => UnknownUnitPolicy.GatewayPathUnavailable,
                "0b" => UnknownUnitPolicy.GatewayTargetFailedToRespond,
                _ => UnknownUnitPolicy.Ignore,
            },
        };
        var devices = new List<(PlantDevice, SimulatedDevice)>();
        foreach (var d in e.Devices)
        {
            var where = $"{e.Describe()}, unit {d.Unit}";
            DeviceProfile profile;
            try
            {
                profile = d.Replay is not null && !d.ReplayFallback ? DeviceProfile.Generic() : ProfileLibrary.Resolve(d.Profile, Plant.BaseDirectory);
            }
            catch (Exception ex) when (ex is FormatException or JsonException or IOException)
            {
                throw new FormatException($"{where}: {ex.Message}", ex);
            }

            SimulatedDevice device;
            try { device = sim.AddDevice(d.Unit, profile); }
            catch (DeviceScriptException ex) { throw ex.WithPrefix(where); }
            if (d.Replay is { } capture)
            {
                var path = Path.IsPathRooted(capture) || Plant.BaseDirectory is null ? capture : Path.Combine(Plant.BaseDirectory, capture);
                device.Replay = ReplayScript.FromCapture(path, d.ReplayUnit, null,
                    d.ReplayFallback ? ReplayUnmatched.Profile : ReplayUnmatched.NoReply);
                if (device.Replay.Exchanges.Count == 0)
                    throw new FormatException($"{where}: {capture} has no requests{(d.ReplayUnit is { } ru ? $" for unit {ru}" : "")} to replay.");
            }
            if (device.Runtime is { } runtime)
            {
                foreach (var (name, value) in d.Values ?? [])
                {
                    try { runtime.SetPoint(name, value); }
                    catch (Exception ex) when (ex is ArgumentException or FormatException)
                    {
                        throw new FormatException($"{where}: values.{name}: {ex.Message}", ex);
                    }
                }
                if (d.State is { } state)
                {
                    try { runtime.ForceState(state); }
                    catch (ArgumentException ex) { throw new FormatException($"{where}: {ex.Message}", ex); }
                }
            }
            else if (d.Values is { Count: > 0 } || d.State is not null)
            {
                throw new FormatException($"{where}: values and state need a profile with points or a state machine.");
            }

            foreach (var f in d.Faults ?? [])
                sim.Faults.Add(ParseFault(f, where) with { UnitId = d.Unit });
            devices.Add((d, device));
        }
        foreach (var f in e.Faults ?? []) sim.Faults.Add(ParseFault(f, e.Describe()));

        SimulatorEndpoint endpoint;
        if (e.Tcp is { } tcp) endpoint = sim.StartTcp(ParseListen(tcp), e.FramingMode);
        else if (e.Udp is { } udp) endpoint = sim.StartUdp(ParseListen(udp), e.FramingMode);
        else if (e.Tls is { } tls)
        {
            TlsServerOptions options;
            try { options = e.Security!.ToServerOptions(Plant.BaseDirectory); }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException)
            {
                throw new FormatException($"{e.Describe()}: {ex.Message}", ex);
            }
            sim.Roles = e.Security.Roles is { Count: > 0 } roles ? RoleAuthorization.Parse(roles) : null;
            endpoint = sim.StartTls(ParseListen(tls), options, e.FramingMode);
        }
        else
        {
            var settings = e.ToSerialSettings();
            endpoint = openSerial is null
                ? await sim.StartSerialAsync(settings, e.FramingMode).ConfigureAwait(false)
                : await sim.StartAsync(openSerial(settings), e.FramingMode, SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter)).ConfigureAwait(false);
        }

        var run = new PlantEndpointRun(e, sim, endpoint, devices);
        sim.Activity += a => Activity?.Invoke(run, a);
        _endpoints.Add(run);
    }

    private static FaultRule ParseFault(string text, string where)
    {
        try { return FaultRule.Parse(text); }
        catch (FormatException ex) { throw new FormatException($"{where}: fault '{text}': {ex.Message}", ex); }
    }

    /// <summary>"port", "address:port", "*:port" or "localhost:port".</summary>
    public static IPEndPoint ParseListen(string text)
    {
        text = text.Trim();
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var only))
            return only is >= 0 and <= 65535 ? new IPEndPoint(IPAddress.Any, only) : throw new FormatException($"Bad port '{text}'.");
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535)
            throw new FormatException($"'{text}' is not [address:]port.");
        var host = text[..colon].Trim('[', ']');
        var address = host switch
        {
            "*" or "0.0.0.0" => IPAddress.Any,
            "localhost" => IPAddress.Loopback,
            _ => IPAddress.TryParse(host, out var a) ? a : throw new FormatException($"'{host}' is not an IP address of this computer."),
        };
        return new IPEndPoint(address, port);
    }

    public async Task StopAsync()
    {
        foreach (var e in _endpoints) await e.Endpoint.StopAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
