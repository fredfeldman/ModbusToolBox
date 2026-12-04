using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Monitoring;

public class ProxyTests
{
    private static readonly MasterOptions Options = new() { ResponseTimeout = TimeSpan.FromMilliseconds(600) };
    private static readonly SerialTiming Timing = SerialTiming.ForBaudRate(19200);
    private static readonly IPEndPoint Loopback = new(IPAddress.Loopback, 0);

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    private static List<MonitorRecord> Frames(BusMonitor m) => m.Records.Where(r => r.Kind == MonitorRecordKind.Frame).ToList();

    [Fact]
    public async Task Tcp_to_tcp_forwards_logs_and_injects_faults()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1).Data.Set(DataTable.HoldingRegisters, 4, 44);
        await using var device = sim.StartTcp(Loopback, FramingMode.Tcp);
        var monitor = new BusMonitor();
        var proxy = new ModbusProxy(monitor) { ResponseTimeout = TimeSpan.FromMilliseconds(300) };
        await using var listen = proxy.StartTcp(Loopback, ProxyTarget.Tcp("127.0.0.1", device.Port));
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", listen.Port), FramingMode.Tcp, Options);

        Assert.Equal(new ushort[] { 44 }, await master.ReadHoldingRegistersAsync(1, 4, 1));

        var exception = FaultRule.Parse("exception=6,times=1");
        proxy.Faults.Add(exception);
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 4, 1));
        Assert.Equal(ExceptionCode.ServerDeviceBusy, Assert.IsType<ExceptionResponse>(t.Response).Code);
        proxy.Faults.Clear();

        proxy.Faults.Add(FaultRule.Parse("drop,times=1"));
        t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 4, 1));
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        proxy.Faults.Clear();

        await master.WriteSingleRegisterAsync(1, 4, 45);
        Assert.Equal(45, sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 4));

        await WaitFor(() => Frames(monitor).Count >= 7);
        var frames = Frames(monitor);
        // read + reply, faulted request + proxy's exception, dropped request + device's reply, write + echo.
        Assert.Equal(4, frames.Count(f => f.IsRequest));
        var faulted = frames.Where(f => f.IsRequest).ElementAt(1);
        Assert.Contains(faulted.Issues, i => i.StartsWith("Fault injected"));
        Assert.Contains(frames, f => f.Link == "proxy (fault) → master" && f.IsException && f.PairedSequence == faulted.Sequence);
        var dropped = frames.Where(f => f.IsRequest).ElementAt(2);
        Assert.Contains(dropped.Issues, i => i.StartsWith("Fault injected") && i.Contains("drop"));
        Assert.All(frames.Where(f => f.IsResponse), f => Assert.NotNull(f.PairedSequence));
        Assert.All(frames, f => Assert.Equal(FrameFormat.Tcp, f.Format));
        Assert.Contains(monitor.Records, r => r.Kind == MonitorRecordKind.Event && r.Summary.StartsWith("Master connected"));
    }

    [Fact]
    public async Task Tcp_master_to_an_rtu_device()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(3);
        var (devSide, proxySide) = PipeTransport.CreatePair();
        await using var device = await sim.StartAsync(devSide, FramingMode.Rtu, Timing);
        var monitor = new BusMonitor();
        var proxy = new ModbusProxy(monitor);
        await using var listen = proxy.StartTcp(Loopback, new ProxyTarget(() => proxySide, FramingMode.Rtu, Timing));
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", listen.Port), FramingMode.Tcp, Options);

        await master.WriteMultipleRegistersAsync(3, 10, [7, 8, 9]);
        Assert.Equal(new ushort[] { 7, 8, 9 }, await master.ReadHoldingRegistersAsync(3, 10, 3));

        await WaitFor(() => Frames(monitor).Count >= 4);
        var frames = Frames(monitor);
        Assert.Equal([FrameFormat.Tcp, FrameFormat.Rtu, FrameFormat.Tcp, FrameFormat.Rtu], frames.Select(f => f.Format));
        Assert.Equal(frames[0].Sequence, frames[1].PairedSequence);
        Assert.StartsWith("Pipe", frames[1].Link);
        Assert.All(frames, f => Assert.Empty(f.Issues));
    }

    [Fact]
    public async Task Rtu_master_to_a_tcp_device()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1).Data.Set(DataTable.InputRegisters, 0, 1234);
        await using var device = sim.StartTcp(Loopback, FramingMode.Tcp);
        var (masterSide, proxySide) = PipeTransport.CreatePair();
        var monitor = new BusMonitor();
        var proxy = new ModbusProxy(monitor);
        await using var serial = await proxy.StartAsync(proxySide, FramingMode.Rtu, ProxyTarget.Tcp("127.0.0.1", device.Port), Timing);
        await using var master = new ModbusMaster(masterSide, FramingMode.Rtu, Options with { SerialTiming = Timing });

        Assert.Equal(new ushort[] { 1234 }, await master.ReadInputRegistersAsync(1, 0, 1));
        // A broadcast isn't answered on the serial side; the TCP device gets unit 0 as an ordinary request.
        await master.WriteSingleRegisterAsync(0, 2, 22);
        await WaitFor(() => sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 2) == 22 || Frames(monitor).Count >= 4);

        var frames = Frames(monitor);
        Assert.Equal(FrameFormat.Rtu, frames[0].Format);
        Assert.Equal(FrameFormat.Tcp, frames[1].Format);
        Assert.Equal(frames[0].Sequence, frames[1].PairedSequence);
    }

    [Fact]
    public async Task Unreachable_device_is_logged_and_the_master_times_out()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var deadPort = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();

        var monitor = new BusMonitor();
        var proxy = new ModbusProxy(monitor);
        await using var listen = proxy.StartTcp(Loopback, ProxyTarget.Tcp("127.0.0.1", deadPort));
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", listen.Port), FramingMode.Tcp, Options with { ResponseTimeout = TimeSpan.FromSeconds(3) });

        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.NotEqual(TransactionOutcome.Success, t.Outcome);
        await WaitFor(() => Frames(monitor).Any(f => f.Issues.Any(i => i.StartsWith("Not forwarded"))));
        Assert.Equal(1, monitor.Statistics.NoReply);
    }

    [Fact]
    public async Task Gateway_answers_0B_when_the_device_hangs_up_after_the_request()
    {
        // A device that takes the request and closes the connection without answering.
        var device = new TcpListener(IPAddress.Loopback, 0);
        device.Start();
        var hangUp = Task.Run(async () =>
        {
            using var c = await device.AcceptTcpClientAsync();
            var buffer = new byte[260];
            _ = await c.GetStream().ReadAsync(buffer);
        });
        try
        {
            var monitor = new BusMonitor();
            var proxy = new ModbusProxy(monitor);
            await using var gw = proxy.StartGateway(Loopback, [new GatewayRoute(1, 10, ProxyTarget.Tcp("127.0.0.1", ((IPEndPoint)device.LocalEndpoint).Port))]);
            await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", gw.Port), FramingMode.Tcp, Options with { ResponseTimeout = TimeSpan.FromSeconds(3) });

            var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
            Assert.Equal(ExceptionCode.GatewayTargetDeviceFailedToRespond, Assert.IsType<ExceptionResponse>(t.Response).Code);
            await WaitFor(() => Frames(monitor).Any(f => f.Issues.Any(i => i.StartsWith("Forwarded, but no reply"))));
        }
        finally
        {
            device.Stop();
            await hangUp;
        }
    }
}
