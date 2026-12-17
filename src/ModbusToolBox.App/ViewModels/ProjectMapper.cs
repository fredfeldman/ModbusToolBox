using System.Globalization;
using System.IO;
using System.IO.Ports;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.ViewModels;

/// <summary>
/// Moves settings between the app's tabs and a project file (PLAN.md §3.10). Saving keeps the parts of a loaded
/// project the app doesn't show (other connections and devices, the sequence list); paths are stored relative to
/// the project folder. Certificate passwords are never written by the app.
/// </summary>
public static class ProjectMapper
{
    public const string MasterConnection = "master";
    public const string TestsConnection = "tests";

    // ---------------- links ----------------

    public static ProjectConnection ToConnection(LinkSettingsViewModel l, string name, string? baseDirectory, int timeoutMs = 1000, int retries = 0)
    {
        string Address()
        {
            var host = l.Host.Trim();
            if (l.IsServer && host is "" or "*" or "0.0.0.0") return l.Port.ToString(CultureInfo.InvariantCulture);
            return host.Contains(':') ? $"[{host}]:{l.Port}" : $"{host}:{l.Port}";
        }
        var serial = l.Kind == LinkKind.Serial;
        var framing = l.Framing switch
        {
            FramingMode.Rtu when !serial => "rtu",
            FramingMode.Ascii => "ascii",
            _ => null,
        };
        var parity = l.Parity switch { Parity.None => "none", Parity.Odd => "odd", _ => "even" };
        return new ProjectConnection
        {
            Name = name,
            Tcp = l.Kind == LinkKind.Tcp ? Address() : null,
            Udp = l.Kind == LinkKind.Udp ? Address() : null,
            Tls = l.Kind == LinkKind.Tls ? Address() : null,
            Security = l.Kind != LinkKind.Tls ? null : new ProjectSecurity
            {
                Certificate = Optional(ProjectPaths.MakeRelative(l.CertificatePath.Trim(), baseDirectory)),
                Key = Optional(ProjectPaths.MakeRelative(l.KeyPath.Trim(), baseDirectory)),
                Ca = Optional(ProjectPaths.MakeRelative(l.CaPath.Trim(), baseDirectory)),
                Insecure = !l.IsServer && l.AllowUntrusted,
                RequireClientCertificate = !l.IsServer || l.RequireClientCertificate,
                Roles = l.IsServer && l.Roles.Trim().Length > 0 ? [.. l.Roles.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : null,
            },
            Serial = serial ? l.PortName ?? "COM1" : null,
            BaudRate = serial ? l.BaudRate : 19200,
            Parity = serial ? parity : "even",
            DataBits = serial && l.DataBits != (l.Framing == FramingMode.Ascii ? 7 : 8) ? l.DataBits : null,
            StopBits = serial && l.StopBits != (l.Parity == Parity.None ? 2 : 1) ? l.StopBits : null,
            Framing = framing,
            TimeoutMs = timeoutMs,
            Retries = retries,
        };
    }

    public static void Apply(ProjectConnection c, LinkSettingsViewModel l, string? baseDirectory)
    {
        l.Kind = c.Serial is not null ? LinkKind.Serial : c.Tls is not null ? LinkKind.Tls : c.Udp is not null ? LinkKind.Udp : LinkKind.Tcp;
        l.Framing = c.FramingMode;
        if (c.Serial is { } port)
        {
            if (!l.PortNames.Contains(port)) l.PortNames.Add(port);
            l.PortName = port;
            l.BaudRate = c.BaudRate;
            l.Parity = c.Parity switch { "none" => Parity.None, "odd" => Parity.Odd, _ => Parity.Even };
            // Unset means the default for the framing and parity, not what the tab had before.
            var settings = c.ToSerialSettings();
            l.DataBits = settings.DataBits;
            l.StopBits = settings.StopBits == StopBits.Two ? 2 : 1;
            return;
        }
        var text = c.Tcp ?? c.Udp ?? c.Tls!;
        var (host, p) = ProjectConnection.ParseHostPort(text, c.Tls is not null ? ModbusSecurity.DefaultPort : TcpTransport.DefaultPort, l.IsServer);
        l.Host = host;
        l.Port = p;
        if (c.Tls is not null)
        {
            var s = c.Security ?? new ProjectSecurity();
            l.CertificatePath = ProjectPaths.Resolve(s.Certificate, baseDirectory) ?? "";
            l.KeyPath = ProjectPaths.Resolve(s.Key, baseDirectory) ?? "";
            l.CertificatePassword = s.Password ?? "";
            l.CaPath = ProjectPaths.Resolve(s.Ca, baseDirectory) ?? "";
            l.AllowUntrusted = s.Insecure;
            l.RequireClientCertificate = s.RequireClientCertificate;
            l.Roles = s.Roles is { Count: > 0 } roles ? string.Join("; ", roles) : "";
        }
    }

    // ---------------- capture: app → project ----------------

    /// <summary>The app's setup as a project to be saved in <paramref name="baseDirectory"/>, on top of <paramref name="previous"/>.</summary>
    public static ProjectFile Capture(MainViewModel vm, ProjectFile? previous, string name, string? baseDirectory)
    {
        string? Rel(string? path) => Optional(ProjectPaths.MakeRelative(path?.Trim(), baseDirectory));
        var m = vm.Master;

        var previousDevice = previous?.Master?.Device is { } pd ? previous.Devices.FirstOrDefault(d => string.Equals(d.Name, pd, StringComparison.OrdinalIgnoreCase)) : null;
        // The connection the Master tab was opened with: the master's, else its device's, else the only one (see Apply).
        var masterName = previous?.Master?.Connection ?? previousDevice?.Connection ?? previous?.DefaultConnection()?.Name ?? MasterConnection;
        // The tabs don't show allowWrites (an API setting), so the saved connections keep the loaded project's.
        bool AllowsWrites(string n) => previous?.Connections.FirstOrDefault(c => c.Name.Equals(n, StringComparison.OrdinalIgnoreCase))?.AllowWrites ?? false;
        var masterConn = ToConnection(m.Link, masterName, baseDirectory, m.TimeoutMs, m.Retries) with { AllowWrites = AllowsWrites(masterName) };
        var testsName = previous?.Tests?.Connection is { } tn && tn != masterName ? tn : TestsConnection;
        var testsConn = ToConnection(vm.Tests.Link, testsName, baseDirectory, vm.Tests.TimeoutMs, vm.Tests.Retries) with { AllowWrites = AllowsWrites(testsName) };
        var testsSame = testsConn with { Name = masterName } == masterConn;
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { masterName, testsConn.Name };
        List<ProjectConnection> connections = [masterConn, .. testsSame ? Array.Empty<ProjectConnection>() : [testsConn],
            .. previous?.Connections.Where(c => !owned.Contains(c.Name)) ?? []];

        var deviceName = previous?.Master?.Device;
        var devices = previous?.Devices.Where(d => !string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        if (m.TagMapSettings is { } tag)
        {
            deviceName ??= m.TagMapName ?? "Device";
            while (devices.Any(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))) deviceName += " (master)";
            devices.Insert(0, new ProjectDevice
            {
                Name = deviceName,
                Connection = previousDevice?.Connection ?? masterName,
                Unit = tag.Unit,
                Profile = Rel(tag.Profile),
                Points = m.TagPoints is { Count: > 0 } points ? [.. points] : null,
                IntervalMs = tag.IntervalMs,
            });
        }
        else if (previousDevice is not null && m.TagProfile.Trim().Length > 0)
        {
            // The device's tag map didn't load (a profile that moved, another connection): keep the device as it was.
            devices.Insert(0, previousDevice);
        }
        else deviceName = null;

        var sim = vm.Simulator;
        var em = vm.Emulation;
        var mon = vm.Monitor;
        var t = vm.Tests;
        var sequence = Rel(t.SequencePath);
        var log = m.Log.Enabled || !mon.Log.Enabled ? m.Log : mon.Log;
        return (previous ?? new ProjectFile()) with
        {
            Name = name,
            Connections = connections,
            Devices = devices,
            Master = new ProjectMaster
            {
                Connection = masterName,
                Device = deviceName,
                TimeoutMs = m.TimeoutMs,
                Retries = m.Retries,
                PollGroups = [.. m.Groups.Select(g => new ProjectPollGroup
                {
                    Name = g.Name,
                    Unit = g.UnitId,
                    Table = ProjectPollGroup.TableName(g.Function),
                    Start = g.Start,
                    Count = g.Count,
                    IntervalMs = g.IntervalMs,
                    Enabled = g.Enabled,
                    Type = g.Format,
                    Order = ValueFormats.WordOrderNames[(int)g.WordOrder],
                })],
            },
            Simulator = new ProjectSimulator
            {
                Listen = ToConnection(sim.Link, "", baseDirectory),
                Units = sim.Units,
                Profile = Rel(sim.ProfilePath),
                UnknownUnit = sim.UnknownUnit switch
                {
                    UnknownUnitPolicy.GatewayPathUnavailable => "0a",
                    UnknownUnitPolicy.GatewayTargetFailedToRespond => "0b",
                    _ => "ignore",
                },
                Faults = sim.Faults.Count > 0 ? [.. sim.Faults.Select(f => f.ToString())] : null,
                Sources = sim.Sources.Count > 0 ? [.. sim.Sources.Select(s => s.ToString())] : null,
            },
            Emulation = em.UsePlant
                ? new ProjectEmulation { Plant = Rel(em.PlantPath) }
                : new ProjectEmulation
                {
                    Profile = Rel(em.ProfileReference),
                    Listen = ToConnection(em.Link, "", baseDirectory),
                    Units = em.Units,
                    Replay = Rel(em.ReplayPath),
                    ReplayFallback = em.ReplayFallback,
                },
            Tests = new ProjectTests
            {
                Connection = testsSame ? masterName : testsConn.Name,
                Unit = int.TryParse(t.Unit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) && u is >= 0 and <= 255 ? u : 1,
                Sequence = sequence,
                Sequences = [.. (previous?.Tests?.Sequences ?? []).Concat(sequence is null ? [] : [sequence]).Distinct(StringComparer.OrdinalIgnoreCase)],
            },
            Monitor = new ProjectMonitor
            {
                Mode = mon.Mode.ToString().ToLowerInvariant(),
                Serial = ToConnection(mon.SerialLink, "", baseDirectory),
                Listen = ToConnection(mon.ProxyListen, "", baseDirectory),
                Target = ToConnection(mon.ProxyTarget, "", baseDirectory),
                ReplyTimeoutMs = mon.ReplyTimeoutMs,
                GatewayUnits = mon.GatewayUnits,
                ServerPorts = mon.ServerPorts,
                File = Rel(mon.FilePath),
                Faults = mon.Faults.Count > 0 ? [.. mon.Faults.Select(f => f.ToString())] : null,
            },
            Log = new ProjectLog
            {
                Folder = Rel(log.Folder) ?? "logs",
                MaxFileMb = log.MaxFileMb,
                MaxFiles = log.MaxFiles,
                Master = m.Log.Enabled,
                Monitor = mon.Log.Enabled,
            },
        };
    }

    // ---------------- apply: project → app ----------------

    /// <summary>Sets every tab from the project (nothing is started). Returns what couldn't be applied.</summary>
    public static List<string> Apply(ProjectFile p, MainViewModel vm)
    {
        var notes = new List<string>();
        var dir = p.BaseDirectory;
        void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or IOException or InvalidOperationException or ArgumentException)
            {
                notes.Add($"{what}: {ex.Message}");
            }
        }

        var m = vm.Master;
        ProjectDevice? device = null;
        ProjectConnection? masterConnection = null;
        Try("Master", () =>
        {
            device = p.Master?.Device is { } name ? p.GetDevice(name) : null;
            // The master's connection; without one, the tag map device's.
            masterConnection = p.Master?.Connection is { } mc ? p.GetConnection(mc)
                : device?.Connection is { } dc ? p.GetConnection(dc)
                : p.DefaultConnection();
            if (masterConnection is { } c) Apply(c, m.Link, dir);
            m.TimeoutMs = p.Master?.TimeoutMs ?? masterConnection?.TimeoutMs ?? 1000;
            m.Retries = p.Master?.Retries ?? masterConnection?.Retries ?? 0;
            m.ReplaceGroups(p.Master?.PollGroups ?? []);
        });
        Try("Tag map", () =>
        {
            m.ClearTagMap();
            m.SelectedTagLibrary = null;
            if (device is not { } d) return;
            m.TagProfile = ProfileReference(d.Profile, dir) ?? "";
            m.TagPoints = d.Points is { Count: > 0 } points ? points : null;
            m.TagUnit = d.Unit;
            m.TagIntervalMs = d.IntervalMs;
            var on = d.Connection is { } dc ? p.GetConnection(dc) : masterConnection;
            if (masterConnection is not null && on is not null && !string.Equals(on.Name, masterConnection.Name, StringComparison.OrdinalIgnoreCase))
            {
                // The Master tab has one link; reading the device over another would give the wrong device's values.
                m.TagStatus = $"Device '{d.Name}' is on connection '{on.Name}', but the Master tab uses '{masterConnection.Name}'. Its tag map isn't loaded.";
                throw new InvalidOperationException(m.TagStatus);
            }
            m.LoadTagMap();
            if (m.TagMapSettings is null) throw new FormatException(m.TagStatus);
        });

        var sim = vm.Simulator;
        Try("Simulator", () =>
        {
            var s = p.Simulator ?? new ProjectSimulator();
            if (s.Listen is { } l) Apply(l, sim.Link, dir);
            sim.Units = s.Units;
            sim.ProfilePath = ProfileReference(s.Profile, dir);
            sim.UnknownUnit = s.UnknownUnit switch
            {
                "0a" => UnknownUnitPolicy.GatewayPathUnavailable,
                "0b" => UnknownUnitPolicy.GatewayTargetFailedToRespond,
                _ => UnknownUnitPolicy.Ignore,
            };
            sim.Faults.Clear();
            foreach (var f in s.Faults ?? []) sim.Faults.Add(FaultRule.Parse(f));
            sim.Sources.Clear();
            foreach (var v in s.Sources ?? []) sim.Sources.Add(SourceRule.Parse(v));
        });

        var em = vm.Emulation;
        Try("Emulation", () =>
        {
            var e = p.Emulation ?? new ProjectEmulation();
            em.UsePlant = e.Plant is not null;
            em.PlantPath = ProjectPaths.Resolve(e.Plant, dir);
            if (e.Listen is { } l) Apply(l, em.Link, dir);
            em.Units = e.Units;
            em.ReplayPath = ProjectPaths.Resolve(e.Replay, dir);
            em.ReplayFallback = e.ReplayFallback;
            if (e.Profile is { } prof && ProjectPaths.IsLibrary(prof))
            {
                em.ProfilePath = null;
                em.SelectedLibrary = em.Library.FirstOrDefault(x => x.Id.Equals(prof[ProfileLibrary.Scheme.Length..], StringComparison.OrdinalIgnoreCase)) ?? em.SelectedLibrary;
            }
            else em.ProfilePath = ProfileReference(e.Profile, dir);
        });

        var t = vm.Tests;
        Try("Tests", () =>
        {
            var tp = p.Tests ?? new ProjectTests();
            var conn = tp.Connection is { } name ? p.GetConnection(name) : p.DefaultConnection();
            if (conn is not null)
            {
                Apply(conn, t.Link, dir);
                t.TimeoutMs = conn.TimeoutMs;
                t.Retries = conn.Retries;
            }
            t.Unit = tp.Unit.ToString(CultureInfo.InvariantCulture);
            if (tp.DefaultSequence is { } seq)
            {
                t.SequencePath = ProjectPaths.Resolve(seq, dir);
                t.Mode = TestMode.Sequence;
            }
        });

        var mon = vm.Monitor;
        Try("Monitor", () =>
        {
            var mp = p.Monitor ?? new ProjectMonitor();
            mon.Mode = Enum.Parse<MonitorMode>(mp.Mode, ignoreCase: true);
            if (mp.Serial is { } s) Apply(s, mon.SerialLink, dir);
            if (mp.Listen is { } l) Apply(l, mon.ProxyListen, dir);
            if (mp.Target is { } tg) Apply(tg, mon.ProxyTarget, dir);
            mon.ReplyTimeoutMs = mp.ReplyTimeoutMs;
            mon.GatewayUnits = mp.GatewayUnits;
            mon.ServerPorts = mp.ServerPorts;
            mon.FilePath = ProjectPaths.Resolve(mp.File, dir);
            mon.Faults.Clear();
            foreach (var f in mp.Faults ?? []) mon.Faults.Add(FaultRule.Parse(f));
        });

        var log = p.Log ?? new ProjectLog();
        foreach (var (settings, on) in new[] { (m.Log, log.Master), (mon.Log, log.Monitor) })
        {
            settings.Folder = ProjectPaths.Resolve(log.Folder, dir) ?? TrafficLogSettingsViewModel.DefaultFolder;
            settings.MaxFileMb = log.MaxFileMb;
            settings.MaxFiles = log.MaxFiles;
            settings.Enabled = on;
            settings.Status = "";
        }
        return notes;
    }

    /// <summary>A profile reference for a tab: library:id as it is, a file as a full path.</summary>
    private static string? ProfileReference(string? reference, string? baseDirectory) =>
        reference is null ? null
        : ProjectPaths.IsLibrary(reference) ? reference
        : baseDirectory is not null && !Path.IsPathRooted(reference) && !File.Exists(Path.Combine(baseDirectory, reference)) && ProfileLibrary.Exists(reference)
            ? $"{ProfileLibrary.Scheme}{reference}"
            : ProjectPaths.Resolve(reference, baseDirectory);

    private static string? Optional(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
