using System.IO;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine.Simulation;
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

        File.WriteAllText(csv, "name,address\nx,\n");
        Assert.StartsWith("Not imported: 1 problem(s)", ed.ImportCsv(csv));
        Assert.Equal("Line 2 (x): no address.", Assert.Single(ed.Problems));
        Assert.Equal(10, ed.Points.Count);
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
}
