using System.IO;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.Tests;

/// <summary>The Emulation tab and the profile editor, driven the way the UI drives them.</summary>
public sealed class EmulationViewModelTests
{
    private static ModbusMaster MasterFor(EmulationViewModel vm) =>
        new(new TcpTransport("127.0.0.1", vm.Runner!.Endpoints[0].Endpoint.Port), FramingMode.Tcp,
            new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(400) });

    [Fact]
    public async Task Emulation_tab_runs_a_library_profile_with_a_live_panel()
    {
        var vm = new EmulationViewModel(new ImmediateDispatcher());
        Assert.True(vm.Library.Count >= 5);
        vm.Link.Host = "127.0.0.1";
        vm.Link.Port = 0;
        vm.Units = "1-2";
        vm.SelectedLibrary = vm.Library.Single(l => l.Id == "generic-vfd");
        await vm.StartAsync();
        try
        {
            Assert.True(vm.IsRunning, vm.Status);
            Assert.Equal(2, vm.Devices.Count);
            var panel = vm.SelectedDevice!;
            Assert.Equal(1, panel.UnitId);
            Assert.True(panel.HasStates);
            Assert.Contains("ExtraWriteDelay", panel.Quirks);
            Assert.StartsWith("Initialising", panel.State);

            panel.SelectedState = "Running";
            panel.ForceState();
            Assert.StartsWith("Running", panel.State);
            var setpoint = panel.Points.Single(p => p.Name == "SpeedSetpoint");
            setpoint.SetTo = "25";
            setpoint.SetTo = "banana";
            Assert.NotEmpty(setpoint.Error);
            panel.Refresh();
            Assert.Equal("25 Hz", setpoint.Value);
            Assert.StartsWith("25", panel.Points.Single(p => p.Name == "OutputFrequency").Value);

            await using (var m = MasterFor(vm))
            {
                Assert.Equal(new ushort[] { 2, 250 }, await m.ReadHoldingRegistersAsync(1, 10, 2));
                var t = await m.ExecuteAsync(2, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 10, 1));
                Assert.Equal(ExceptionCode.ServerDeviceBusy, Assert.IsType<ExceptionResponse>(t.Response).Code); // unit 2 still initialising
            }
            // The master's disconnect is logged from the simulator's thread; let it land before reading the log.
            for (var i = 0; i < 100 && !panel.Recent.ToArray().Any(l => l.Contains("disconnected")); i++) await Task.Delay(20);
            Assert.Contains(panel.Recent, l => l.Contains("unit 1"));
            Assert.DoesNotContain(panel.Recent, l => l.Contains("unit 2"));
            Assert.Contains(vm.Activity, l => l.Contains("exception 06"));

            panel.PowerCycle();
            Assert.StartsWith("Initialising", panel.State);
            Assert.Equal("25 Hz", setpoint.Value); // non-volatile
        }
        finally
        {
            await vm.StopAsync();
        }
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Emulation_tab_runs_a_plant_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-app-plant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "plant.json");
            File.WriteAllText(path, """
                { "name": "Shop", "endpoints": [ { "tcp": "127.0.0.1:0", "devices": [
                  { "unit": 3, "name": "Oven", "profile": "generic-temperature-controller", "values": { "Setpoint": "180" } },
                  { "unit": 4, "profile": "generic-plc-io" } ] } ] }
                """);
            var vm = new EmulationViewModel(new ImmediateDispatcher()) { UsePlant = true, PlantPath = path };
            await vm.StartAsync();
            try
            {
                Assert.True(vm.IsRunning, vm.Status);
                Assert.Equal([3, 4], vm.Devices.Select(d => d.UnitId));
                Assert.Contains("Oven", vm.Devices[0].Title);
                Assert.Equal("180 °C", vm.Devices[0].Points.Single(p => p.Name == "Setpoint").Value);
                await using var m = MasterFor(vm);
                await m.WriteSingleCoilAsync(4, 0, true);
                vm.SelectedDevice = vm.Devices[1];
                Assert.Equal("ON", vm.Devices[1].Points.Single(p => p.Name == "DI_0").Value);
            }
            finally
            {
                await vm.StopAsync();
            }

            var bad = new EmulationViewModel(new ImmediateDispatcher()) { UsePlant = true, PlantPath = Path.Combine(dir, "missing.json") };
            await bad.StartAsync();
            Assert.False(bad.IsRunning);
            Assert.StartsWith("Start failed", bad.Status);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Profile_editor_edits_validates_saves_and_hands_over()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-app-editor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var main = new MainViewModel(new ImmediateDispatcher());
            var ed = main.ProfileEditor;
            ed.SelectedLibrary = ed.Library.Single(l => l.Id == "generic-vfd");
            ed.OpenLibrary();
            Assert.Null(ed.FilePath);
            Assert.Contains("state machine (6 states", ed.AdvancedSummary);
            Assert.Equal(9, ed.Points.Count);

            // A broken formula and a duplicate name are reported, and saving is refused.
            ed.Points.Single(p => p.Name == "MotorCurrent").Formula = "OutputFrequency * Nope";
            ed.AddPoint();
            ed.SelectedPoint!.Name = "RampTime";
            var path = Path.Combine(dir, "my-vfd.json");
            Assert.False(ed.Save(path));
            Assert.Contains(ed.Problems, p => p.Contains("Nope"));
            Assert.Contains(ed.Problems, p => p.Contains("twice"));
            Assert.False(File.Exists(path));

            ed.Points.Single(p => p.Name == "MotorCurrent").Formula = "OutputFrequency * 0.2";
            ed.SelectedPoint.Name = "Torque";
            ed.SelectedPoint.Address = 20;
            ed.SelectedPoint.Unit = "Nm";
            ed.Name = "My VFD";
            ed.SupportedFunctions = "3, 6, 16";
            ed.MinRequestGapMs = 5;
            Assert.True(ed.Save(path), string.Join("; ", ed.Problems));

            var saved = DeviceProfile.Load(path);
            Assert.Equal("My VFD", saved.Name);
            Assert.Equal([3, 6, 16], saved.Link.SupportedFunctions!);
            Assert.Equal(5, saved.Link.MinRequestGapMs);
            Assert.Contains(saved.Points, p => p is { Name: "Torque", Address: 20, Unit: "Nm" });
            Assert.NotNull(saved.StateMachine); // kept although the form doesn't show it
            Assert.Equal(5, saved.OnWrite.Count);

            // JSON page round trip.
            ed.Json = ed.Json.Replace("\"name\": \"My VFD\"", "\"name\": \"Renamed\"");
            ed.ApplyJson();
            Assert.Equal("Renamed", ed.Name);
            ed.Json = "{ \"schemaVersion\": 2, \"points\": [ { \"name\": \"t\" } ] }";
            ed.ApplyJson();
            Assert.Equal("Renamed", ed.Name);
            Assert.NotEmpty(ed.Problems);

            // Emulate: saves and switches to the Emulation tab with this file.
            ed.EmulateCommand.Execute(null);
            Assert.Equal(2, main.SelectedTab);
            Assert.Equal(path, main.Emulation.ProfilePath);
            Assert.False(main.Emulation.UsePlant);
            Assert.Equal("Renamed", DeviceProfile.Load(path).Name);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Quick_plant_from_the_link_settings()
    {
        var vm = new EmulationViewModel(new ImmediateDispatcher()) { Units = "2,5", ProfilePath = "x.json", ReplayPath = "c.pcapng", ReplayFallback = true };
        vm.Link.Kind = LinkKind.Serial;
        vm.Link.PortName = "COM9";
        vm.Link.BaudRate = 9600;
        var plant = vm.BuildQuickPlant();
        var e = Assert.Single(plant.Endpoints);
        Assert.Equal("COM9", e.Serial);
        Assert.Equal("rtu", e.Framing);
        Assert.Equal(9600, e.BaudRate);
        Assert.Equal([2, 5], e.Devices.Select(d => d.Unit));
        Assert.All(e.Devices, d => Assert.Equal(("x.json", "c.pcapng", true), (d.Profile, d.Replay, d.ReplayFallback)));
        Assert.Empty(plant.Validate());
    }
}
