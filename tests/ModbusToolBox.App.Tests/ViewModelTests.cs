using System.IO;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.App.Tests;

/// <summary>
/// The app's view models driven the way the UI drives them: the master tab polling the simulator tab
/// over loopback TCP. Engine events arrive on background threads; a lock-free immediate dispatcher is
/// enough here because nothing is bound to WPF controls.
/// </summary>
public sealed class ViewModelTests : IAsyncLifetime
{
    private sealed class LockingDispatcher : IUiDispatcher
    {
        public void Post(Action action) { lock (this) action(); }
    }

    private readonly LockingDispatcher _ui = new();
    private MainViewModel _vm = null!;

    public async Task InitializeAsync()
    {
        _vm = new MainViewModel(_ui);
        var sim = _vm.Simulator;
        sim.Link.Host = "127.0.0.1";
        sim.Link.Port = 0;
        sim.Units = "1-2";
        await sim.StartAsync();
        Assert.True(sim.IsRunning, sim.Status);

        var master = _vm.Master;
        master.Link.Host = "127.0.0.1";
        master.Link.Port = sim.ListeningPort!.Value;
        master.TimeoutMs = 300;
    }

    public async Task DisposeAsync() => await _vm.DisposeAsync();

    private T Locked<T>(Func<T> read) { lock (_ui) return read(); }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public void Value_sources_apply_live_show_in_the_grid_and_come_off_again()
    {
        var sim = _vm.Simulator;
        var device = sim.Simulator!.Devices[2];
        device.Data.Set(DataTable.HoldingRegisters, 0, 21);
        sim.NewSource = "hr:1-2=hr(0) * 2";
        Locked(() => { sim.AddSource(); return 0; });
        Assert.Equal("", sim.SourceError);
        Assert.Equal(42, device.Data.Get(DataTable.HoldingRegisters, 2));

        sim.SelectedUnit = 2;
        var row = sim.Points.Single(p => p.Address == 1);
        Assert.Equal("hr(0) * 2", row.Source);
        Assert.Equal("42", row.Value);

        sim.NewSource = "hr:1=Speed";
        Locked(() => { sim.AddSource(); return 0; });
        Assert.Contains("'Speed'", sim.SourceError);
        Assert.Single(sim.Sources);

        Locked(() => { sim.RemoveSource(sim.Sources[0]); return 0; });
        Assert.Null(device.Data.GetSource(DataTable.HoldingRegisters, 1));
        Assert.Equal("", sim.Points.Single(p => p.Address == 1).Source);
    }

    [Fact]
    public async Task Poll_group_shows_live_values_from_the_simulator()
    {
        var device = _vm.Simulator.Simulator!.Devices[1];
        device.Data.WriteRegisters(DataTable.HoldingRegisters, 0, [100, 200, 300]);

        var master = _vm.Master;
        var group = master.Groups[0];
        group.Count = 3;
        group.IntervalMs = 50;
        await master.ConnectAsync();
        Assert.True(master.IsConnected, master.Status);

        await WaitFor(() => Locked(() => group.Rows.Count == 3 && group.Rows[2].Value == "300"), "first poll");
        Assert.Equal("012C", Locked(() => group.Rows[2].Raw));

        // A change on the simulator side shows up on the next poll and is flagged as changed.
        device.Data.Set(DataTable.HoldingRegisters, 1, 222);
        await WaitFor(() => Locked(() => group.Rows[1].Value == "222"), "changed value");
        Assert.True(Locked(() => group.Rows[1].Changed));
        Assert.Contains("OK", Locked(() => group.Status));
        Assert.Contains("polls", Locked(() => group.Statistics));
        Assert.NotEmpty(Locked(() => master.Traffic.ToArray()));
    }

    [Fact]
    public async Task Editing_a_grid_value_writes_to_the_device()
    {
        var device = _vm.Simulator.Simulator!.Devices[1];
        var master = _vm.Master;
        var group = master.Groups[0];
        group.Start = 10;
        group.Count = 4;
        group.IntervalMs = 100;
        await master.ConnectAsync();
        await WaitFor(() => Locked(() => group.Rows.Count == 4), "first poll");

        await master.WriteAsync(group, Locked(() => group.Rows[0]), "1234");
        Assert.Equal(1234, device.Data.Get(DataTable.HoldingRegisters, 10));

        // A 32-bit float goes out as FC 16 in the chosen word order.
        group.Format = ValueFormat.F32;
        group.WordOrder = WordOrder.WordSwap;
        await WaitFor(() => Locked(() => group.Rows.Count == 2), "float rows");
        await master.WriteAsync(group, Locked(() => group.Rows[1]), "1.5");
        Assert.Equal(new ushort[] { 0x0000, 0x3FC0 }, device.Data.ReadRegisters(DataTable.HoldingRegisters, 12, 2));
        await WaitFor(() => Locked(() => group.Rows[1].Value == "1.5"), "read back");

        // Coils accept on/off.
        group.Function = FunctionCode.ReadCoils;
        await WaitFor(() => Locked(() => group.Rows.Count == 4 && group.Rows[0].Raw is "0" or "1"), "coil rows");
        await master.WriteAsync(group, Locked(() => group.Rows[2]), "on");
        Assert.Equal(1, device.Data.Get(DataTable.Coils, 12));

        await master.WriteAsync(group, Locked(() => group.Rows[2]), "maybe");
        Assert.True(group.HasError);
    }

    [Fact]
    public async Task Simulator_faults_show_in_the_master()
    {
        var sim = _vm.Simulator;
        sim.NewFault = "exception=6,unit=2";
        sim.AddFault();
        Assert.Single(sim.Faults);

        var master = _vm.Master;
        master.Groups[0].IntervalMs = 50;
        master.AddGroup();
        var g2 = master.Groups[1];
        g2.UnitId = 2;
        g2.IntervalMs = 50;
        await master.ConnectAsync();

        await WaitFor(() => Locked(() => g2.Status.Contains("ServerDeviceBusy")), "exception on unit 2");
        Assert.True(Locked(() => g2.HasError));
        await WaitFor(() => Locked(() => master.Groups[0].Status.StartsWith("OK")), "unit 1 ok");
        await WaitFor(() => Locked(() => sim.Activity.Any(a => a.Contains("exception 06"))), "activity log");

        sim.RemoveFault(sim.Faults[0]);
        await WaitFor(() => Locked(() => g2.Status.StartsWith("OK")), "fault removed");

        sim.NewFault = "nonsense";
        sim.AddFault();
        Assert.NotEmpty(sim.FaultError);
    }

    [Fact]
    public void Simulator_data_view_edits_the_device()
    {
        var sim = _vm.Simulator;
        sim.ViewStart = 5;
        sim.ViewCount = 3;
        Assert.Equal(3, sim.Points.Count);
        sim.Points[0].Value = "-2";
        Assert.Equal(0xFFFE, sim.Simulator!.Devices[1].Data.Get(DataTable.HoldingRegisters, 5));
        Assert.Equal("FFFE", sim.Points[0].Hex);
        sim.Points[1].Value = "abc";
        Assert.NotEmpty(sim.Points[1].Error);

        sim.Table = DataTable.Coils;
        sim.Points[0].Value = "1";
        Assert.Equal(1, sim.Simulator.Devices[1].Data.Get(DataTable.Coils, 5));
        Assert.Contains("Bus messages", sim.Counters);
    }

    [Fact]
    public async Task Frame_builder_sends_raw_pdus_and_the_reply_is_decoded()
    {
        var tools = _vm.FrameTools;
        Assert.False(tools.SendCommand.CanExecute(null));

        tools.SelectedTemplate = FrameToolsViewModel.Templates.First(t => t.Label.StartsWith("FC17"));
        Assert.Equal("11", tools.BuilderPdu);
        Assert.Equal("01 11 C0 2C", tools.RtuFrame);
        Assert.Equal(":0111EE\\r\\n", tools.AsciiFrame); // LRC = -(01 + 11) = EE

        await _vm.Master.ConnectAsync();
        Assert.True(tools.SendCommand.CanExecute(null));
        await tools.SendAsync();
        Assert.StartsWith("Success", tools.SendResult);
        Assert.Equal(FrameDirection.Response, tools.DecoderDirection);
        Assert.True(tools.DecoderValid, tools.DecoderSummary);
        Assert.Contains(tools.Fields, f => f.Name.StartsWith("Server ID"));

        // A deliberately bad request: the simulator answers with exception 03.
        tools.BuilderPdu = "03 0000 007E";
        Assert.Contains("exception 03", tools.BuilderMessage);
        await tools.SendAsync();
        Assert.StartsWith("ExceptionResponse", tools.SendResult);
        Assert.Contains(tools.Fields, f => f.Name == "Exception code" && f.Value.Contains("IllegalDataValue"));
    }

    [Fact]
    public void Decoder_checksums_timing_and_converter()
    {
        var tools = _vm.FrameTools;
        Assert.True(tools.DecoderValid);
        tools.DecoderInput = "01 03 00 6B 00 03 74 18";
        Assert.False(tools.DecoderValid);
        Assert.Contains(tools.DecoderMessages, m => m.Contains("CRC"));
        tools.DecoderInput = "hello";
        Assert.False(tools.DecoderValid);

        tools.ChecksumInput = "02 07";
        Assert.StartsWith("0x1241", tools.CrcResult); // [MB-SL] CRC example: 02 07 -> 41 12
        Assert.Contains("41 12", tools.CrcResult);

        tools.TimingBaud = 9600;
        Assert.Contains("Character time: 1145.8 µs", tools.TimingResult);
        tools.TimingBaud = 38400;
        Assert.Contains("t3.5: 1750 µs", tools.TimingResult);

        var conv = _vm.Converter;
        conv.EncodeValue = "123.456";
        conv.EncodeFormat = ValueFormat.F32;
        conv.EncodeOrder = WordOrder.WordSwap;
        conv.UseEncoded();
        Assert.Contains(conv.Rows, r => r is { Format: ValueFormat.F32, Order: WordOrder.WordSwap } && r.Value == "123.456001");
        conv.RegistersInput = "xyz";
        Assert.NotEmpty(conv.Error);
    }

    [Fact]
    public async Task Monitor_proxy_sits_between_master_and_simulator_then_saves_and_reopens()
    {
        var sim = _vm.Simulator;
        var mon = _vm.Monitor;
        mon.Mode = MonitorMode.Proxy;
        mon.ProxyListen.Host = "127.0.0.1";
        mon.ProxyListen.Port = 0;
        mon.ProxyTarget.Host = "127.0.0.1";
        mon.ProxyTarget.Port = sim.ListeningPort!.Value;
        mon.NewFault = "exception=2,unit=2";
        mon.AddFault();
        await mon.StartAsync();
        Assert.True(mon.IsRunning, mon.Status);

        var master = _vm.Master;
        master.Link.Port = mon.ListeningPort!.Value;
        master.Groups[0].IntervalMs = 50;
        master.AddGroup();
        master.Groups[1].UnitId = 2;
        master.Groups[1].IntervalMs = 50;
        await master.ConnectAsync();
        await WaitFor(() => Locked(() => master.Groups[1].Status.Contains("IllegalDataAddress") && mon.RecordCount >= 8), "traffic through the proxy");
        await master.DisconnectAsync();
        await mon.StopAsync();

        Assert.False(mon.IsRunning);
        Assert.Contains("frames", mon.Statistics);
        Assert.Contains(mon.Rows, r => r.Link == "proxy (fault) → master");

        // Problems-only shows just the faulted exchanges.
        var all = mon.Rows.Count;
        mon.ProblemsOnly = true;
        Assert.InRange(mon.Rows.Count, 1, all - 1);
        Assert.All(mon.Rows, r => Assert.True(r.HasProblem));
        mon.ProblemsOnly = false;
        Assert.Equal(all, mon.Rows.Count);

        // Selecting a reply shows its pairing and the dissected fields.
        mon.SelectedRow = mon.Rows.First(r => r.Record.IsResponse && !r.Record.IsException);
        Assert.Contains("Reply to #", mon.Detail);
        Assert.Contains(mon.Fields, f => f.Name.StartsWith("Transaction"));

        var path = Path.Combine(Path.GetTempPath(), $"mbtb-app-{Guid.NewGuid():N}.pcapng");
        try
        {
            Assert.Contains("(PCAPNG)", mon.Save(path));
            var frames = mon.Rows.Count(r => r.Record.Kind == Engine.Monitoring.MonitorRecordKind.Frame);
            mon.Clear();
            Assert.Empty(mon.Rows);

            mon.Mode = MonitorMode.File;
            await mon.OpenFileAsync(path);
            Assert.Equal(frames, mon.Rows.Count(r => r.Record.Kind == Engine.Monitoring.MonitorRecordKind.Frame));
            Assert.Contains("Modbus", mon.Status);
        }
        finally
        {
            File.Delete(path);
        }

        mon.Mode = MonitorMode.Proxy;
        mon.ProxyTarget.Kind = LinkKind.Udp;
        await mon.StartAsync();
        Assert.StartsWith("Start failed", mon.Status);
        Assert.False(mon.IsRunning);
    }

    [Fact]
    public async Task Discovery_scans_the_simulator_then_probes_the_selected_unit()
    {
        var disc = _vm.Discovery;
        disc.Mode = DiscoveryMode.Scan;
        disc.Link.Host = "127.0.0.1";
        disc.Link.Port = _vm.Simulator.ListeningPort!.Value;
        disc.Units = "1-4";
        disc.TimeoutMs = 200;
        await disc.StartAsync();

        Assert.False(disc.IsRunning);
        Assert.Equal([1, 2], Locked(() => disc.Results.Where(r => r.Found).Select(r => (int)r.Unit!.Value).ToList()));
        Assert.Contains("2", disc.Status);

        disc.SelectedRow = Locked(() => disc.Results.First(r => r.Found && r.Unit == 2));
        disc.ProbeRange = "0-999";
        await disc.ProbeSelectedAsync();
        Assert.Equal(DiscoveryMode.Probe, disc.Mode);
        Assert.Equal(2, disc.ProbeUnit);
        Assert.Contains("Function codes:", disc.Report);

        disc.Mode = DiscoveryMode.Scan;
        disc.Units = "nonsense";
        await disc.StartAsync();
        Assert.StartsWith("Failed", disc.Status);
    }

    [Fact]
    public async Task Monitor_gateway_routes_units_and_answers_0A_for_the_rest()
    {
        var mon = _vm.Monitor;
        mon.Mode = MonitorMode.Gateway;
        Assert.True(mon.IsProxyMode);
        Assert.True(mon.IsGatewayMode);
        mon.ProxyListen.Host = "127.0.0.1";
        mon.ProxyListen.Port = 0;
        mon.ProxyTarget.Host = "127.0.0.1";
        mon.ProxyTarget.Port = _vm.Simulator.ListeningPort!.Value;
        mon.GatewayUnits = "1";
        await mon.StartAsync();
        Assert.True(mon.IsRunning, mon.Status);
        Assert.Contains("Gateway", mon.Status);

        var master = _vm.Master;
        master.Link.Port = mon.ListeningPort!.Value;
        master.Groups[0].IntervalMs = 50;
        master.AddGroup();
        master.Groups[1].UnitId = 2;
        master.Groups[1].IntervalMs = 50;
        await master.ConnectAsync();
        await WaitFor(() => Locked(() => master.Groups[0].Status.StartsWith("OK")
                                         && master.Groups[1].Status.Contains("GatewayPathUnavailable")), "routed and unrouted replies");
        await master.DisconnectAsync();
        await mon.StopAsync();
        Assert.Contains(mon.Rows, r => r.Link == "gateway → master");

        mon.GatewayUnits = "1,5";
        await mon.StartAsync();
        Assert.False(mon.IsRunning);
        Assert.StartsWith("Start failed", mon.Status);
    }

    [Fact]
    public async Task Invalid_settings_are_reported_not_thrown()
    {
        var master = _vm.Master;
        master.Groups[0].Count = 0;
        master.Link.Port = 1; // nothing listens there
        await master.ConnectAsync();
        Assert.False(master.IsConnected);
        Assert.StartsWith("Connect failed", master.Status);

        var sim = new SimulatorViewModel(_ui) { Units = "0" };
        await sim.StartAsync();
        Assert.False(sim.IsRunning);
        Assert.StartsWith("Start failed", sim.Status);
    }
}
