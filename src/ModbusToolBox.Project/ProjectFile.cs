using System.Globalization;
using System.IO.Ports;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Project;

/// <summary>
/// A project file (PLAN.md §3.10): the connections, devices with their tag maps, poll groups, simulator and
/// emulation setups, test sequences, monitor setup and log settings of one job, saved as JSON. Profile, plant,
/// sequence, certificate and log paths are relative to the project file, so a project folder can be copied whole.
/// </summary>
public sealed record ProjectFile
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>File extension the app offers; any .json works.</summary>
    public const string Extension = ".mbtb.json";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Name { get; init; } = "Project";
    public string? Description { get; init; }

    /// <summary>Links to devices (where a master connects), referred to by name.</summary>
    public List<ProjectConnection> Connections { get; init; } = [];

    /// <summary>Devices on those links, each with a profile used as its tag map.</summary>
    public List<ProjectDevice> Devices { get; init; } = [];

    public ProjectMaster? Master { get; init; }
    public ProjectSimulator? Simulator { get; init; }
    public ProjectEmulation? Emulation { get; init; }
    public ProjectTests? Tests { get; init; }
    public ProjectMonitor? Monitor { get; init; }

    /// <summary>Rolling traffic log for the master and the monitor.</summary>
    public ProjectLog? Log { get; init; }

    /// <summary>Folder of the project file; relative paths are resolved against it.</summary>
    [JsonIgnore]
    public string? BaseDirectory { get; init; }

    // ---------------- files ----------------

    public string ToJson() => JsonSerializer.Serialize(this, DeviceProfile.JsonOptions);

    public static ProjectFile FromJson(string json)
    {
        var project = JsonSerializer.Deserialize<ProjectFile>(json, DeviceProfile.JsonOptions) ?? throw new FormatException("Project JSON is empty.");
        if (project.SchemaVersion > CurrentSchemaVersion)
            throw new FormatException($"Project schema version {project.SchemaVersion} is newer than this tool supports ({CurrentSchemaVersion}).");
        var errors = project.Validate();
        if (errors.Count > 0)
            throw new FormatException(errors.Count == 1 ? errors[0] : $"{errors.Count} problems:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", errors));
        return project;
    }

    /// <summary>Loads and checks a project. Throws <see cref="FormatException"/>, <see cref="JsonException"/> or <see cref="IOException"/>.</summary>
    public static ProjectFile Load(string path) =>
        FromJson(File.ReadAllText(path)) with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) };

    public void Save(string path) => File.WriteAllText(path, ToJson());

    /// <summary>A path from the project as a full path (null stays null; library: references are kept).</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public string? Resolve(string? path) => ProjectPaths.Resolve(path, BaseDirectory);

    // ---------------- lookups ----------------

    public ProjectConnection GetConnection(string name) =>
        Connections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"No connection '{name}' in the project. It has: {Names(Connections.Select(c => c.Name))}.");

    public ProjectDevice GetDevice(string name) =>
        Devices.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"No device '{name}' in the project. It has: {Names(Devices.Select(d => d.Name))}.");

    /// <summary>The connection a device is on: its own, else the master's, else the only one.</summary>
    public ProjectConnection ConnectionFor(ProjectDevice device) =>
        device.Connection is { } c ? GetConnection(c) : DefaultConnection()
        ?? throw new KeyNotFoundException($"Device '{device.Name}' names no connection, and the project has {Connections.Count}.");

    /// <summary>The master's connection, else the only connection, else null.</summary>
    public ProjectConnection? DefaultConnection() =>
        Master?.Connection is { } m ? GetConnection(m) : Connections.Count == 1 ? Connections[0] : null;

    /// <summary>The device's profile, loaded (library:id, a file relative to the project, or a library id).</summary>
    public DeviceProfile LoadProfile(ProjectDevice device) =>
        ProfileLibrary.Resolve(device.Profile ?? throw new FormatException($"Device '{device.Name}' has no profile."), BaseDirectory);

    /// <summary>Rolling log settings for one source ("master" or "monitor"), or null when that log is off.</summary>
    public RollingLogOptions? LogOptions(string prefix) => Log is { } l && (prefix == "master" ? l.Master : prefix == "monitor" ? l.Monitor : true)
        ? l.ToOptions(prefix, BaseDirectory)
        : null;

    /// <summary>The emulation as a plant: the plant file, or one built from the profile and listen settings.</summary>
    public PlantFile? LoadEmulationPlant() => Emulation is { } e ? e.ToPlant(BaseDirectory) : null;

    private static string Names(IEnumerable<string> names) => names.Any() ? string.Join(", ", names.Select(n => $"'{n}'")) : "none";

    // ---------------- checking ----------------

    /// <summary>Problems with the file itself (not with the files it points to; see <see cref="ProjectChecker"/>).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        foreach (var dup in Connections.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Connection name '{dup.Key}' is used twice.");
        foreach (var dup in Devices.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Device name '{dup.Key}' is used twice.");
        foreach (var c in Connections)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) errors.Add("Every connection needs a name.");
            errors.AddRange(c.Validate($"Connection '{c.Name}'", server: false));
        }
        bool HasConnection(string? n) => n is null || Connections.Any(c => c.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        foreach (var d in Devices)
        {
            var where = $"Device '{d.Name}'";
            if (string.IsNullOrWhiteSpace(d.Name)) errors.Add("Every device needs a name.");
            if (!HasConnection(d.Connection)) errors.Add($"{where}: no connection '{d.Connection}'.");
            if (d.Unit is < 0 or > 255) errors.Add($"{where}: unit {d.Unit} is outside 0–255.");
            if (string.IsNullOrWhiteSpace(d.Profile)) errors.Add($"{where} needs a profile (library:id or a file).");
            if (d.IntervalMs < 10) errors.Add($"{where}: intervalMs must be at least 10.");
        }
        if (Master is { } m)
        {
            if (!HasConnection(m.Connection)) errors.Add($"Master: no connection '{m.Connection}'.");
            if (m.Device is { } dev && !Devices.Any(d => d.Name.Equals(dev, StringComparison.OrdinalIgnoreCase))) errors.Add($"Master: no device '{dev}'.");
            if (m.TimeoutMs < 10) errors.Add("Master: timeoutMs must be at least 10.");
            foreach (var (g, i) in m.PollGroups.Select((g, i) => (g, i + 1)))
                errors.AddRange(g.Validate($"Master poll group {i}{(g.Name is null ? "" : $" ({g.Name})")}"));
        }
        if (Simulator is { } s)
        {
            if (s.Listen is { } l) errors.AddRange(l.Validate("Simulator listen", server: true));
            errors.AddRange(Units(s.Units, "Simulator"));
            if (s.UnknownUnit is not ("ignore" or "0a" or "0b")) errors.Add("Simulator: unknownUnit must be ignore, 0a or 0b.");
            errors.AddRange(Faults(s.Faults, "Simulator"));
        }
        if (Emulation is { } e)
        {
            if (e.Plant is not null && (e.Profile is not null || e.Listen is not null || e.Replay is not null))
                errors.Add("Emulation: give a plant file, or a profile/replay with listen settings, not both.");
            if (e.Plant is null && (e.Profile is not null || e.Replay is not null) && e.Listen is null)
                errors.Add("Emulation: a profile or replay needs listen settings.");
            if (e.Listen is { } l) errors.AddRange(l.Validate("Emulation listen", server: true));
            errors.AddRange(Units(e.Units, "Emulation"));
        }
        if (Tests is { } t)
        {
            if (!HasConnection(t.Connection)) errors.Add($"Tests: no connection '{t.Connection}'.");
            if (t.Unit is < 0 or > 255) errors.Add($"Tests: unit {t.Unit} is outside 0–255.");
        }
        if (Monitor is { } mon)
        {
            if (mon.Mode is not ("serial" or "capture" or "proxy" or "gateway" or "file")) errors.Add("Monitor: mode must be serial, capture, proxy, gateway or file.");
            if (mon.Serial is { } ms) errors.AddRange(ms.Validate("Monitor serial", server: true));
            if (mon.Listen is { } ml) errors.AddRange(ml.Validate("Monitor listen", server: true));
            if (mon.Target is { } mt) errors.AddRange(mt.Validate("Monitor target", server: false));
            errors.AddRange(Faults(mon.Faults, "Monitor"));
        }
        if (Log is { } log)
        {
            if (string.IsNullOrWhiteSpace(log.Folder)) errors.Add("Log: folder is empty.");
            if (log.MaxFileMb is < 0.001 or > 4096) errors.Add("Log: maxFileMb must be 0.001–4096 (1 KB to 4 GB).");
            if (log.MaxFiles is < 1 or > 10_000) errors.Add("Log: maxFiles must be 1–10000.");
        }
        return errors;
    }

    private static IEnumerable<string> Units(string text, string where)
    {
        string? error = null;
        try { UnitScanner.ParseUnits(text); }
        catch (FormatException ex) { error = $"{where}: units: {ex.Message}"; }
        if (error is not null) yield return error;
    }

    private static IEnumerable<string> Faults(List<string>? faults, string where)
    {
        foreach (var f in faults ?? [])
        {
            string? error = null;
            try { FaultRule.Parse(f); }
            catch (FormatException ex) { error = $"{where}: fault '{f}': {ex.Message}"; }
            if (error is not null) yield return error;
        }
    }
}

/// <summary>
/// One link: where a master connects (tcp/udp/tls host[:port], or a serial port), or, in simulator, emulation and
/// monitor setups, where to listen ([address:]port). Exactly one of tcp, udp, tls or serial.
/// </summary>
public sealed record ProjectConnection
{
    public string Name { get; init; } = "";
    public string? Tcp { get; init; }
    public string? Udp { get; init; }

    /// <summary>Modbus/TCP Security [MB-SEC], normally port 802. Certificates are in <see cref="Security"/>.</summary>
    public string? Tls { get; init; }

    public ProjectSecurity? Security { get; init; }

    /// <summary>Serial port, e.g. COM3.</summary>
    public string? Serial { get; init; }
    public int BaudRate { get; init; } = 19200;
    public string Parity { get; init; } = "even";
    public int? DataBits { get; init; }
    public int? StopBits { get; init; }

    /// <summary>rtu, ascii or tcp (MBAP). Default: rtu on serial, tcp on TCP/UDP/TLS.</summary>
    public string? Framing { get; init; }

    public int TimeoutMs { get; init; } = 1000;
    public int Retries { get; init; }

    /// <summary>
    /// Lets the integration API (and AI assistants through it) write to this connection. Off by default, because the
    /// API can reach field devices; the app and the mbtb commands write regardless.
    /// </summary>
    public bool AllowWrites { get; init; }

    [JsonIgnore]
    public FramingMode FramingMode => Framing switch
    {
        "rtu" => FramingMode.Rtu,
        "ascii" => FramingMode.Ascii,
        "tcp" => FramingMode.Tcp,
        _ => Serial is not null ? FramingMode.Rtu : FramingMode.Tcp,
    };

    [JsonIgnore]
    public bool IsSerial => Serial is not null;

    public IEnumerable<string> Validate(string where, bool server)
    {
        var links = new[] { Tcp, Udp, Tls, Serial }.Count(x => x is not null);
        if (links != 1) yield return $"{where}: give exactly one of tcp, udp, tls or serial.";
        if (Framing is not null and not ("rtu" or "ascii" or "tcp")) yield return $"{where}: framing must be rtu, ascii or tcp.";
        if (Serial is not null && Framing == "tcp") yield return $"{where}: MBAP (tcp) framing isn't used on serial lines.";
        if (Tls is not null && Framing is "rtu" or "ascii") yield return $"{where}: [MB-SEC] carries MBAP frames only.";
        if (Parity is not ("none" or "even" or "odd")) yield return $"{where}: parity must be none, even or odd.";
        if (StopBits is not (null or 1 or 2)) yield return $"{where}: stopBits must be 1 or 2.";
        if (DataBits is not (null or 7 or 8)) yield return $"{where}: dataBits must be 7 or 8.";
        if (TimeoutMs < 10) yield return $"{where}: timeoutMs must be at least 10.";
        if (Retries < 0) yield return $"{where}: retries can't be negative.";
        if (Security is not null && Tls is null) yield return $"{where}: security is only used with tls.";
        if (server && Tls is not null && Security?.Certificate is null) yield return $"{where}: a tls listener needs security.certificate.";
        if (Security?.Roles is { Count: > 0 } roles)
        {
            string? error = null;
            try { RoleAuthorization.Parse(roles); }
            catch (FormatException ex) { error = $"{where}: {ex.Message}"; }
            if (error is not null) yield return error;
        }
        foreach (var (text, def) in new[] { (Tcp, TcpTransport.DefaultPort), (Udp, TcpTransport.DefaultPort), (Tls, ModbusSecurity.DefaultPort) })
        {
            if (text is null) continue;
            string? error = null;
            try { ParseHostPort(text, def, server); }
            catch (FormatException ex) { error = $"{where}: {ex.Message}"; }
            if (error is not null) yield return error;
        }
    }

    public SerialSettings ToSerialSettings()
    {
        var parity = Parity switch { "none" => System.IO.Ports.Parity.None, "odd" => System.IO.Ports.Parity.Odd, _ => System.IO.Ports.Parity.Even };
        var stop = StopBits ?? (parity == System.IO.Ports.Parity.None ? 2 : 1);
        return new SerialSettings(Serial ?? throw new InvalidOperationException("Not a serial connection."), BaudRate, parity,
            DataBits ?? (FramingMode == FramingMode.Ascii ? 7 : 8), stop == 2 ? System.IO.Ports.StopBits.Two : System.IO.Ports.StopBits.One);
    }

    /// <summary>A client transport for this connection (not yet open). Certificate paths are relative to <paramref name="baseDirectory"/>.</summary>
    public IModbusTransport CreateTransport(string? baseDirectory)
    {
        if (Serial is not null) return new SerialTransport(ToSerialSettings());
        if (Tcp is { } tcp)
        {
            var (host, port) = ParseHostPort(tcp, TcpTransport.DefaultPort, false);
            return new TcpTransport(host, port, TimeSpan.FromSeconds(3));
        }
        if (Tls is { } tls)
        {
            var (host, port) = ParseHostPort(tls, ModbusSecurity.DefaultPort, false);
            return new TcpTransport(host, port, TimeSpan.FromSeconds(3), (Security ?? new ProjectSecurity()).ToClientOptions(baseDirectory));
        }
        var (uh, up) = ParseHostPort(Udp ?? throw new FormatException($"Connection '{Name}' has no link."), TcpTransport.DefaultPort, false);
        return new UdpTransport(uh, up);
    }

    /// <summary>A master on this connection with its timeout, retries and serial timing.</summary>
    public ModbusMaster CreateMaster(string? baseDirectory, TimeSpan? timeoutOverride = null) =>
        new(CreateTransport(baseDirectory), FramingMode, new MasterOptions
        {
            ResponseTimeout = timeoutOverride ?? TimeSpan.FromMilliseconds(TimeoutMs),
            Retries = Math.Max(0, Retries),
            SerialTiming = Serial is null ? null : SerialTiming.ForBaudRate(BaudRate, ToSerialSettings().BitsPerCharacter),
        });

    /// <summary>The connection as a plant endpoint (a listener) with the given devices.</summary>
    public PlantEndpoint ToPlantEndpoint(List<PlantDevice> devices) => new()
    {
        Name = Name.Length > 0 ? Name : null,
        Tcp = Tcp,
        Udp = Udp,
        Tls = Tls,
        Security = Tls is null ? null : (Security ?? new ProjectSecurity()).ToPlantSecurity(),
        Serial = Serial,
        BaudRate = BaudRate,
        Parity = Parity,
        DataBits = DataBits,
        StopBits = StopBits,
        Framing = Framing,
        Devices = devices,
    };

    public string Describe() =>
        Serial is not null ? $"{Serial} {BaudRate} {ToSerialSettings().DataBits}{Parity.ToUpperInvariant()[0]}{(int)ToSerialSettings().StopBits}, {FramingMode}"
        : Tcp is not null ? $"TCP {Tcp}{(FramingMode == FramingMode.Tcp ? "" : $", {FramingMode}")}"
        : Tls is not null ? $"TLS {Tls}"
        : $"UDP {Udp}{(FramingMode == FramingMode.Tcp ? "" : $", {FramingMode}")}";

    /// <summary>host[:port], [ipv6]:port, or for a listener just a port.</summary>
    public static (string Host, int Port) ParseHostPort(string text, int defaultPort, bool listener)
    {
        static int Port(string s, string text) =>
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 0 and <= 65535 ? p : throw new FormatException($"Bad port in '{text}'.");
        text = text.Trim();
        if (listener && text.All(char.IsAsciiDigit) && text.Length > 0) return ("0.0.0.0", Port(text, text));
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0) throw new FormatException($"Bad address '{text}'.");
            var host6 = text[1..close];
            if (close + 1 == text.Length) return (host6, defaultPort);
            if (text[close + 1] != ':') throw new FormatException($"Bad address '{text}'.");
            return (host6, Port(text[(close + 2)..], text));
        }
        if (text.Count(c => c == ':') == 1)
        {
            var colon = text.IndexOf(':');
            if (colon == 0) throw new FormatException($"Bad address '{text}'.");
            return (text[..colon], Port(text[(colon + 1)..], text));
        }
        return text.Length > 0 ? (text, defaultPort) : throw new FormatException("Empty address.");
    }
}

/// <summary>[MB-SEC] certificates for a TLS connection (client) or listener (server). Paths are relative to the project file.</summary>
public sealed record ProjectSecurity
{
    /// <summary>Our certificate with its key: .pfx/.p12, or PEM (key in the same file or <see cref="Key"/>).</summary>
    public string? Certificate { get; init; }
    public string? Key { get; init; }

    /// <summary>Password of the .pfx or encrypted key. Stored in plain text: leave it out of shared projects.</summary>
    public string? Password { get; init; }

    /// <summary>CA certificate(s) the other side must chain to. Default: Windows trusted roots.</summary>
    public string? Ca { get; init; }

    /// <summary>Client: accept any server certificate (testing only; still encrypted).</summary>
    public bool Insecure { get; init; }

    /// <summary>Client: name to check the server certificate against. Default: the host.</summary>
    public string? ServerName { get; init; }

    /// <summary>Server: [MB-SEC] mutual authentication.</summary>
    public bool RequireClientCertificate { get; init; } = true;

    /// <summary>Server: role rules, e.g. "operator=read,6".</summary>
    public List<string>? Roles { get; init; }

    public TlsClientOptions ToClientOptions(string? baseDirectory) => new()
    {
        ClientCertificate = Certificate is null ? null : ModbusSecurity.LoadCertificate(ProjectPaths.Resolve(Certificate, baseDirectory), Password, ProjectPaths.Resolve(Key, baseDirectory)),
        TrustedRoots = Ca is null ? null : ModbusSecurity.LoadAuthorities(ProjectPaths.Resolve(Ca, baseDirectory)),
        AllowUntrusted = Insecure,
        ServerName = ServerName,
    };

    /// <summary>As plant settings; paths stay relative (a plant built from a project has the project's folder as its own).</summary>
    public PlantSecurity ToPlantSecurity() => new()
    {
        Certificate = Certificate,
        Key = Key,
        Password = Password,
        ClientCa = Ca,
        RequireClientCertificate = RequireClientCertificate,
        Roles = Roles,
    };
}

/// <summary>A device on a connection, with a profile that works as its tag map (names, types, scaling, enum labels).</summary>
public sealed record ProjectDevice
{
    public string Name { get; init; } = "";

    /// <summary>Connection name. Default: the master's connection, or the project's only one.</summary>
    public string? Connection { get; init; }

    public int Unit { get; init; } = 1;

    /// <summary>library:id or a profile file (relative to the project).</summary>
    public string? Profile { get; init; }

    /// <summary>Only these points (by name). Default: every readable point of the profile.</summary>
    public List<string>? Points { get; init; }

    public int IntervalMs { get; init; } = 1000;
}

/// <summary>The Master tab: its connection, poll groups and the device whose tag map is shown.</summary>
public sealed record ProjectMaster
{
    public string? Connection { get; init; }

    /// <summary>Device (from <see cref="ProjectFile.Devices"/>) whose tag map the Master tab shows.</summary>
    public string? Device { get; init; }

    public int TimeoutMs { get; init; } = 1000;
    public int Retries { get; init; }
    public List<ProjectPollGroup> PollGroups { get; init; } = [];
}

public sealed record ProjectPollGroup
{
    public string? Name { get; init; }
    public int Unit { get; init; } = 1;

    /// <summary>holding, input, coils or discrete.</summary>
    public string Table { get; init; } = "holding";
    public int Start { get; init; }
    public int Count { get; init; } = 10;
    public int IntervalMs { get; init; } = 1000;
    public bool Enabled { get; init; } = true;

    /// <summary>How registers are shown: u16, s16, f32 …</summary>
    public ValueFormat Type { get; init; } = ValueFormat.U16;

    /// <summary>Word order for 32/64-bit values: abcd, cdab, badc or dcba.</summary>
    public string Order { get; init; } = "abcd";

    [JsonIgnore]
    public Protocol.FunctionCode Function => Table switch
    {
        "coils" => Protocol.FunctionCode.ReadCoils,
        "discrete" => Protocol.FunctionCode.ReadDiscreteInputs,
        "input" => Protocol.FunctionCode.ReadInputRegisters,
        _ => Protocol.FunctionCode.ReadHoldingRegisters,
    };

    public static string TableName(Protocol.FunctionCode f) => f switch
    {
        Protocol.FunctionCode.ReadCoils => "coils",
        Protocol.FunctionCode.ReadDiscreteInputs => "discrete",
        Protocol.FunctionCode.ReadInputRegisters => "input",
        _ => "holding",
    };

    public IEnumerable<string> Validate(string where)
    {
        if (Table is not ("holding" or "input" or "coils" or "discrete")) yield return $"{where}: table must be holding, input, coils or discrete.";
        if (Unit is < 0 or > 255) yield return $"{where}: unit {Unit} is outside 0–255.";
        if (Start is < 0 or > 65535) yield return $"{where}: start must be 0–65535.";
        if (Count < 1 || Start + Count > 0x10000) yield return $"{where}: count must be at least 1 and stay within 65535.";
        if (IntervalMs < 10) yield return $"{where}: intervalMs must be at least 10.";
        if (!ValueFormats.WordOrderNames.Contains(Order)) yield return $"{where}: order must be abcd, cdab, badc or dcba.";
    }

    public PollGroup ToPollGroup() => new()
    {
        Name = Name ?? $"{Table} {Start}",
        UnitId = (byte)Unit,
        Function = Function,
        Start = (ushort)Start,
        Count = (ushort)Count,
        Interval = TimeSpan.FromMilliseconds(IntervalMs),
        Enabled = Enabled,
    };
}

/// <summary>The Simulator tab: where it listens, which units it serves, its profile and faults.</summary>
public sealed record ProjectSimulator
{
    public ProjectConnection? Listen { get; init; }

    /// <summary>Unit addresses: 1, 1-4, 1,2,7.</summary>
    public string Units { get; init; } = "1";

    /// <summary>library:id or a profile file; default the generic device.</summary>
    public string? Profile { get; init; }

    /// <summary>MBAP requests for Unit IDs not served: ignore, 0a or 0b.</summary>
    public string UnknownUnit { get; init; } = "ignore";

    /// <summary>Faults in the simulator's syntax, e.g. exception=6,every=3.</summary>
    public List<string>? Faults { get; init; }

    /// <summary>Value sources, e.g. hr:0=sine,max=1000,period=5000 or hr:1=hr(0) / 10.</summary>
    public List<string>? Sources { get; init; }
}

/// <summary>The Emulation tab: a plant file, or one profile (or replay) on one listener.</summary>
public sealed record ProjectEmulation
{
    public string? Plant { get; init; }
    public string? Profile { get; init; }
    public ProjectConnection? Listen { get; init; }
    public string Units { get; init; } = "1";
    public string? Replay { get; init; }
    public bool ReplayFallback { get; init; }

    public PlantFile? ToPlant(string? baseDirectory)
    {
        if (Plant is { } path) return PlantFile.Load(ProjectPaths.Resolve(path, baseDirectory));
        if (Listen is not { } listen) return null;
        var devices = UnitScanner.ParseUnits(Units).Select(u => new PlantDevice
        {
            Unit = u,
            Profile = Profile,
            Replay = Replay,
            ReplayFallback = ReplayFallback,
        }).ToList();
        var plant = new PlantFile { Name = "Project emulation", Endpoints = [listen.ToPlantEndpoint(devices)] };
        var errors = plant.Validate();
        return errors.Count == 0 ? plant with { BaseDirectory = baseDirectory } : throw new FormatException(string.Join(Environment.NewLine, errors));
    }
}

/// <summary>The Tests tab: its connection, unit and test sequences.</summary>
public sealed record ProjectTests
{
    public string? Connection { get; init; }
    public int Unit { get; init; } = 1;

    /// <summary>The sequence selected in the Tests tab and run by 'mbtb test run --project' without a file.</summary>
    public string? Sequence { get; init; }

    /// <summary>Every sequence of the project.</summary>
    public List<string> Sequences { get; init; } = [];

    /// <summary><see cref="Sequence"/>, else the only sequence of <see cref="Sequences"/>.</summary>
    [JsonIgnore]
    public string? DefaultSequence => Sequence ?? (Sequences.Count == 1 ? Sequences[0] : null);
}

/// <summary>The Monitor tab: its mode and the links each mode uses.</summary>
public sealed record ProjectMonitor
{
    /// <summary>serial, capture, proxy, gateway or file.</summary>
    public string Mode { get; init; } = "proxy";

    /// <summary>Serial mode: the tapped line. Gateway mode: the serial side.</summary>
    public ProjectConnection? Serial { get; init; }

    /// <summary>Proxy and gateway: where masters connect.</summary>
    public ProjectConnection? Listen { get; init; }

    /// <summary>Proxy: the device.</summary>
    public ProjectConnection? Target { get; init; }

    public int ReplyTimeoutMs { get; init; } = 1000;
    public string GatewayUnits { get; init; } = "1-247";

    /// <summary>Capture: server ports treated as Modbus/TCP.</summary>
    public string ServerPorts { get; init; } = "502";

    /// <summary>File mode: the capture file.</summary>
    public string? File { get; init; }

    public List<string>? Faults { get; init; }
}

/// <summary>Rolling traffic log settings (PLAN.md §3.10).</summary>
public sealed record ProjectLog
{
    /// <summary>Folder for the log files (relative to the project).</summary>
    public string Folder { get; init; } = "logs";

    /// <summary>A new file is started at this size (MB).</summary>
    public double MaxFileMb { get; init; } = 10;

    /// <summary>Older files beyond this many are deleted (per source).</summary>
    public int MaxFiles { get; init; } = RollingLogOptions.DefaultMaxFiles;

    /// <summary>Log the master's traffic (Master tab, read, write, poll).</summary>
    public bool Master { get; init; }

    /// <summary>Log the monitor's records (Monitor tab, monitor, proxy, gateway).</summary>
    public bool Monitor { get; init; }

    public RollingLogOptions ToOptions(string prefix, string? baseDirectory) => new()
    {
        Folder = ProjectPaths.Resolve(Folder, baseDirectory),
        Prefix = prefix,
        MaxFileBytes = Math.Max(1024, (long)(MaxFileMb * 1024 * 1024)),
        MaxFiles = MaxFiles,
    };
}

/// <summary>Paths in project files: relative to the project folder, library: references untouched.</summary>
public static class ProjectPaths
{
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? Resolve(string? path, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || IsLibrary(path) || Path.IsPathRooted(path) || baseDirectory is null) return path;
        return Path.GetFullPath(Path.Combine(baseDirectory, path));
    }

    /// <summary>A path as it should be stored in a project in <paramref name="baseDirectory"/>: relative when it's inside or near it.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? MakeRelative(string? path, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || IsLibrary(path) || baseDirectory is null || !Path.IsPathRooted(path)) return path;
        if (!string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(baseDirectory), StringComparison.OrdinalIgnoreCase)) return path;
        var relative = Path.GetRelativePath(baseDirectory, path);
        // Keep it absolute when it climbs more than two folders: the project then can't be moved with it anyway.
        var ups = relative.Split(Path.DirectorySeparatorChar).TakeWhile(p => p == "..").Count();
        return ups > 2 ? path : relative.Replace('\\', '/');
    }

    public static bool IsLibrary(string path) => path.StartsWith(ProfileLibrary.Scheme, StringComparison.OrdinalIgnoreCase);
}
