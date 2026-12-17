using System.IO;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Project;

namespace ModbusToolBox.App.Tests;

/// <summary>The Master tab's tag map and traffic log, and saving/opening the app's setup as a project (PLAN.md §3.10).</summary>
public sealed class ProjectViewModelTests : IAsyncLifetime
{
    private sealed class LockingDispatcher : IUiDispatcher
    {
        public void Post(Action action) { lock (this) action(); }
    }

    private readonly LockingDispatcher _ui = new();
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mbtb-app-{Guid.NewGuid():N}")).FullName;
    private MainViewModel _vm = null!;

    public async Task InitializeAsync()
    {
        _vm = new MainViewModel(_ui);
        var sim = _vm.Simulator;
        sim.Link.Host = "127.0.0.1";
        sim.Link.Port = 0;
        sim.Units = "1";
        sim.ProfilePath = "library:generic-vfd";
        await sim.StartAsync();
        Assert.True(sim.IsRunning, sim.Status);

        var master = _vm.Master;
        master.Link.Host = "127.0.0.1";
        master.Link.Port = sim.ListeningPort!.Value;
        master.TimeoutMs = 300;
    }

    public async Task DisposeAsync()
    {
        await _vm.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private T Locked<T>(Func<T> read) { lock (_ui) return read(); }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        // The emulated drive answers 06 Busy for its first 2 s.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    private TagRow Tag(string name) => Locked(() => _vm.Master.Tags.Single(t => t.Name == name));

    [Fact]
    public async Task Tag_map_reads_the_emulated_drive_by_name_writes_edits_and_logs_traffic()
    {
        var master = _vm.Master;
        master.Groups[0].Enabled = false; // only the tag map polls
        master.Log.Enabled = true;
        master.Log.Folder = Path.Combine(_dir, "logs");
        master.SelectedTagLibrary = master.TagLibrary.Single(l => l.Id == "generic-vfd");
        Assert.Equal("library:generic-vfd", master.TagProfile);
        master.TagIntervalMs = 100;
        master.LoadTagMap();
        Assert.True(master.HasTagMap, master.TagStatus);
        Assert.Equal(9, master.Tags.Count);
        Assert.StartsWith("Generic variable-frequency drive: 9 point(s) in 1 read(s), unit 1.", master.TagStatus);
        Assert.False(Tag("StatusWord").IsWritable);
        Assert.True(Tag("SpeedSetpoint").IsWritable);

        await master.ConnectAsync();
        Assert.True(master.IsConnected, master.Status);
        await WaitFor(() => Locked(() => Tag("StatusWord").Value == "Stopped (0)"), "the drive to finish initialising");
        Assert.Equal("50 Hz", Locked(() => Tag("SpeedSetpoint").Value));
        Assert.Equal("01F4", Locked(() => Tag("SpeedSetpoint").Raw));
        Assert.Equal("HR 1", Tag("SpeedSetpoint").Where);

        // Editing a value writes it, scaled; the enum label works for the control word.
        Locked(() => Tag("SpeedSetpoint").Value = "42.5 Hz");
        var device = _vm.Simulator.Simulator!.Devices[1];
        await WaitFor(() => device.Data.Get(DataTable.HoldingRegisters, 1) == 425, "the write");
        await WaitFor(() => Locked(() => Tag("SpeedSetpoint").Value == "42.5 Hz"), "the read-back");
        await WaitFor(() => Locked(() => master.TagStatus).StartsWith("Wrote SpeedSetpoint", StringComparison.Ordinal), "the write status");

        Locked(() => Tag("SpeedSetpoint").Value = "fast");
        await WaitFor(() => Locked(() => master.TagStatus.StartsWith("Can't write 'fast'", StringComparison.Ordinal)), "the refusal");

        await master.DisconnectAsync();
        var files = Directory.GetFiles(Path.Combine(_dir, "logs"), "master-*.jsonl");
        Assert.Single(files);
        var lines = File.ReadAllLines(files[0]);
        Assert.Contains(lines, l => l.Contains("FC06", StringComparison.Ordinal));
        // The device refused the read across the gap 3–9 once it was up; the map then read the two runs.
        Assert.Contains(lines, l => l.Contains("IllegalDataAddress", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("\"direction\":\"Response\"", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.Contains($"\"link\":\"TCP 127.0.0.1:{master.Link.Port}\"", l, StringComparison.Ordinal));
        Assert.Contains("Logged", master.Log.Status);
    }

    [Fact]
    public void Profile_editor_exports_and_imports_register_map_csv()
    {
        var ed = _vm.ProfileEditor;
        ed.SelectedLibrary = ed.Library.Single(l => l.Id == "generic-vfd");
        ed.OpenLibrary();
        var csv = Path.Combine(_dir, "vfd.csv");
        Assert.Equal($"Wrote 9 point(s) to {csv}.", ed.ExportCsv(csv));

        // One-based numbers from a manual: 2 → address 1, which replaces SpeedSetpoint by name; Torque is new.
        File.WriteAllText(csv, "Tag,Register,Units,Multiplier\nSpeedSetpoint,2,rpm,\nTorque,21,Nm,0.1\n");
        Assert.Equal("Imported vfd.csv: 1 point(s) added, 1 replaced. Validate, then save.", ed.ImportCsv(csv, oneBased: true));
        Assert.Equal(10, ed.Points.Count);
        var torque = ed.Points.Single(p => p.Name == "Torque").ToPoint();
        Assert.Equal((20, "Nm", 0.1), ((int)torque.Address, torque.Unit, torque.Scale));
        Assert.Equal("rpm", ed.Points.Single(p => p.Name == "SpeedSetpoint").ToPoint().Unit);

        File.WriteAllText(csv, "name,address\nx,zz\n");
        Assert.StartsWith("Not imported: 1 problem(s)", ed.ImportCsv(csv));
        Assert.Equal("Line 2 (x): 'zz' is not an address.", Assert.Single(ed.Problems));
        Assert.Equal(10, ed.Points.Count);
    }

    [Fact]
    public void The_import_dialog_finds_the_header_lets_columns_be_chosen_and_previews()
    {
        const string csv = "Pump skid map\n\nItem;Signal text;Where;Kind;Remarks\n1;Pump speed;40011;uint16;setpoint\n2;Pump run;40012;uint16;\n";
        var import = new CsvImportViewModel(csv, "skid.csv");
        Assert.Equal("3", import.HeaderLine);
        Assert.Equal(["A", "B", "C", "D", "E"], import.Columns.Select(c => c.Letter));
        Assert.Equal("description", import.Columns[4].Field);
        Assert.False(import.CanImport);
        Assert.Contains("Line 3: the header needs a name and an address column.", import.Problems);

        import.Columns[1].Field = "name";
        import.Columns[2].Field = "address";
        import.Columns[3].Field = "type";
        Assert.True(import.CanImport);
        Assert.StartsWith("2 point(s) to import", import.Summary);
        Assert.Equal([10, 11], import.Result!.Points.Select(p => (int)p.Address)); // Modicon references without a table column

        // A field fills one column: choosing name for column A takes it off column B.
        import.Columns[0].Field = "name";
        Assert.Equal(CsvImportViewModel.NotUsed, import.Columns[1].Field);
        Assert.Equal(["_1", "_2"], import.Result!.Points.Select(p => p.Name));
        import.Columns[1].Field = "name";

        var ed = _vm.ProfileEditor;
        ed.New();
        Assert.StartsWith("Imported skid.csv: 2 point(s) added", ed.ImportPoints(import.Result!, import.FileName));
        Assert.Equal(["Pump_speed", "Pump_run"], ed.Points.Select(p => p.Name));
    }

    [Fact]
    public void The_import_dialog_reads_a_workbook_and_switches_sheets()
    {
        var path = Path.Combine(_dir, "pm100.xlsx");
        new ModbusToolBox.Engine.Tests.Projects.XlsxBuilder()
            .Sheet("Cover", [["PM100"]])
            .Sheet("Registers", [["Register", "Parameter Name", "Data Type"], [0, "Voltage L1", "float32"], [2, "Frequency", "uint16"]])
            .Sheet("Setup", [["Title row"], ["Reg", "What", "Unit"], [100, "Mode", ""]])
            .Save(path);

        var import = CsvImportViewModel.FromFile(path);
        Assert.Equal("pm100.xlsx", import.FileName);
        Assert.True(import.HasSheets);
        Assert.Equal(["Cover", "Registers", "Setup"], import.Sheets);
        Assert.Equal("Registers", import.Sheet);
        Assert.Equal("1", import.HeaderLine);
        Assert.True(import.CanImport);
        Assert.Equal(["Voltage_L1", "Frequency"], import.Result!.Points.Select(p => p.Name));
        Assert.DoesNotContain(import.Problems, p => p.Contains("Read sheet"));

        // Another sheet: its header is found again and its columns chosen by hand.
        import.Sheet = "Setup";
        Assert.Equal("2", import.HeaderLine);
        Assert.Equal(["Reg", "What", "Unit"], import.Columns.Select(c => c.Header));
        Assert.False(import.CanImport);
        import.Columns[1].Field = "name";
        Assert.True(import.CanImport);
        Assert.Equal([("Mode", 100)], import.Result!.Points.Select(p => (p.Name, (int)p.Address)));

        import.Sheet = "Cover";
        Assert.False(import.CanImport);
    }

    [Fact]
    public async Task Save_and_open_a_project_restores_every_tab_without_starting_anything()
    {
        var master = _vm.Master;
        master.TagProfile = "library:generic-vfd";
        Assert.Equal("generic-vfd", master.SelectedTagLibrary?.Id);
        master.TagProfile = "my-drive.json";
        Assert.Null(master.SelectedTagLibrary);
        master.TagProfile = "library:generic-vfd";
        master.TagUnit = 1;
        master.TagIntervalMs = 250;
        master.LoadTagMap();
        master.Groups[0].Start = 10;
        master.Groups[0].Count = 6;
        master.Log.Enabled = true;
        master.Log.Folder = Path.Combine(_dir, "logs");
        master.Log.MaxFiles = 4;
        var port = master.Link.Port;
        _vm.Simulator.NewSource = "ir:0-3=sine,max=500,period=2000";
        _vm.Simulator.AddSource();

        var path = Path.Combine(_dir, "bench.mbtb.json");
        Assert.Equal($"Saved {path}.", _vm.SaveProject(path));
        Assert.Equal(path, _vm.ProjectPath);
        Assert.Equal("bench", _vm.ProjectName);
        Assert.Contains("bench", _vm.WindowTitle);

        var saved = ProjectFile.Load(path);
        Assert.Equal($"127.0.0.1:{port}", saved.GetConnection("master").Tcp);
        var device = Assert.Single(saved.Devices);
        Assert.Equal(("library:generic-vfd", 1, 250), (device.Profile, device.Unit, device.IntervalMs));
        Assert.Equal(device.Name, saved.Master!.Device);
        Assert.Equal((10, 6), (saved.Master.PollGroups[0].Start, saved.Master.PollGroups[0].Count));
        Assert.Equal(("logs", 4, true), (saved.Log!.Folder, saved.Log.MaxFiles, saved.Log.Master)); // relative to the project
        Assert.Equal("library:generic-vfd", saved.Simulator!.Profile);
        Assert.Equal(["ir:0-3=sine,min=0,max=500,period=2000"], saved.Simulator.Sources);
        Assert.DoesNotContain(ProjectChecker.Check(saved), i => i.IsError);

        var other = new MainViewModel(_ui);
        try
        {
            Assert.Equal("Opened bench.", await other.OpenProjectAsync(path));
            Assert.Equal(port, other.Master.Link.Port);
            Assert.Equal("Generic variable-frequency drive", other.Master.TagMapName);
            Assert.Equal("generic-vfd", other.Master.SelectedTagLibrary?.Id); // the dropdown shows it too
            Assert.Equal(250, other.Master.TagIntervalMs);
            Assert.Equal(9, other.Master.Tags.Count);
            Assert.Equal((10, 6), (other.Master.Groups[0].Start, other.Master.Groups[0].Count));
            Assert.True(other.Master.Log.Enabled);
            Assert.Equal(Path.Combine(_dir, "logs"), other.Master.Log.Folder);
            Assert.Equal("library:generic-vfd", other.Simulator.ProfilePath);
            Assert.Equal("ir:0-3=sine,min=0,max=500,period=2000", Assert.Single(other.Simulator.Sources).ToString());
            Assert.False(other.Master.IsConnected);
            Assert.False(other.Simulator.IsRunning);

            // Saving again where it is keeps the name; a broken file is reported, not thrown.
            Assert.Equal($"Saved {path}.", other.SaveProject(path));
            File.WriteAllText(Path.Combine(_dir, "broken.mbtb.json"), "{ \"connections\": [ { \"name\": \"x\" } ] }");
            Assert.StartsWith("Can't open", await other.OpenProjectAsync(Path.Combine(_dir, "broken.mbtb.json")));
            Assert.Equal(path, other.ProjectPath);

            await other.NewProjectAsync();
            Assert.Null(other.ProjectPath);
            Assert.Equal("Untitled", other.ProjectName);
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    private string WriteProject(string name, string json)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public async Task A_device_point_list_is_used_and_unit_changes_after_loading_are_saved()
    {
        var path = WriteProject("points.mbtb.json", """
            { "name": "points",
              "connections": [ { "name": "plc", "tcp": "127.0.0.1:1502" } ],
              "devices": [ { "name": "drive", "unit": 3, "profile": "library:generic-vfd", "points": [ "StatusWord", "SpeedSetpoint" ] } ],
              "master": { "connection": "plc", "device": "drive" } }
            """);
        Assert.Equal("Opened points.", await _vm.OpenProjectAsync(path));
        var m = _vm.Master;
        Assert.Equal(["SpeedSetpoint", "StatusWord"], m.Tags.Select(t => t.Name)); // in the profile's order
        Assert.StartsWith("Generic variable-frequency drive: 2 of 9 point(s)", m.TagStatus);

        // Unit and interval take effect without pressing Load again, so they're what gets saved.
        m.TagUnit = 7;
        m.TagIntervalMs = 400;
        Assert.Equal($"Saved {path}.", _vm.SaveProject(path));
        var device = Assert.Single(ProjectFile.Load(path).Devices);
        Assert.Equal(("drive", "plc", 7, 400), (device.Name, device.Connection, device.Unit, device.IntervalMs));
        Assert.Equal(["StatusWord", "SpeedSetpoint"], device.Points);

        // Another profile drops the point list (it named the old profile's points); clearing drops the device.
        m.TagProfile = "another-device.json";
        Assert.Null(m.TagPoints);
        m.ClearTagMap();
        _vm.SaveProject(path);
        var saved = ProjectFile.Load(path);
        Assert.Empty(saved.Devices);
        Assert.Null(saved.Master!.Device);
    }

    [Fact]
    public async Task Saving_keeps_allow_writes_on_the_connections_the_tabs_show()
    {
        var path = WriteProject("api.mbtb.json", """
            { "name": "api",
              "connections": [ { "name": "plc", "tcp": "127.0.0.1:1502", "allowWrites": true },
                               { "name": "bench", "tcp": "127.0.0.1:1503" },
                               { "name": "other", "tcp": "127.0.0.1:1504", "allowWrites": true } ],
              "master": { "connection": "plc" },
              "tests": { "connection": "bench" } }
            """);
        Assert.Equal("Opened api.", await _vm.OpenProjectAsync(path));
        Assert.Equal($"Saved {path}.", _vm.SaveProject(path));
        var saved = ProjectFile.Load(path).Connections.ToDictionary(c => c.Name, c => c.AllowWrites);
        Assert.Equal(new Dictionary<string, bool> { ["plc"] = true, ["bench"] = false, ["other"] = true }, saved);
    }

    [Fact]
    public async Task A_device_whose_tag_map_cant_load_is_kept_when_saving()
    {
        // A profile file that has gone, and a device on a connection the Master tab doesn't use.
        foreach (var (file, device, problem) in new[]
        {
            ("gone.mbtb.json", """{ "name": "drive", "unit": 4, "profile": "moved-away.json", "points": [ "A" ] }""", "Can't load the tag map"),
            ("other.mbtb.json", """{ "name": "drive", "connection": "plc2", "unit": 4, "profile": "library:generic-vfd" }""", "is on connection 'plc2'"),
        })
        {
            var path = WriteProject(file, $$"""
                { "name": "keep",
                  "connections": [ { "name": "plc1", "tcp": "127.0.0.1:1502" }, { "name": "plc2", "tcp": "10.0.0.2:502" } ],
                  "devices": [ {{device}} ],
                  "master": { "connection": "plc1", "device": "drive" } }
                """);
            var original = Assert.Single(ProjectFile.Load(path).Devices);
            var status = await _vm.OpenProjectAsync(path);
            Assert.Contains(problem, status);
            Assert.False(_vm.Master.HasTagMap);
            Assert.Equal(1502, _vm.Master.Link.Port); // the master's own connection

            Assert.Equal($"Saved {path}.", _vm.SaveProject(path));
            var saved = ProjectFile.Load(path);
            Assert.Equal(original, Assert.Single(saved.Devices), DeviceComparer.Instance);
            Assert.Equal("drive", saved.Master!.Device);
            Assert.Equal("plc1", saved.Master.Connection);
        }
    }

    private sealed class DeviceComparer : IEqualityComparer<ProjectDevice>
    {
        public static readonly DeviceComparer Instance = new();
        public bool Equals(ProjectDevice? a, ProjectDevice? b) =>
            a is not null && b is not null && (a.Name, a.Connection, a.Unit, a.Profile, a.IntervalMs) == (b.Name, b.Connection, b.Unit, b.Profile, b.IntervalMs)
            && (a.Points ?? []).SequenceEqual(b.Points ?? []);
        public int GetHashCode(ProjectDevice d) => d.Name.GetHashCode(StringComparison.Ordinal);
    }

    [Fact]
    public void An_edited_tag_loses_only_what_its_display_adds()
    {
        var text = new PointDefinition { Name = "Label", Address = 0, Type = ValueFormat.Ascii, Size = 8, Unit = "x" };
        Assert.Equal("Pump (A)", MasterViewModel.ValueToWrite(text, " Pump (A) "));
        var number = new PointDefinition { Name = "Speed", Address = 1, Unit = "Hz" };
        Assert.Equal("(5)", MasterViewModel.ValueToWrite(number, "(5) Hz")); // no enum: brackets aren't a label
        var state = new PointDefinition { Name = "State", Address = 2, Enum = new() { ["1"] = "Running" } };
        Assert.Equal("1", MasterViewModel.ValueToWrite(state, "Running (1)"));
        var flags = new PointDefinition { Name = "Flags", Address = 3, Bits = new() { ["Fault"] = 3 } };
        Assert.Equal("9", MasterViewModel.ValueToWrite(flags, "9 [Fault]"));
    }

    [Fact]
    public async Task The_master_uses_its_device_connection_when_it_names_none()
    {
        var path = WriteProject("devconn.mbtb.json", """
            { "name": "devconn",
              "connections": [ { "name": "plc1", "tcp": "127.0.0.1:1502" }, { "name": "plc2", "tcp": "127.0.0.1:2502" } ],
              "devices": [ { "name": "drive", "connection": "plc2", "profile": "library:generic-vfd" } ],
              "master": { "device": "drive" } }
            """);
        Assert.Equal("Opened devconn.", await _vm.OpenProjectAsync(path));
        Assert.Equal(2502, _vm.Master.Link.Port);
        Assert.True(_vm.Master.HasTagMap, _vm.Master.TagStatus);
        _vm.SaveProject(path);
        var saved = ProjectFile.Load(path);
        Assert.Equal("plc2", saved.Master!.Connection);
        Assert.Equal("plc2", Assert.Single(saved.Devices).Connection);
        Assert.Equal("127.0.0.1:1502", saved.GetConnection("plc1").Tcp); // untouched
    }

    [Fact]
    public async Task Saving_keeps_the_only_connection_when_the_master_names_none()
    {
        var path = WriteProject("single.mbtb.json", """
            { "name": "single",
              "connections": [ { "name": "plc", "tcp": "127.0.0.1:1502" } ],
              "devices": [ { "name": "drive", "profile": "library:generic-vfd" } ],
              "master": { "device": "drive" } }
            """);
        Assert.Equal("Opened single.", await _vm.OpenProjectAsync(path));
        Assert.Equal(1502, _vm.Master.Link.Port);
        _vm.Master.Link.Port = 1503;
        _vm.Tests.Link.Port = 1503; // the Tests tab opened on the same connection
        Assert.Equal($"Saved {path}.", _vm.SaveProject(path));
        var saved = ProjectFile.Load(path);
        var only = Assert.Single(saved.Connections); // no second "master" connection
        Assert.Equal(("plc", "127.0.0.1:1503"), (only.Name, only.Tcp));
        Assert.Equal("plc", saved.Master!.Connection);
        Assert.Equal("plc", Assert.Single(saved.Devices).Connection);
    }

    [Fact]
    public async Task Opening_a_serial_project_resets_data_and_stop_bits_to_their_defaults()
    {
        var link = _vm.Master.Link;
        link.DataBits = 7;
        link.StopBits = 2;
        var path = WriteProject("serial.mbtb.json", """
            { "name": "serial", "connections": [ { "name": "line", "serial": "COM9", "baudRate": 9600, "parity": "even" } ] }
            """);
        Assert.Equal("Opened serial.", await _vm.OpenProjectAsync(path));
        Assert.Equal((8, 1), (link.DataBits, link.StopBits));
    }
}
