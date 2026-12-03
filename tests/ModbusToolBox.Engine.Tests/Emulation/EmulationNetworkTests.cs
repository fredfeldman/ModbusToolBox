using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Emulation;

/// <summary>Emulated devices on real links: quirks, plant files, learning and record → replay.</summary>
public class EmulationNetworkTests
{
    private static readonly MasterOptions Options = new() { ResponseTimeout = TimeSpan.FromMilliseconds(400) };
    private static readonly SerialTiming Timing = SerialTiming.ForBaudRate(19200);
    private static readonly IPEndPoint Loopback = new(IPAddress.Loopback, 0);

    private static DeviceProfile Quirky(string quirks, string link = "") => DeviceProfile.FromJson($$"""
        {
          "schemaVersion": 2, "name": "quirky",
          {{link}}
          "blocks": [ { "table": "holdingRegisters", "start": 0, "count": 100 } ],
          "quirks": [ {{quirks}} ]
        }
        """);

    private static ModbusMaster TcpMaster(SimulatorEndpoint ep, MasterOptions? options = null) =>
        new(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp, options ?? Options);

    private static async Task<TransactionOutcome> Read(ModbusMaster m, byte unit, ushort start = 0, ushort count = 1) =>
        (await m.ExecuteAsync(unit, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, start, count))).Outcome;

    private static async Task WaitFor(Func<bool> condition, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Unit_id_quirks_on_tcp()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, ProfileLibrary.Get("generic-legacy-energy-meter"));
        var notes = new List<string>();
        sim.Activity += a => { lock (notes) if (a.Note is { } n) notes.Add(n); };
        await using (var ep = sim.StartTcp(Loopback))
        await using (var m = TcpMaster(ep))
        {
            Assert.Equal(TransactionOutcome.Success, await Read(m, 1));
            Assert.Equal(TransactionOutcome.Success, await Read(m, 255));
            Assert.Equal(TransactionOutcome.Timeout, await Read(m, 0));
            Assert.Equal(TransactionOutcome.Timeout, await Read(m, 7));
        }
        lock (notes) Assert.Contains(notes, n => n.Contains("only answers Unit ID 1 or 255"));

        var careless = new ModbusSimulator();
        careless.AddDevice(1, Quirky("""{ "kind": "ignoresUnitId" }"""));
        await using var ep2 = careless.StartTcp(Loopback);
        await using var m2 = TcpMaster(ep2);
        Assert.Equal(TransactionOutcome.Success, await Read(m2, 42));
    }

    [Fact]
    public async Task Answers_broadcast_on_serial()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, ProfileLibrary.Get("generic-temperature-controller"));
        sim.AddDevice(2);
        var activity = new List<SimulatorActivity>();
        sim.Activity += a => { lock (activity) activity.Add(a); };
        var (a, b) = PipeTransport.CreatePair();
        await using var ep = await sim.StartAsync(b, FramingMode.Rtu, Timing);
        await using var m = new ModbusMaster(a, FramingMode.Rtu, Options with { SerialTiming = Timing });

        await m.ExecuteAsync(0, new WriteSingleRegisterRequest(1, 2));
        await WaitFor(() => { lock (activity) return activity.Any(x => x.Broadcast && x.ResponseAdu is not null); });
        Assert.Equal(2, sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 1));
        Assert.Equal(2, sim.Devices[2].Data.Get(DataTable.HoldingRegisters, 1));
        lock (activity) Assert.Contains(activity, x => x.Note?.Contains("answers broadcasts") == true);
    }

    [Fact]
    public async Task Extra_write_delay_and_wrong_byte_count()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, Quirky("""{ "kind": "extraWriteDelay", "value": 120 }, { "kind": "wrongByteCountAbove", "value": 10 }""",
            """ "link": { "supportedFunctions": [3, 6, 16] }, """));
        await using var ep = sim.StartTcp(Loopback);
        await using var m = TcpMaster(ep);

        var sw = Stopwatch.StartNew();
        Assert.Equal(TransactionOutcome.Success, await Read(m, 1, 0, 10));
        var read = sw.ElapsedMilliseconds;
        sw.Restart();
        await m.WriteSingleRegisterAsync(1, 0, 5);
        var write = sw.ElapsedMilliseconds;
        Assert.True(write >= 110, $"write took {write} ms");
        Assert.True(write > read + 60, $"read {read} ms, write {write} ms");

        Assert.Equal(TransactionOutcome.InvalidResponse, await Read(m, 1, 0, 11));
    }

    [Fact]
    public async Task Min_request_gap_ignores_requests_that_come_too_soon()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, Quirky("", """ "link": { "minRequestGapMs": 200 }, """));
        await using var ep = sim.StartTcp(Loopback);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ep.Port);
        var s = client.GetStream();
        byte[] Request(byte tid) => [0, tid, 0, 0, 0, 6, 1, 3, 0, 0, 0, 1];
        await s.WriteAsync((byte[])[.. Request(1), .. Request(2)]);

        var buffer = new byte[256];
        var total = 0;
        using var cts = new CancellationTokenSource(600);
        try
        {
            while (true) total += await s.ReadAsync(buffer.AsMemory(total), cts.Token);
        }
        catch (OperationCanceledException) { }
        Assert.Equal(11, total);   // one reply: 7-byte MBAP + 03 02 00 00
        Assert.Equal(1, buffer[1]); // to the first request

        await Task.Delay(250);
        await s.WriteAsync(Request(3));
        var n = await s.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(11, n);
        Assert.Equal(3, buffer[1]);
    }

    [Fact]
    public async Task Idle_disconnect_and_single_client()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, Quirky("""{ "kind": "idleDisconnect", "value": 1 }, { "kind": "singleTcpClient" }"""));
        await using var ep = sim.StartTcp(Loopback);

        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, ep.Port);
        await Task.Delay(100);
        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, ep.Port);
        var n = await second.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, n); // closed at once

        var sw = Stopwatch.StartNew();
        n = await first.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(0, n);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.7, 3);

        // Once the first is gone, a new client gets in.
        await using var m = TcpMaster(ep);
        Assert.Equal(TransactionOutcome.Success, await Read(m, 1));
    }

    [Fact]
    public async Task Plant_on_tcp_and_serial_multidrop()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-plant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "custom.json"), """
                { "schemaVersion": 2, "name": "Custom", "points": [ { "name": "Answer", "address": 7, "value": 42 } ] }
                """);
            var path = Path.Combine(dir, "plant.json");
            File.WriteAllText(path, """
                {
                  "name": "Test plant",
                  "endpoints": [
                    { "tcp": "127.0.0.1:0", "devices": [ { "unit": 1, "profile": "generic-plc-io" } ] },
                    { "serial": "PIPE", "baudRate": 19200, "framing": "rtu", "devices": [
                        { "unit": 1, "profile": "library:generic-vfd", "state": "Running", "values": { "SpeedSetpoint": "30" } },
                        { "unit": 2, "profile": "custom.json", "faults": [ "exception=6,fc=6" ] },
                        { "unit": 3 }
                    ] }
                  ]
                }
                """);
            var plant = PlantFile.Load(path);
            Assert.Empty(plant.Validate());
            var (a, b) = PipeTransport.CreatePair();
            await using var runner = await PlantRunner.StartAsync(plant, _ => b);
            Assert.Equal(2, runner.Endpoints.Count);

            await using (var tcp = TcpMaster(runner.Endpoints[0].Endpoint))
            {
                await tcp.WriteSingleCoilAsync(1, 5, true);
                Assert.True((await tcp.ReadDiscreteInputsAsync(1, 5, 1))[0]);
            }

            await using var rtu = new ModbusMaster(a, FramingMode.Rtu, Options with { SerialTiming = Timing });
            Assert.Equal(new ushort[] { 2, 300 }, await rtu.ReadHoldingRegistersAsync(1, 10, 2));
            Assert.Equal(new ushort[] { 42 }, await rtu.ReadHoldingRegistersAsync(2, 7, 1));
            var t = await rtu.ExecuteAsync(2, new WriteSingleRegisterRequest(7, 1));
            Assert.Equal(ExceptionCode.ServerDeviceBusy, Assert.IsType<ExceptionResponse>(t.Response).Code);
            Assert.Equal(TransactionOutcome.Success, (await rtu.ExecuteAsync(3, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1))).Outcome);
            Assert.Equal(TransactionOutcome.Timeout, (await rtu.ExecuteAsync(4, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1))).Outcome);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("""{ "endpoints": [] }""", "endpoint")]
    [InlineData("""{ "endpoints": [ { "devices": [ { "unit": 1 } ] } ] }""", "tcp")]
    [InlineData("""{ "endpoints": [ { "tcp": "502", "devices": [ { "unit": 1 }, { "unit": 1 } ] } ] }""", "unit 1")]
    [InlineData("""{ "endpoints": [ { "tcp": "502", "devices": [ { "unit": 0 } ] } ] }""", "unit")]
    public void Plant_validation(string json, string mentions)
    {
        var errors = Assert.Throws<FormatException>(() => PlantFile.FromJson(json)).Message;
        Assert.Contains(mentions, errors, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Learn_a_device_then_emulate_it()
    {
        var sim = new ModbusSimulator();
        var original = sim.AddDevice(1, ProfileLibrary.Get("generic-temperature-controller"));
        await using var ep = sim.StartTcp(Loopback);
        await using var m = TcpMaster(ep, new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(300) });

        var learned = await ProfileLearner.LearnAsync(m, 1, new LearnOptions
        {
            Name = "Learned TC",
            Probe = new ProbeOptions { RangeEnd = 200, Stride = 10, Identity = false },
        });
        Assert.True(learned.Draft);
        Assert.Equal("Learned TC", learned.Name);
        Assert.Contains((byte)3, learned.Link.SupportedFunctions!);
        Assert.Contains((byte)4, learned.Link.SupportedFunctions!);
        Assert.DoesNotContain((byte)1, learned.Link.SupportedFunctions!);
        Assert.Contains(learned.Points, p => p.Name == "HR_0");
        Assert.Contains(learned.Points, p => p.Name == "IR_2");
        Assert.Empty(ProfileValidator.Validate(learned));

        var copy = new SimulatedDevice(1, DeviceProfile.FromJson(learned.ToJson()));
        var r = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 2);
        var values = ((ReadRegistersResponse)ModbusPdu.DecodeResponse(copy.Process(r.ToPdu()).ResponsePdu!, r)).Values;
        Assert.Equal(original.Data.ReadRegisters(DataTable.HoldingRegisters, 0, 2), values);
    }

    [Fact]
    public async Task Record_through_the_proxy_then_replay_gives_the_same_traffic()
    {
        // Field device: the VFD, running, with an exception thrown in.
        var field = new ModbusSimulator();
        field.AddDevice(1, ProfileLibrary.Get("generic-vfd")).Runtime!.ForceState("Running");
        field.Faults.Add(FaultRule.Parse("exception=4,fc=16,times=1"));
        await using var device = field.StartTcp(Loopback);
        var monitor = new BusMonitor();
        var proxy = new ModbusProxy(monitor) { ResponseTimeout = TimeSpan.FromMilliseconds(300) };
        await using var listen = proxy.StartTcp(Loopback, ProxyTarget.Tcp("127.0.0.1", device.Port));

        ModbusRequest[] script =
        [
            new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 10, 6),
            new WriteMultipleRegistersRequest(1, [400]),
            new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 10, 6),
            new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 3),
        ];
        var recorded = new List<byte[]?>();
        await using (var m = TcpMaster(listen))
            foreach (var r in script) recorded.Add((await m.ExecuteAsync(1, r)).Response?.ToPdu());
        await WaitFor(() => monitor.Records.Count(x => x.Kind == MonitorRecordKind.Frame) >= 8);

        var file = Path.Combine(Path.GetTempPath(), $"mbtb-replay-{Guid.NewGuid():N}.pcapng");
        try
        {
            MonitorExport.WritePcapng(file, monitor.Records);
            var replay = ReplayScript.FromCapture(file);
            Assert.Equal(4, replay.Exchanges.Count);

            var sim = new ModbusSimulator();
            sim.AddDevice(1).Replay = replay;
            await using var ep = sim.StartTcp(Loopback);
            await using var m = TcpMaster(ep);
            for (var round = 0; round < 2; round++) // wraps around
                for (var i = 0; i < script.Length; i++)
                    Assert.Equal(recorded[i], (await m.ExecuteAsync(1, script[i])).Response?.ToPdu());
            Assert.Equal(8, replay.Played);

            // Not in the recording: no reply, unless the profile answers.
            Assert.Equal(TransactionOutcome.Timeout, await Read(m, 1, 50));
            sim.Devices[1].Replay = ReplayScript.FromCapture(file, unmatched: ReplayUnmatched.Profile);
            Assert.Equal(TransactionOutcome.Success, await Read(m, 1, 50));

            var learned = ProfileLearner.FromRecords(monitor.Records, 1, "From capture");
            Assert.Contains((byte)16, learned.Link.SupportedFunctions!);
            Assert.Contains(learned.Points, p => p.Name == "HR_15");
        }
        finally
        {
            File.Delete(file);
        }
    }
}
