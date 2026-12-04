using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests;

public enum Link { Tcp, Udp, Serial }

/// <summary>Our master against our simulator, on every link and framing (M3 exit criterion).</summary>
public sealed class SimulatorIntegrationTests
{
    private static readonly MasterOptions Options = new() { ResponseTimeout = TimeSpan.FromMilliseconds(400) };
    private static readonly SerialTiming Timing = SerialTiming.ForBaudRate(19200);

    internal sealed class Rig(ModbusSimulator sim, SimulatorEndpoint endpoint, ModbusMaster master) : IAsyncDisposable
    {
        public ModbusSimulator Sim { get; } = sim;
        public SimulatorEndpoint Endpoint { get; } = endpoint;
        public ModbusMaster Master { get; } = master;

        public async ValueTask DisposeAsync()
        {
            await Master.DisposeAsync();
            await Endpoint.DisposeAsync();
        }
    }

    internal static async Task<Rig> Start(Link link, FramingMode framing, MasterOptions? options = null, params byte[] units)
    {
        var sim = new ModbusSimulator();
        foreach (var u in units.Length == 0 ? [1] : units) sim.AddDevice(u);
        options ??= Options;
        var loopback = new IPEndPoint(IPAddress.Loopback, 0);
        switch (link)
        {
            case Link.Tcp:
            {
                var ep = sim.StartTcp(loopback, framing);
                return new Rig(sim, ep, new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), framing, options));
            }
            case Link.Udp:
            {
                var ep = sim.StartUdp(loopback, framing);
                return new Rig(sim, ep, new ModbusMaster(new UdpTransport("127.0.0.1", ep.Port), framing, options));
            }
            default:
            {
                var (a, b) = PipeTransport.CreatePair();
                var ep = await sim.StartAsync(b, framing, Timing);
                return new Rig(sim, ep, new ModbusMaster(a, framing, options with { SerialTiming = Timing }));
            }
        }
    }

    private static ModbusRequest[] EveryFunction() =>
    [
        new ReadBitsRequest(FunctionCode.ReadCoils, 0, 10),
        new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, 0, 10),
        new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 125),
        new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 65500, 36),
        WriteSingleCoilRequest.Create(5, true),
        new WriteSingleRegisterRequest(1, 0x1234),
        new ReadExceptionStatusRequest(),
        new DiagnosticsRequest(DiagnosticSubFunction.ReturnQueryData, 0xA537),
        new DiagnosticsRequest(DiagnosticSubFunction.ReturnBusMessageCount),
        new GetCommEventCounterRequest(),
        new GetCommEventLogRequest(),
        new WriteMultipleCoilsRequest(20, [true, false, true, true, false, false, true, true, true, false]),
        new WriteMultipleRegistersRequest(10, [1, 2, 3]),
        new ReportServerIdRequest(),
        new ReadFileRecordRequest([new FileRecordReference(4, 1, 2)]),
        new WriteFileRecordRequest([new FileRecordData(4, 7, [0x06AF, 0x04BE, 0x100D])]),
        new MaskWriteRegisterRequest(4, 0xF2, 0x25),
        new ReadWriteMultipleRegistersRequest(3, 6, 14, [0xFF, 0xFF, 0xFF]),
        new ReadFifoQueueRequest(0x04DE),
        new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Regular),
    ];

    [Theory]
    [InlineData(Link.Tcp, FramingMode.Tcp)]
    [InlineData(Link.Tcp, FramingMode.Rtu)]
    [InlineData(Link.Tcp, FramingMode.Ascii)]
    [InlineData(Link.Udp, FramingMode.Tcp)]
    [InlineData(Link.Udp, FramingMode.Rtu)]
    [InlineData(Link.Serial, FramingMode.Rtu)]
    [InlineData(Link.Serial, FramingMode.Ascii)]
    public async Task Every_function_code_on_every_link(Link link, FramingMode framing)
    {
        await using var rig = await Start(link, framing);
        foreach (var request in EveryFunction())
        {
            var t = await rig.Master.ExecuteAsync(1, request);
            Assert.True(t.Outcome == TransactionOutcome.Success, $"{request.Function}: {t.Outcome} {t.Error} {(t.Response as ExceptionResponse)?.Code}");
        }
        var device = rig.Sim.Devices[1];
        Assert.Equal(0x1234, device.Data.Get(DataTable.HoldingRegisters, 1));
        Assert.Equal(0x05, device.Data.Get(DataTable.HoldingRegisters, 4)); // (0 AND F2) OR (25 AND NOT F2)
        Assert.Equal(new ushort[] { 1, 2, 3 }, await rig.Master.ReadHoldingRegistersAsync(1, 10, 3));
    }

    [Fact]
    public async Task Several_units_behind_one_tcp_server()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, null, 1, 2, 17);
        await rig.Master.WriteSingleRegisterAsync(2, 0, 222);
        await rig.Master.WriteSingleRegisterAsync(17, 0, 1717);
        Assert.Equal(new ushort[] { 0 }, await rig.Master.ReadHoldingRegistersAsync(1, 0, 1));
        Assert.Equal(new ushort[] { 222 }, await rig.Master.ReadHoldingRegistersAsync(2, 0, 1));
        Assert.Equal(new ushort[] { 1717 }, await rig.Master.ReadHoldingRegistersAsync(17, 0, 1));

        var read = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1);
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(9, read)).Outcome);
        rig.Sim.UnknownUnit = UnknownUnitPolicy.GatewayTargetFailedToRespond;
        var t = await rig.Master.ExecuteAsync(9, read);
        Assert.Equal(ExceptionCode.GatewayTargetDeviceFailedToRespond, Assert.IsType<ExceptionResponse>(t.Response).Code);
    }

    [Fact]
    public async Task Unit_0xFF_reaches_a_single_tcp_device()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, null, 5);
        await rig.Master.WriteSingleRegisterAsync(0xFF, 3, 33);
        Assert.Equal(33, rig.Sim.Devices[5].Data.Get(DataTable.HoldingRegisters, 3));
    }

    [Fact]
    public async Task Several_tcp_masters_at_once()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp);
        await using var second = new ModbusMaster(new TcpTransport("127.0.0.1", rig.Endpoint.Port), FramingMode.Tcp, Options);
        await Task.WhenAll(
            Task.Run(async () => { for (ushort i = 0; i < 20; i++) await rig.Master.WriteSingleRegisterAsync(1, i, i); }),
            Task.Run(async () => { for (ushort i = 100; i < 120; i++) await second.WriteSingleRegisterAsync(1, i, i); }));
        Assert.Equal(19, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 19));
        Assert.Equal(119, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 119));
    }

    [Fact]
    public async Task Serial_multidrop_broadcast_and_other_addresses()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Rtu, null, 1, 2);
        var t = await rig.Master.ExecuteAsync(0, new WriteSingleRegisterRequest(7, 77));
        Assert.Equal(TransactionOutcome.NoResponseExpected, t.Outcome);
        await Task.Delay(50);
        Assert.Equal(77, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 7));
        Assert.Equal(77, rig.Sim.Devices[2].Data.Get(DataTable.HoldingRegisters, 7));

        // A request for unit 9 isn't answered, but both devices count it as a bus message.
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(9, new ReadExceptionStatusRequest())).Outcome);
        var count = await rig.Master.ExecuteAsync(2, new DiagnosticsRequest(DiagnosticSubFunction.ReturnBusMessageCount));
        Assert.Equal((ushort)3, Assert.IsType<DiagnosticsResponse>(count.Response).DataValue);
        var served = await rig.Master.ExecuteAsync(2, new DiagnosticsRequest(DiagnosticSubFunction.ReturnServerMessageCount));
        Assert.Equal((ushort)3, Assert.IsType<DiagnosticsResponse>(served.Response).DataValue); // broadcast + 2 diagnostics
    }

    [Fact]
    public async Task Crc_errors_on_the_line_are_counted()
    {
        var (a, b) = PipeTransport.CreatePair();
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = await sim.StartAsync(b, FramingMode.Rtu, Timing);
        await using var master = new ModbusMaster(a, FramingMode.Rtu, Options with { SerialTiming = Timing });
        await a.OpenAsync();

        var bad = RtuAdu.Encode(1, new ReadExceptionStatusRequest().ToPdu());
        bad[^1] ^= 0x55;
        await a.SendAsync(bad);
        await Task.Delay(100);

        var t = await master.ExecuteAsync(1, new DiagnosticsRequest(DiagnosticSubFunction.ReturnBusCommunicationErrorCount));
        Assert.Equal((ushort)1, Assert.IsType<DiagnosticsResponse>(t.Response).DataValue);
    }

    [Fact]
    public async Task Listen_only_over_the_wire()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Rtu);
        var force = await rig.Master.ExecuteAsync(1, new DiagnosticsRequest(DiagnosticSubFunction.ForceListenOnlyMode));
        Assert.Equal(TransactionOutcome.NoResponseExpected, force.Outcome);
        await Task.Delay(50);
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(1, new ReadExceptionStatusRequest())).Outcome);
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(1, new DiagnosticsRequest(DiagnosticSubFunction.RestartCommunicationsOption))).Outcome);
        Assert.Equal(TransactionOutcome.Success, (await rig.Master.ExecuteAsync(1, new ReadExceptionStatusRequest())).Outcome);
    }

    [Fact]
    public async Task Ascii_delimiter_change_is_honoured()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Ascii);
        var t = await rig.Master.ExecuteAsync(1, new DiagnosticsRequest(DiagnosticSubFunction.ChangeAsciiInputDelimiter, 0x2100));
        Assert.True(t.IsSuccess);
        Assert.Equal((byte)'!', rig.Sim.Devices[1].AsciiDelimiter);

        // A request ending in CR '!' is now a complete frame for the device.
        var frame = AsciiAdu.Encode(1, new ReadExceptionStatusRequest().ToPdu(), (byte)'!');
        var master = (PipeTransport)rig.Master.Transport;
        master.DiscardInput();
        await master.SendAsync(frame);
        var reply = await master.ReceiveAsync(new CancellationTokenSource(1000).Token);
        Assert.Equal((byte)':', reply.Data[0]);
    }

    [Fact]
    public async Task Activity_is_reported()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp);
        var seen = new List<SimulatorActivity>();
        rig.Sim.Activity += a => { lock (seen) seen.Add(a); };
        await rig.Master.ReadHoldingRegistersAsync(1, 0, 2);
        await Task.Delay(50);
        lock (seen)
        {
            var request = Assert.Single(seen, a => a.Kind == ActivityKind.Request);
            Assert.IsType<ReadRegistersRequest>(request.Request);
            Assert.NotNull(request.ResponseAdu);
        }
    }

    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Udp)]
    public async Task A_throwing_activity_listener_doesnt_stop_replies(Link link)
    {
        await using var rig = await Start(link, FramingMode.Tcp);
        rig.Sim.Activity += _ => throw new InvalidOperationException("broken log");
        rig.Sim.Devices[1].Data.WriteRegisters(DataTable.HoldingRegisters, 0, [42]);
        Assert.Equal(new ushort[] { 42 }, await rig.Master.ReadHoldingRegistersAsync(1, 0, 1));
        Assert.Equal(new ushort[] { 42 }, await rig.Master.ReadHoldingRegistersAsync(1, 0, 1));
    }

    [Fact]
    public async Task A_serial_endpoint_that_loses_its_port_says_why()
    {
        var (a, b) = PipeTransport.CreatePair();
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        var ep = await sim.StartAsync(b, FramingMode.Rtu, Timing);
        await a.OpenAsync();

        await b.CloseAsync(); // the adapter is unplugged
        await ep.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(ep.StopRequested);
        Assert.Contains("closed", ep.StopReason);
        await ep.StopAsync();

        // Stopped on purpose: no reason to report.
        var (_, d) = PipeTransport.CreatePair();
        var stopped = await sim.StartAsync(d, FramingMode.Rtu, Timing);
        await stopped.StopAsync();
        Assert.True(stopped.StopRequested);
        Assert.Null(stopped.StopReason);
    }

    [Fact]
    public async Task Disposing_the_master_during_a_transaction_ends_it_with_a_transport_error()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, Options with { ResponseTimeout = TimeSpan.FromSeconds(2), Retries = 2 });
        await rig.Master.ReadHoldingRegistersAsync(1, 0, 1); // connected
        rig.Sim.Faults.Add(FaultRule.Parse("delay=1000"));

        var write = rig.Master.ExecuteAsync(1, new WriteSingleRegisterRequest(0, 5));
        await Task.Delay(100);
        await rig.Master.DisposeAsync(); // Disconnect pressed while the write waits for its reply

        var t = await write.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TransactionOutcome.TransportError, t.Outcome);
        // Retries and later requests don't open the link again.
        var later = await rig.Master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.Equal(TransactionOutcome.TransportError, later.Outcome);
        Assert.False(rig.Master.Transport.IsOpen);
    }
}
