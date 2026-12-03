using System.IO;
using System.Net;
using System.Xml.Linq;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.App.Tests;

/// <summary>The Tests and Dashboard tabs, driven the way the UI drives them.</summary>
public sealed class TestingViewModelTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir)!;
        return Path.Combine([dir, .. parts]);
    }

    private static TestsViewModel For(SimulatorEndpoint ep) => new(new ImmediateDispatcher())
    {
        Link = { Host = "127.0.0.1", Port = ep.Port },
        TimeoutMs = 400,
    };

    [Fact]
    public async Task Compliance_run_shows_results_and_saves_reports()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var vm = For(ep);
        vm.Samples = 3;
        vm.AllowWrites = true;
        Assert.True(vm.IsCompliance);
        await vm.RunAsync();

        Assert.False(vm.IsRunning);
        Assert.Equal("Passed.", vm.Status);
        Assert.NotNull(vm.Report);
        Assert.Equal(vm.Report!.Cases.Count, vm.Results.Count);
        Assert.DoesNotContain(vm.Results, r => r.IsProblem);
        Assert.Contains(vm.Results, r => r.Status == "PASS" && r.Spec == "[MB-TCP] §3.1.3");
        Assert.Contains(vm.Notes, n => n.StartsWith("Reply time"));
        Assert.StartsWith("Modbus compliance check: ", vm.Summary);

        // The dashboard can show the Tests tab's traffic.
        var main = new MasterViewModel(new ImmediateDispatcher());
        using var dash = new DashboardViewModel(new ImmediateDispatcher(), main, vm, autoRefresh: false) { Source = DashboardViewModel.Sources[1] };
        Assert.StartsWith(vm.Statistics.Snapshot().Requests + " requests", dash.Headline);
        Assert.Contains(dash.Counters, c => c.Name.StartsWith("Exception 01") && !c.IsProblem);

        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-app-tests-{Guid.NewGuid():N}");
        try
        {
            Assert.True(vm.SaveReport(Path.Combine(dir, "c.xml")));
            Assert.Equal("0", (string)XDocument.Load(Path.Combine(dir, "c.xml")).Root!.Element("testsuite")!.Attribute("failures")!);
            Assert.True(vm.SaveReport(Path.Combine(dir, "c.html")));
            Assert.False(vm.SaveReport(Path.Combine(dir, "c.txt")));
            Assert.StartsWith("Save failed", vm.Status);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Sequence_run_against_the_emulated_vfd()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, ProfileLibrary.Get("generic-vfd"));
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var vm = For(ep);
        vm.Mode = TestMode.Sequence;
        vm.Unit = "";
        vm.SequencePath = RepoFile("sequences", "generic-vfd-start-stop.json");
        Assert.StartsWith("Generic VFD start/stop: 15 step(s), profile generic-vfd, unit 1.", vm.SequenceInfo);
        await vm.RunAsync();
        Assert.True(vm.Report!.Success, string.Join("\n", vm.Report.Cases));
        Assert.Equal(16, vm.Results.Count);
        Assert.Contains("Ran at 25 Hz.", vm.Notes);
        Assert.Contains("TX ", vm.Results[0].Details);
    }

    [Fact]
    public async Task Soak_run_feeds_the_dashboard_and_reports_bad_input()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var vm = For(ep);
        vm.Mode = TestMode.Soak;
        vm.SoakReads = "holding:0:4; coils:0:8";
        vm.SoakDuration = "";
        vm.SoakCount = "40";
        vm.MaxP99Ms = "200";
        await vm.RunAsync();
        Assert.Equal("Passed.", vm.Status);
        Assert.Equal(2, vm.Results.Count);
        Assert.Contains(vm.Notes, n => n.StartsWith("Statistics: Requests  40"));
        Assert.Contains("40 requests", vm.SoakProgress);

        using var dash = new DashboardViewModel(new ImmediateDispatcher(), new MasterViewModel(new ImmediateDispatcher()), vm, autoRefresh: false);
        Assert.StartsWith("No traffic yet on the Master tab", dash.Headline);
        dash.Source = DashboardViewModel.Sources[1];
        Assert.Equal(40, dash.Histogram.Sum(b => b.Count));
        Assert.Contains(dash.Histogram, b => b.Height > 0);
        Assert.Equal(12, dash.Values.Count);
        Assert.Contains(dash.Hints, h => h.Title == "Link healthy");
        dash.Reset();
        Assert.StartsWith("No traffic yet", dash.Headline);

        vm.SoakDuration = "5x";
        vm.SoakCount = "";
        await vm.RunAsync();
        Assert.StartsWith("Couldn't run: '5x'", vm.Status);
        vm.Mode = TestMode.Sequence;
        vm.SequencePath = "";
        await vm.RunAsync();
        Assert.Equal("Couldn't run: Choose a test sequence file.", vm.Status);
    }

    [Fact]
    public async Task Stop_ends_a_soak_with_a_report()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var vm = For(ep);
        vm.Mode = TestMode.Soak;
        vm.SoakDuration = "";
        vm.SoakIntervalMs = 10;
        var run = vm.RunAsync();
        Assert.True(vm.IsRunning);
        await Task.Delay(300);
        await vm.StopAsync();
        await run;
        Assert.False(vm.IsRunning);
        Assert.Contains(vm.Notes, n => n.StartsWith("Stopped by the user"));
    }

    [Fact]
    public async Task Dashboard_on_the_master_tab_explains_exceptions_and_trends()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        sim.Faults.Add(FaultRule.Parse("exception=2,address=50-60"));
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var master = new MasterViewModel(new ImmediateDispatcher()) { Link = { Host = "127.0.0.1", Port = ep.Port } };
        master.Groups.Clear();
        await master.ConnectAsync();
        try
        {
            using var dash = new DashboardViewModel(new ImmediateDispatcher(), master, new TestsViewModel(new ImmediateDispatcher()), autoRefresh: false);
            for (var i = 0; i < 12; i++)
            {
                await master.Master!.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, (ushort)(i % 2 == 0 ? 0 : 55), 2));
                await master.Master.WriteSingleRegisterAsync(1, 0, (ushort)(i * 100));
            }
            dash.Refresh();
            Assert.StartsWith("24 requests", dash.Headline);
            Assert.Contains(dash.Counters, c => c.Name == "Exception 02 IllegalDataAddress" && c.Value.StartsWith("6 "));
            var hint = Assert.Single(dash.Hints, h => h.Title.StartsWith("Address not in the device's map"));
            Assert.False(hint.IsProblem); // only some requests
            var reg0 = Assert.Single(dash.Values, v => v.Name == "unit 1 holding 0");
            Assert.Equal("900", reg0.Last); // the last read of register 0 came before the last write
            Assert.Equal("0…900", reg0.Range);
            Assert.NotEmpty(reg0.Points);
        }
        finally
        {
            await master.DisconnectAsync();
        }
    }

    [Fact]
    public void Main_window_has_the_tests_and_dashboard()
    {
        var main = new MainViewModel(new ImmediateDispatcher());
        Assert.NotNull(main.Tests);
        Assert.NotNull(main.Dashboard);
        main.Dashboard.Refresh();
        Assert.Contains(main.Dashboard.Counters, c => c.Name == "Requests" && c.Value == "0");
        Assert.Equal("The trend starts after two seconds of traffic.", main.Dashboard.TrendCaption);
    }
}
