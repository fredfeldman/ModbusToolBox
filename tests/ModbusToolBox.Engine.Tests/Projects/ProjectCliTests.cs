using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>mbtb project / map / poll, and --project, --point and --log on the other commands (PLAN.md §3.10).</summary>
public sealed class ProjectCliTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mbtb-pcli-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class SyncWriter : StringWriter
    {
        public override void Write(char value) { lock (this) base.Write(value); }
        public override void Write(string? value) { lock (this) base.Write(value); }
        public override void WriteLine(string? value) { lock (this) base.WriteLine(value); }
        public override string ToString() { lock (this) return base.ToString(); }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir)!;
        return Path.Combine([dir, .. parts]);
    }

    /// <summary>A drive without its 2 s of start-up Busy, so reads work at once.</summary>
    private static (ModbusSimulator Sim, SimulatedDevice Device) Drive()
    {
        var sim = new ModbusSimulator();
        var device = sim.AddDevice(1, ProfileLibrary.Get("generic-vfd") with { StateMachine = null });
        return (sim, device);
    }

    [Fact]
    public async Task Project_new_show_and_check_then_read_and_write_points_by_name_with_a_log()
    {
        var (sim, _) = Drive();
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var file = Path.Combine(_dir, "drive.mbtb.json");

        var (exit, text) = await Run("project", "new", file, "--tcp", $"127.0.0.1:{ep.Port}", "-P", "library:generic-vfd");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("device 'device' with library:generic-vfd", text);
        Assert.Equal(ExitCodes.Usage, (await Run("project", "new", file)).Exit); // exists
        var project = ProjectFile.Load(file);
        Assert.Equal("drive", project.Name);
        (project with { Log = new ProjectLog { Folder = "logs", MaxFileMb = 1, MaxFiles = 3, Master = true } }).Save(file);
        project = ProjectFile.Load(file);

        (exit, text) = await Run("project", "show", file);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("device: unit 1 on device, profile library:generic-vfd", text);
        Assert.Contains("master on, monitor off", text);
        (exit, text) = await Run("project", "check", file);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Generic variable-frequency drive, 9 point(s) in 1 read(s)", text); // 0–2 and 10–15 in one read across the gap

        (exit, text) = await Run("read", "--project", file, "--point", "SpeedSetpoint", "--point", "StatusWord");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"SpeedSetpoint\s+50 Hz\s+01F4", text);
        Assert.Matches(@"StatusWord\s+Stopped \(0\)", text);

        (exit, text) = await Run("write", "--project", file, "--point", "SpeedSetpoint", "42.5");
        Assert.Equal(ExitCodes.Ok, exit);
        (exit, text) = await Run("read", "--project", file, "--point", "SpeedSetpoint");
        Assert.Matches(@"SpeedSetpoint\s+42\.5 Hz", text);

        Assert.Equal(ExitCodes.Usage, (await Run("read", "--project", file, "--point", "Nope")).Exit);
        Assert.Equal(ExitCodes.Usage, (await Run("write", "--project", file, "--point", "StatusWord", "1")).Exit); // read-only
        Assert.Equal(ExitCodes.Usage, (await Run("read", "--project", file, "--device", "pump", "--point", "x")).Exit);

        // Every exchange went to the project's rolling log as request/response lines.
        var lines = RollingLog.Files(project.LogOptions("master")!).SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.True(lines.Count >= 6, $"{lines.Count} line(s)");
        Assert.Contains(lines, l => l.GetProperty("summary").GetString()!.StartsWith("FC06", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.Equal(1, l.GetProperty("unit").GetInt32()));

        // check fails (exit 4) when a device names a point its profile hasn't.
        var broken = ProjectFile.Load(file) with { Devices = [new ProjectDevice { Name = "device", Profile = "library:generic-vfd", Points = ["Nope"] }] };
        broken.Save(file);
        (exit, text) = await Run("project", "check", file);
        Assert.Equal(ExitCodes.TestsFailed, exit);
        Assert.Contains("'Nope'", text);
    }

    [Fact]
    public async Task Poll_prints_named_values_and_then_only_changes()
    {
        var (sim, device) = Drive();
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var (exit, text) = await Run("poll", "--tcp", $"127.0.0.1:{ep.Port}", "-P", "library:generic-vfd", "--point", "SpeedSetpoint", "--point", "RampTime",
            "--interval", "50", "--times", "3", "--changes");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("2 point(s) in 1 read(s)", text);
        Assert.Matches(@"SpeedSetpoint\s+50 Hz", text);
        Assert.Matches(@"RampTime\s+5 s", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "SpeedSetpoint ")); // unchanged values are printed once

        Assert.Equal(ExitCodes.Usage, (await Run("poll", "--tcp", $"127.0.0.1:{ep.Port}")).Exit); // no profile
    }

    [Fact]
    public async Task Poll_groups_go_to_the_masters_connection_not_the_first_devices()
    {
        var plc = new ModbusSimulator();
        plc.AddDevice(1).Data.WriteRegisters(DataTable.HoldingRegisters, 100, [111]);
        await using var plcEp = plc.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var (drive, _) = Drive();
        await using var driveEp = drive.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));

        var file = Path.Combine(_dir, "two.mbtb.json");
        new ProjectFile
        {
            Name = "two",
            Connections = [new ProjectConnection { Name = "plc", Tcp = $"127.0.0.1:{plcEp.Port}" }, new ProjectConnection { Name = "drives", Tcp = $"127.0.0.1:{driveEp.Port}" }],
            Devices = [new ProjectDevice { Name = "vfd", Connection = "drives", Profile = "library:generic-vfd", Points = ["SpeedSetpoint"] }],
            Master = new ProjectMaster { Connection = "plc", PollGroups = [new ProjectPollGroup { Name = "g", Start = 100, Count = 1 }] },
        }.Save(file);

        var (exit, text) = await Run("poll", "--project", file, "--groups", "--times", "1");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"SpeedSetpoint\s+50 Hz", text);
        Assert.Contains("[g] unit 1 holding 100 +1: 111", text);

        // A master that names no connection: its tag-map device's, as in the app.
        drive.Devices[1].Data.WriteRegisters(DataTable.HoldingRegisters, 1, [222]);
        var project = ProjectFile.Load(file);
        (project with { Master = project.Master! with { Connection = null, Device = "vfd", PollGroups = [new ProjectPollGroup { Name = "g", Start = 1, Count = 1 }] } }).Save(file);
        (exit, text) = await Run("poll", "--project", file, "--groups", "--times", "1");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("[g] unit 1 holding 1 +1: 222", text);
    }

    [Fact]
    public async Task Map_export_and_import_round_trip_a_profile()
    {
        var csv = Path.Combine(_dir, "vfd.csv");
        var json = Path.Combine(_dir, "vfd.json");
        var (exit, text) = await Run("map", "export", "library:generic-vfd", "-o", csv);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Wrote 9 point(s) of Generic variable-frequency drive", text);
        Assert.StartsWith("name,table,address,type", File.ReadAllLines(csv)[0].TrimStart('﻿'));

        (exit, text) = await Run("map", "import", csv, "-o", json, "--name", "My drive");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Wrote 9 point(s)", text);
        var profile = DeviceProfile.FromJson(File.ReadAllText(json));
        Assert.Equal("My drive", profile.Name);
        Assert.True(profile.Draft);
        Assert.Equal(ProfileLibrary.Get("generic-vfd").Points.Select(p => p.Name), profile.Points.Select(p => p.Name));

        // --into merges by name into an existing profile.
        File.WriteAllText(csv, "name,address,unit\nSpeedSetpoint,1,rpm\nExtra,40,\n");
        (exit, _) = await Run("map", "import", csv, "--into", json, "-o", json);
        Assert.Equal(ExitCodes.Ok, exit);
        profile = DeviceProfile.FromJson(File.ReadAllText(json));
        Assert.Equal(10, profile.Points.Count);
        Assert.Equal("rpm", profile.Points.Single(p => p.Name == "SpeedSetpoint").Unit);

        File.WriteAllText(csv, "name,address\nbad,xyz\n");
        (exit, text) = await Run("map", "import", csv);
        Assert.NotEqual(ExitCodes.Ok, exit);
        Assert.Contains("error: Line 2 (bad): 'xyz' is not an address.", text);

        // A vendor sheet: title row, unknown headers chosen with --column, Modicon references with a table column.
        File.WriteAllText(csv, "Pump skid\nNo;Signal text;FC;Where;Kind\n1;Pump speed;3;40011;uint16\n2;Pump run;3;40012;uint16\n");
        (exit, text) = await Run("map", "columns", csv);
        Assert.NotEqual(ExitCodes.Ok, exit);
        Assert.Contains("Header on line 2:", text); // the widest row, under the title
        Assert.Contains("error: Line 2: no header row with a name and an address column", text);
        (exit, text) = await Run("map", "columns", csv, "--header-line", "2", "-c", "name=Signal text", "-c", "address=D", "-c", "type=#5");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Header on line 2:", text);
        Assert.Matches(@"B\s+Signal text\s+→ name\s+e\.g\. Pump speed", text);
        Assert.Matches(@"C\s+FC\s+→ table", text);
        (exit, text) = await Run("map", "import", csv, "-c", "name=Signal text", "-c", "address=D", "-c", "type=#5", "--modicon", "-o", json);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("warning: The header is on line 2", text);
        profile = DeviceProfile.FromJson(File.ReadAllText(json));
        Assert.Equal([("Pump_speed", 10), ("Pump_run", 11)], profile.Points.Select(p => (p.Name, (int)p.Address)));

        (exit, text) = await Run("map", "import", csv, "-c", "colour=A");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("--column 'colour=A': use FIELD=COLUMN", text);
    }

    [Fact]
    public async Task Map_reads_excel_workbooks_and_their_sheets()
    {
        var book = Path.Combine(_dir, "pm100.xlsx");
        var json = Path.Combine(_dir, "pm100.json");
        new XlsxBuilder()
            .Sheet("Cover", [["PM100"]])
            .Sheet("Registers", [["Register", "Parameter Name", "Data Type", "Units"], [0, "Voltage L1", "float32", "V"], [2, "Frequency", "uint16", "Hz"]])
            .Sheet("Setup", [["Register", "Parameter Name"], [100, "Mode"]])
            .Save(book);

        var (exit, text) = await Run("map", "columns", book);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Sheet 'Registers' (the workbook has 'Cover', 'Registers', 'Setup').", text);
        Assert.Matches(@"B\s+Parameter Name\s+→ name\s+e\.g\. Voltage L1", text);

        (exit, text) = await Run("map", "import", book, "-o", json);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("warning: Read sheet 'Registers' of 3", text);
        Assert.Equal(["Voltage_L1", "Frequency"], DeviceProfile.FromJson(File.ReadAllText(json)).Points.Select(p => p.Name));

        (exit, text) = await Run("map", "import", book, "--sheet", "Setup", "--into", json, "-o", json);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.DoesNotContain("warning", text);
        Assert.Equal(["Voltage_L1", "Frequency", "Mode"], DeviceProfile.FromJson(File.ReadAllText(json)).Points.Select(p => p.Name));

        (exit, text) = await Run("map", "columns", book, "--sheet", "Prices");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error: There's no sheet 'Prices'; the workbook has 'Cover', 'Registers', 'Setup'.", text);
        (exit, text) = await Run("map", "import", book, "--sheet", "9");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error: There's no sheet '9'", text);
    }

    [Fact]
    public async Task Test_run_takes_its_connection_unit_and_sequence_from_the_project()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(4, ProfileLibrary.Get("generic-vfd"));
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var file = Path.Combine(_dir, "tests.mbtb.json");
        new ProjectFile
        {
            Connections = [new ProjectConnection { Name = "bench", Tcp = $"127.0.0.1:{ep.Port}" }],
            Tests = new ProjectTests { Connection = "bench", Unit = 4, Sequences = [RepoFile("sequences", "generic-vfd-start-stop.json")] },
        }.Save(file);

        var (exit, text) = await Run("test", "run", "--project", file);
        Assert.True(exit == ExitCodes.Ok, text);
        Assert.Contains("unit 4", text);
        Assert.Contains("16 passed", text);
    }

    [Fact]
    public async Task Emulate_and_proxy_take_their_setup_and_log_from_the_project()
    {
        var emuPort = FreePort();
        var proxyPort = FreePort();
        var file = Path.Combine(_dir, "bench.mbtb.json");
        new ProjectFile
        {
            Emulation = new ProjectEmulation { Profile = "library:generic-3phase-meter", Listen = new ProjectConnection { Name = "emu", Tcp = $"127.0.0.1:{emuPort}" }, Units = "2" },
            Log = new ProjectLog { Folder = "traffic", Monitor = true },
        }.Save(file);

        using var stopEmu = new CancellationTokenSource();
        var emuOut = new SyncWriter();
        var emu = CliApp.RunAsync(["emulate", "--project", file], emuOut, stopEmu.Token);
        await WaitFor(() => emuOut.ToString().Contains("unit 2"));

        using var stopProxy = new CancellationTokenSource();
        var proxyOut = new SyncWriter();
        var proxy = CliApp.RunAsync(["proxy", "--project", file, "--listen", $"127.0.0.1:{proxyPort}", "--to", $"127.0.0.1:{emuPort}"], proxyOut, stopProxy.Token);
        await WaitFor(() => proxyOut.ToString().Contains("Press Ctrl+C"));
        Assert.Contains("Logging traffic to", proxyOut.ToString());

        var (exit, _) = await Run("read", "--tcp", $"127.0.0.1:{proxyPort}", "-u", "2", "-a", "0", "-c", "2");
        Assert.Equal(ExitCodes.Ok, exit);
        await WaitFor(() => proxyOut.ToString().Contains("FC03"));

        await stopProxy.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await proxy);
        await stopEmu.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await emu);

        Assert.Contains("Logged 4 record(s)", proxyOut.ToString()); // connect, request, reply, disconnect
        var logFile = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "traffic"), "monitor-*.jsonl"));
        var lines = File.ReadAllLines(logFile).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(4, lines.Count);
        Assert.Equal(["Request", "Response"], lines.Where(l => l.GetProperty("kind").GetString() == "Frame").Select(l => l.GetProperty("direction").GetString()));
        Assert.Contains("Master connected", lines[0].GetProperty("summary").GetString());
    }
}
