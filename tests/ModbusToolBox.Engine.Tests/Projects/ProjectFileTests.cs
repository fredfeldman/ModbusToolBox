using System.Text.Json;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>Project files (PLAN.md §3.10): one JSON file with the setup of every tab, paths relative to it.</summary>
public sealed class ProjectFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mbtb-proj-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir)!;
        return dir;
    }

    private static ProjectFile Sample() => new()
    {
        Name = "Pump station",
        Description = "Two drives and a meter",
        Connections =
        [
            new ProjectConnection { Name = "plc", Tcp = "192.168.1.10:502", TimeoutMs = 500, Retries = 2 },
            new ProjectConnection { Name = "rs485", Serial = "COM3", BaudRate = 9600, Parity = "none", StopBits = 2 },
            new ProjectConnection { Name = "secure", Tls = "plc.local", Security = new ProjectSecurity { Certificate = "certs/client.pfx", Ca = "certs/ca.pem" } },
        ],
        Devices =
        [
            new ProjectDevice { Name = "drive1", Connection = "rs485", Unit = 3, Profile = "library:generic-vfd", Points = ["SpeedSetpoint", "StatusWord"] },
            new ProjectDevice { Name = "meter", Profile = "profiles/meter.json", IntervalMs = 5000 },
        ],
        Master = new ProjectMaster
        {
            Connection = "plc",
            Device = "meter",
            PollGroups = [new ProjectPollGroup { Name = "Flows", Table = "input", Start = 100, Count = 4, Type = ValueFormat.F32, Order = "cdab" }],
        },
        Simulator = new ProjectSimulator { Listen = new ProjectConnection { Name = "sim", Tcp = "0.0.0.0:1502" }, Units = "1-3", Faults = ["delay=50"] },
        Emulation = new ProjectEmulation { Profile = "library:generic-3phase-meter", Listen = new ProjectConnection { Name = "emu", Tcp = "127.0.0.1:1503" }, Units = "1,2" },
        Tests = new ProjectTests { Connection = "plc", Unit = 3, Sequences = ["sequences/start-stop.json"] },
        Monitor = new ProjectMonitor { Mode = "proxy", Listen = new ProjectConnection { Name = "in", Tcp = "0.0.0.0:5020" }, Target = new ProjectConnection { Name = "out", Tcp = "192.168.1.10:502" } },
        Log = new ProjectLog { Folder = "logs", MaxFileMb = 2, MaxFiles = 5, Master = true },
    };

    [Fact]
    public void Round_trips_through_json_and_writes_only_what_was_set()
    {
        var project = Sample();
        var json = project.ToJson();
        var back = ProjectFile.FromJson(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal("cdab", back.Master!.PollGroups[0].Order);
        Assert.Equal(["SpeedSetpoint", "StatusWord"], back.Devices[0].Points!);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("baseDirectory", out _));
        Assert.False(doc.RootElement.GetProperty("devices")[1].TryGetProperty("unit", out _)); // default 1 is left out
        Assert.Equal("f32", doc.RootElement.GetProperty("master").GetProperty("pollGroups")[0].GetProperty("type").GetString());

        Assert.Equal(1, ProjectFile.FromJson("{}").SchemaVersion);
        Assert.Throws<FormatException>(() => ProjectFile.FromJson("""{ "schemaVersion": 99 }"""));
    }

    [Fact]
    public void Validation_names_every_problem()
    {
        var bad = Sample() with
        {
            Connections =
            [
                new ProjectConnection { Name = "plc", Tcp = "a:1", Serial = "COM1" },
                new ProjectConnection { Name = "PLC", Tcp = "b:1", Parity = "mark", Framing = "rtu" },
            ],
            Devices = [new ProjectDevice { Name = "d", Connection = "nope", Unit = 300 }],
            Master = new ProjectMaster { Connection = "plc", Device = "ghost", PollGroups = [new ProjectPollGroup { Table = "holding", Start = 65530, Count = 10, Order = "xyz" }] },
            Simulator = new ProjectSimulator { Units = "1-", UnknownUnit = "maybe", Faults = ["explode"] },
            Monitor = new ProjectMonitor { Mode = "sniff" },
            Log = new ProjectLog { MaxFileMb = 0, MaxFiles = 0 },
        };
        var errors = bad.Validate();
        string[] expected =
        [
            "Connection name 'plc' is used twice.",
            "Connection 'plc': give exactly one of tcp, udp, tls or serial.",
            "Connection 'PLC': parity must be none, even or odd.",
            "Device 'd': no connection 'nope'.",
            "Device 'd': unit 300 is outside 0–255.",
            "Device 'd' needs a profile (library:id or a file).",
            "Master: no device 'ghost'.",
            "Master poll group 1: count must be at least 1 and stay within 65535.",
            "Master poll group 1: order must be abcd, cdab, badc or dcba.",
            "Simulator: unknownUnit must be ignore, 0a or 0b.",
            "Monitor: mode must be serial, capture, proxy, gateway or file.",
            "Log: maxFileMb must be 0.001–4096 (1 KB to 4 GB).",
            "Log: maxFiles must be 1–10000.",
        ];
        foreach (var e in expected) Assert.Contains(e, errors);
        Assert.Contains(errors, e => e.StartsWith("Simulator: units:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Simulator: fault 'explode':", StringComparison.Ordinal));
        Assert.Throws<FormatException>(() => ProjectFile.FromJson(bad.ToJson()));
        Assert.Empty(Sample().Validate());
    }

    [Fact]
    public void Lookups_fall_back_to_the_master_connection_and_say_what_exists()
    {
        var p = Sample();
        Assert.Equal("rs485", p.ConnectionFor(p.GetDevice("DRIVE1")).Name);
        Assert.Equal("plc", p.ConnectionFor(p.GetDevice("meter")).Name);
        var ex = Assert.Throws<KeyNotFoundException>(() => p.GetDevice("pump"));
        Assert.Contains("'drive1', 'meter'", ex.Message);
        Assert.Null((p with { Master = null }).DefaultConnection());
        Assert.Equal("only", new ProjectFile { Connections = [new ProjectConnection { Name = "only", Tcp = "x" }] }.DefaultConnection()!.Name);

        Assert.Equal(("10.0.0.1", 502), ProjectConnection.ParseHostPort("10.0.0.1", 502, listener: false));
        Assert.Equal(("::1", 1502), ProjectConnection.ParseHostPort("[::1]:1502", 502, listener: false));
        Assert.Throws<FormatException>(() => ProjectConnection.ParseHostPort("host:99999", 502, listener: false));
    }

    [Fact]
    public void Paths_are_relative_to_the_project_file()
    {
        var path = Path.Combine(_dir, "station.mbtb.json");
        Sample().Save(path);
        var p = ProjectFile.Load(path);
        Assert.Equal(_dir, p.BaseDirectory);
        Assert.Equal(Path.Combine(_dir, "profiles", "meter.json"), p.Resolve("profiles/meter.json"));
        Assert.Equal("library:generic-vfd", p.Resolve("library:generic-vfd"));
        Assert.Equal(@"C:\abs\x.json", p.Resolve(@"C:\abs\x.json"));
        Assert.Null(p.Resolve(null));

        var log = p.LogOptions("master")!;
        Assert.Equal((Path.Combine(_dir, "logs"), "master", 2L * 1024 * 1024, 5), (log.Folder, log.Prefix, log.MaxFileBytes, log.MaxFiles));
        Assert.Null(p.LogOptions("monitor")); // monitor logging is off

        Assert.Equal("profiles/meter.json", ProjectPaths.MakeRelative(Path.Combine(_dir, "profiles", "meter.json"), _dir));
        Assert.Equal("../shared/x.json", ProjectPaths.MakeRelative(Path.Combine(Path.GetDirectoryName(_dir)!, "shared", "x.json"), _dir));
        var deep = Path.Combine(_dir, "a", "b", "c");
        Assert.Equal(Path.Combine(_dir, "x.json"), ProjectPaths.MakeRelative(Path.Combine(_dir, "x.json"), deep)); // three levels up: stays absolute
        Assert.Equal("library:x", ProjectPaths.MakeRelative("library:x", _dir));
    }

    [Fact]
    public void Emulation_settings_become_a_plant_rooted_at_the_project()
    {
        var p = Sample() with { BaseDirectory = _dir };
        var plant = p.LoadEmulationPlant()!;
        var ep = Assert.Single(plant.Endpoints);
        Assert.Equal([1, 2], ep.Devices.Select(d => (int)d.Unit));
        Assert.All(ep.Devices, d => Assert.Equal("library:generic-3phase-meter", d.Profile));
        Assert.Equal(_dir, plant.BaseDirectory);

        File.WriteAllText(Path.Combine(_dir, "plant.json"), """{ "name": "From file", "endpoints": [ { "tcp": "127.0.0.1:1600", "devices": [ { "unit": 7 } ] } ] }""");
        var fromFile = (p with { Emulation = new ProjectEmulation { Plant = "plant.json" } }).LoadEmulationPlant()!;
        Assert.Equal("From file", fromFile.Name);
        Assert.Null((p with { Emulation = null }).LoadEmulationPlant());
    }

    [Fact]
    public void Checker_loads_everything_the_project_points_to()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "profiles"));
        File.WriteAllText(Path.Combine(_dir, "profiles", "meter.json"), ProfileLibrary.ReadJson("generic-3phase-meter"));
        var p = Sample() with
        {
            BaseDirectory = _dir,
            Connections = [.. Sample().Connections.Where(c => c.Tls is null)],
            Tests = new ProjectTests { Sequences = ["missing.json"] },
        };
        var items = ProjectChecker.Check(p);
        var errors = items.Where(i => i.IsError).Select(i => i.Message).ToList();
        Assert.Contains(items, i => !i.IsError && i.Message.StartsWith("Device 'drive1' profile library:generic-vfd: Generic variable-frequency drive, 2 point(s)", StringComparison.Ordinal));
        Assert.Contains(items, i => !i.IsError && i.Message.StartsWith("Device 'meter' profile profiles/meter.json:", StringComparison.Ordinal));
        Assert.Single(errors);
        Assert.StartsWith("Sequence missing.json:", errors[0]);

        var badPoint = p with { Devices = [new ProjectDevice { Name = "x", Profile = "library:generic-vfd", Points = ["Nope"] }], Tests = null };
        Assert.Contains(ProjectChecker.Check(badPoint), i => i.IsError && i.Message.Contains("'Nope'", StringComparison.Ordinal));

        var sources = p with { Tests = null, Simulator = new ProjectSimulator { Sources = ["hr:0=sine", "hr:1=nope("] } };
        var checkedSources = ProjectChecker.Check(sources);
        Assert.Contains(checkedSources, i => !i.IsError && i.Message == "Simulator source hr:0=sine: sine");
        Assert.Contains(checkedSources, i => i.IsError && i.Message.StartsWith("Simulator source hr:1=nope(:", StringComparison.Ordinal));
    }

    [Fact]
    public void Schema_matches_the_checked_in_file_and_describes_every_section()
    {
        var generated = ProjectSchema.Project();
        static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();
        Assert.Equal(Normalize(File.ReadAllText(Path.Combine(FindRoot(), "schemas", "project.schema.json"))), Normalize(generated));

        using var doc = JsonDocument.Parse(generated);
        var props = doc.RootElement.GetProperty("properties");
        foreach (var name in new[] { "connections", "devices", "master", "simulator", "emulation", "tests", "monitor", "log" })
            Assert.True(props.TryGetProperty(name, out _), name);
        Assert.False(props.TryGetProperty("baseDirectory", out _));
    }
}
