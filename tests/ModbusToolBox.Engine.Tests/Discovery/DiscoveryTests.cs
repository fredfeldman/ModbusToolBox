using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Discovery;

public class DiscoveryTests
{
    private static readonly IPEndPoint Loopback = new(IPAddress.Loopback, 0);
    private static readonly SerialTiming Timing = SerialTiming.ForBaudRate(19200);

    // ---------------- unit scan ----------------

    [Fact]
    public async Task Scan_finds_the_units_behind_a_tcp_server()
    {
        var sim = new ModbusSimulator();
        foreach (var u in new byte[] { 1, 2, 17 }) sim.AddDevice(u);
        await using var ep = sim.StartTcp(Loopback, FramingMode.Tcp);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp,
            new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(80) });

        var seen = new List<UnitScanResult>();
        var report = await UnitScanner.ScanAsync(master, UnitScanner.ParseUnits("1-3,17,18"), progress: seen.Add);
        Assert.Equal([1, 2, 17], report.Found.Select(f => (int)f.Unit));
        Assert.Equal(5, seen.Count);
        Assert.Equal(UnitScanStatus.Absent, report.Results.Single(r => r.Unit == 3).Status);
        Assert.Contains("Answered", report.Results[0].Detail);

        // Behind a gateway, missing units come back at once as exception 0B instead of timing out.
        sim.UnknownUnit = UnknownUnitPolicy.GatewayTargetFailedToRespond;
        report = await UnitScanner.ScanAsync(master, [3, 4]);
        Assert.All(report.Results, r => Assert.Equal(UnitScanStatus.GatewayNoResponse, r.Status));
        Assert.Empty(report.Found);
    }

    [Fact]
    public async Task Scan_on_a_serial_line_skips_broadcast_and_reports_exceptions_as_present()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(3, new DeviceProfile { Blocks = [new RegisterBlock { Table = DataTable.InputRegisters, Start = 0, Count = 1 }] });
        sim.AddDevice(5);
        var (a, b) = PipeTransport.CreatePair();
        await using var ep = await sim.StartAsync(b, FramingMode.Rtu, Timing);
        await using var master = new ModbusMaster(a, FramingMode.Rtu, new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(80), SerialTiming = Timing });

        var report = await UnitScanner.ScanAsync(master, UnitScanner.ParseUnits("0-6"));
        Assert.Equal([3, 5], report.Found.Select(f => (int)f.Unit));
        Assert.DoesNotContain(report.Results, r => r.Unit == 0);
        Assert.Contains(report.Notes, n => n.StartsWith("Address 0 skipped"));
        // Unit 3 has no holding registers: exception 02 still proves it's there.
        Assert.Contains("exception 02", report.Results.Single(r => r.Unit == 3).Detail);
    }

    [Theory]
    [InlineData("1-3", new byte[] { 1, 2, 3 })]
    [InlineData("5, 0x10, 2-3", new byte[] { 2, 3, 5, 16 })]
    public void Unit_lists(string text, byte[] expected) => Assert.Equal(expected, UnitScanner.ParseUnits(text));

    [Theory]
    [InlineData("")]
    [InlineData("256")]
    [InlineData("5-2")]
    [InlineData("x")]
    public void Bad_unit_lists(string text) => Assert.Throws<FormatException>(() => UnitScanner.ParseUnits(text));

    // ---------------- serial auto-detect ----------------

    /// <summary>
    /// A serial port that only gets through when the master's settings match the device's: at any other setting the
    /// device sees garbage, as a real UART would at the wrong baud rate or parity.
    /// </summary>
    private sealed class SettingsGate(PipeTransport inner, SerialCandidate candidate, SerialCandidate device) : IModbusTransport
    {
        public static readonly List<string> Opened = [];
        private bool Match => candidate.BaudRate == device.BaudRate && candidate.Parity == device.Parity && candidate.DataBits == device.DataBits;
        public string Description => $"gate {candidate}";
        public bool IsOpen => inner.IsOpen;
        public bool IsDatagram => false;
        public Task OpenAsync(CancellationToken ct = default) { lock (Opened) Opened.Add(candidate.ToString()); return inner.OpenAsync(ct); }
        public Task CloseAsync() => inner.CloseAsync();
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
            inner.SendAsync(Match ? data : data.ToArray().Select(x => (byte)(x ^ 0x5A)).ToArray(), ct);
        public ValueTask<ReceivedChunk> ReceiveAsync(CancellationToken ct = default) => inner.ReceiveAsync(ct);
        public void DiscardInput() => inner.DiscardInput();
        public async ValueTask DisposeAsync() => await inner.CloseAsync();
    }

    [Theory]
    [InlineData(19200, Parity.Even, 8, FramingMode.Rtu)]
    [InlineData(9600, Parity.None, 8, FramingMode.Rtu)]
    [InlineData(38400, Parity.Even, 7, FramingMode.Ascii)]
    public async Task Detect_finds_the_device_settings(int baud, Parity parity, int dataBits, FramingMode framing)
    {
        var device = new SerialCandidate(baud, parity, dataBits, parity == Parity.None ? StopBits.Two : StopBits.One, framing);
        var sim = new ModbusSimulator();
        sim.AddDevice(7);
        var (a, b) = PipeTransport.CreatePair();
        await using var ep = await sim.StartAsync(b, framing, framing == FramingMode.Rtu ? SerialTiming.ForBaudRate(baud) : null);

        var attempts = new List<AutoDetectAttempt>();
        var candidates = SerialAutoDetect.Candidates([19200, 9600, 38400]);
        var result = await SerialAutoDetect.DetectAsync(c => new SettingsGate(a, c, device), [7], candidates,
            TimeSpan.FromMilliseconds(40), progress: attempts.Add);

        Assert.True(result.Found, string.Join("; ", result.Notes));
        Assert.Equal(device.ToString(), result.Settings!.ToString());
        Assert.Equal((byte)7, result.Unit);
        Assert.Equal(attempts.Count, candidates.ToList().FindIndex(c => c.ToString() == device.ToString()) + 1);
        Assert.All(attempts.SkipLast(1), x => Assert.Equal(UnitScanStatus.Absent, x.Result.Status));
    }

    [Fact]
    public async Task Detect_reports_when_nothing_answers()
    {
        var (a, _) = PipeTransport.CreatePair();
        var device = new SerialCandidate(1200, Parity.Odd, 8, StopBits.One, FramingMode.Rtu);
        var result = await SerialAutoDetect.DetectAsync(c => new SettingsGate(a, c, device), [1],
            SerialAutoDetect.Candidates([9600], ascii: false), TimeSpan.FromMilliseconds(20));
        Assert.False(result.Found);
        Assert.Equal(3, result.Attempts.Count);
        Assert.Contains(result.Notes, n => n.StartsWith("Nothing answered"));
        Assert.Throws<ArgumentException>(() => SerialAutoDetect.DetectAsync(_ => a, [0]).GetAwaiter().GetResult());
    }

    [Fact]
    public void Candidates_put_the_common_settings_first()
    {
        var c = SerialAutoDetect.Candidates();
        Assert.Equal("19200 8E1 RTU", c[0].ToString());
        Assert.Equal("19200 8N2 RTU", c[1].ToString());
        Assert.Equal("19200 7E1 ASCII", c.First(x => x.Framing == FramingMode.Ascii).ToString());
        Assert.Equal(SerialAutoDetect.CommonBaudRates.Count * 6, c.Count);
    }

    // ---------------- network sweep ----------------

    [Theory]
    [InlineData("192.168.1.0/30", "192.168.1.1,192.168.1.2")]
    [InlineData("10.0.0.5-7", "10.0.0.5,10.0.0.6,10.0.0.7")]
    [InlineData("10.0.0.254-10.0.1.1", "10.0.0.254,10.0.0.255,10.0.1.0,10.0.1.1")]
    [InlineData("127.0.0.1, 10.1.1.1/32", "127.0.0.1,10.1.1.1")]
    public void Sweep_targets(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", NetworkSweep.ParseTargets(text)));

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("10.0.0.9-3")]
    [InlineData("hostname")]
    [InlineData("")]
    public void Bad_sweep_targets(string text) => Assert.Throws<FormatException>(() => NetworkSweep.ParseTargets(text));

    [Fact]
    public async Task Sweep_finds_modbus_and_tells_it_from_other_servers()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(Loopback, FramingMode.Tcp);

        // A web server on another port: answers with text, not MBAP.
        var web = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        var webPort = ((IPEndPoint)web.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var webTask = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var c = await web.AcceptTcpClientAsync(stop.Token);
                    var s = c.GetStream();
                    await s.ReadAtLeastAsync(new byte[64], 1, throwOnEndOfStream: false, stop.Token);
                    await s.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray(), stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var progress = 0;
        var results = await NetworkSweep.SweepAsync([IPAddress.Loopback], new SweepOptions { Ports = [ep.Port, webPort, closedPort] },
            progress: (done, total) => progress = Math.Max(progress, done));
        await stop.CancelAsync();
        web.Stop();
        await webTask;

        Assert.Equal(3, progress);
        Assert.Equal(2, results.Count);
        var modbus = results.Single(r => r.Port == ep.Port);
        Assert.True(modbus.IsModbus);
        Assert.Contains("Modbus/TCP: unit 1 answered", modbus.Detail);
        Assert.False(results.Single(r => r.Port == webPort).IsModbus);
    }

    // ---------------- device probe ----------------

    private static DeviceProfile MappedDevice() => new()
    {
        Name = "Probe target",
        Identity = new DeviceIdentity { VendorName = "Acme", ProductCode = "PX-1", MajorMinorRevision = "2.4", ServerIdHex = "2A" },
        Link = new LinkBehaviour { SupportedFunctions = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x0F, 0x10, 0x11, 0x2B], MaxQuantity = new() { [0x03] = 20 } },
        Blocks =
        [
            new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 100, Count = 50 },
            new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 1000, Count = 10 },
            new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 1010, Count = 3, Access = PointAccess.WriteOnly },
            new RegisterBlock { Table = DataTable.InputRegisters, Start = 0, Count = 10 },
            new RegisterBlock { Table = DataTable.Coils, Start = 0, Count = 16 },
        ],
    };

    [Fact]
    public async Task Probe_finds_functions_ranges_limits_and_identity_without_writing()
    {
        var sim = new ModbusSimulator();
        var device = sim.AddDevice(4, MappedDevice());
        var before = device.Data.ReadRegisters(DataTable.HoldingRegisters, 100, 50);
        await using var ep = sim.StartTcp(Loopback, FramingMode.Tcp);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(500) });
        var activity = new List<SimulatorActivity>();
        sim.Activity += a => { lock (activity) activity.Add(a); };

        var probe = new DeviceProbe(master, new ProbeOptions { RangeEnd = 2000 });
        var messages = new List<string>();
        probe.Progress += messages.Add;
        var report = await probe.ProbeAsync(4);

        FunctionSupport Support(byte fc) => report.Functions.Single(f => f.Function == fc).Support;
        Assert.Equal(FunctionSupport.Supported, Support(0x03));
        Assert.Equal(FunctionSupport.Supported, Support(0x05)); // rejected the illegal coil value with 03
        Assert.Equal(FunctionSupport.Supported, Support(0x10)); // rejected quantity 0 with 03
        Assert.Equal(FunctionSupport.NotSupported, Support(0x07));
        Assert.Equal(FunctionSupport.NotSupported, Support(0x17));
        Assert.Equal(FunctionSupport.NotTried, Support(0x06));

        string Ranges(DataTable t) => string.Join(", ", report.Tables.Single(x => x.Table == t).Ranges);
        Assert.Equal("100–149 (50), 1000–1009 (10)", Ranges(DataTable.HoldingRegisters));
        Assert.Equal("0–9 (10)", Ranges(DataTable.InputRegisters));
        Assert.Equal("0–15 (16)", Ranges(DataTable.Coils));
        Assert.Equal("", Ranges(DataTable.DiscreteInputs));
        Assert.Equal(20, report.Tables.Single(x => x.Table == DataTable.HoldingRegisters).MaxQuantity);
        Assert.Null(report.Tables.Single(x => x.Table == DataTable.InputRegisters).MaxQuantity);

        Assert.Contains(report.Identity, o => o.StandardId == DeviceIdObject.VendorName && o.Text == "Acme");
        Assert.Contains(report.Identity, o => o.StandardId == DeviceIdObject.ProductCode && o.Text == "PX-1");
        Assert.Equal(0x2A, report.ServerId![0]);
        Assert.Contains("Acme", report.Describe());
        Assert.Contains(messages, m => m.StartsWith("HoldingRegisters"));

        // Nothing was written.
        Assert.Equal(before, device.Data.ReadRegisters(DataTable.HoldingRegisters, 100, 50));
        lock (activity)
        {
            // The write codes were only tested with requests the device must reject: every one got exception 03.
            var writes = activity.Where(x => x.Request is WriteSingleRegisterRequest or WriteMultipleRegistersRequest or WriteSingleCoilRequest or WriteMultipleCoilsRequest).ToList();
            Assert.Equal(3, writes.Count);
            Assert.All(writes, w => Assert.Equal([(byte)((byte)w.Request!.Function | 0x80), 0x03], w.ResponsePdu));
        }
        lock (activity) Assert.Equal(report.Requests, activity.Count(a => a.Kind == ActivityKind.Request)); // every request counted
    }

    [Fact]
    public async Task Probe_of_a_missing_device_stops_early()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(Loopback, FramingMode.Tcp);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(30) });
        var report = await new DeviceProbe(master).ProbeAsync(9);
        Assert.All(report.Functions, f => Assert.True(f.Support is FunctionSupport.NoReply or FunctionSupport.NotTried));
        Assert.Empty(report.Tables);
        Assert.Contains(report.Notes, n => n.StartsWith("No function code got a reply"));
    }

    [Fact]
    public async Task Probe_respects_the_request_budget()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(Loopback, FramingMode.Tcp);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp);
        var report = await new DeviceProbe(master, new ProbeOptions { Functions = false, Identity = false, MaxRequestsPerTable = 50 }).ProbeAsync(1);
        Assert.All(report.Tables, t => Assert.True(t.Truncated && t.Requests == 50));
        Assert.Contains("Stopped after 50 requests", report.Tables[0].Notes[0]);
    }

    // ---------------- gateway ----------------

    [Fact]
    public async Task Gateway_routes_by_unit_and_answers_0A_and_0B()
    {
        // Units 1–5 on an RTU line (only 1 and 2 present), unit 20 on a TCP device, nothing else routed.
        var line = new ModbusSimulator();
        line.AddDevice(1).Data.Set(DataTable.HoldingRegisters, 0, 111);
        line.AddDevice(2).Data.Set(DataTable.HoldingRegisters, 0, 222);
        var (devSide, gwSide) = PipeTransport.CreatePair();
        await using var lineEp = await line.StartAsync(devSide, FramingMode.Rtu, Timing);
        var tcpDevice = new ModbusSimulator();
        tcpDevice.AddDevice(20).Data.Set(DataTable.HoldingRegisters, 0, 2020);
        await using var tcpEp = tcpDevice.StartTcp(Loopback, FramingMode.Tcp);

        var monitor = new BusMonitor();
        var gateway = new ModbusProxy(monitor) { ResponseTimeout = TimeSpan.FromMilliseconds(150) };
        await using var gw = gateway.StartGateway(Loopback,
        [
            new GatewayRoute(1, 5, new ProxyTarget(() => gwSide, FramingMode.Rtu, Timing, Shared: true)),
            new GatewayRoute(20, 20, ProxyTarget.Tcp("127.0.0.1", tcpEp.Port)),
        ]);
        Assert.Contains("Gateway TCP", gw.Description);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", gw.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromSeconds(2) });

        Assert.Equal(new ushort[] { 111 }, await master.ReadHoldingRegistersAsync(1, 0, 1));
        Assert.Equal(new ushort[] { 222 }, await master.ReadHoldingRegistersAsync(2, 0, 1));
        Assert.Equal(new ushort[] { 2020 }, await master.ReadHoldingRegistersAsync(20, 0, 1));

        var read = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1);
        var silent = await master.ExecuteAsync(3, read);
        Assert.Equal(ExceptionCode.GatewayTargetDeviceFailedToRespond, Assert.IsType<ExceptionResponse>(silent.Response).Code);
        var unrouted = await master.ExecuteAsync(7, read);
        Assert.Equal(ExceptionCode.GatewayPathUnavailable, Assert.IsType<ExceptionResponse>(unrouted.Response).Code);
        Assert.True(unrouted.RoundTrip < TimeSpan.FromMilliseconds(100), "No route is answered at once.");

        // The scanner reads the gateway's answers correctly.
        var scan = await UnitScanner.ScanAsync(master, [1, 2, 3, 7, 20]);
        Assert.Equal([1, 2, 20], scan.Found.Select(f => (int)f.Unit));
        Assert.Equal(UnitScanStatus.GatewayNoResponse, scan.Results.Single(r => r.Unit == 3).Status);
        Assert.Equal(UnitScanStatus.GatewayNoPath, scan.Results.Single(r => r.Unit == 7).Status);

        var frames = monitor.Records.Where(r => r.Kind == MonitorRecordKind.Frame).ToList();
        Assert.Contains(frames, f => f.Link == "gateway → master" && f.IsException);
        Assert.Contains(frames, f => f.Issues.Any(i => i.StartsWith("No route for unit 7")));
        Assert.Contains(frames, f => f.Issues.Any(i => i.Contains("answered exception 0B")));
        Assert.Contains(frames, f => f.Format == FrameFormat.Rtu);
        Assert.Equal(0, monitor.Statistics.NoReply);
    }

    [Fact]
    public async Task Gateway_answers_0A_when_the_line_cannot_be_opened()
    {
        var gateway = new ModbusProxy(new BusMonitor());
        await using var gw = gateway.StartGateway(Loopback,
            [new GatewayRoute(1, 247, new ProxyTarget(() => new SerialTransport(new SerialSettings("COM250", 19200)), FramingMode.Rtu, Timing, Shared: true))]);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", gw.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromSeconds(3) });
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.Equal(ExceptionCode.GatewayPathUnavailable, Assert.IsType<ExceptionResponse>(t.Response).Code);
    }
}
