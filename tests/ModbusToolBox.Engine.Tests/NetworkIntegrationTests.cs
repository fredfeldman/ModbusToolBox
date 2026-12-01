using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests;

/// <summary>Master against a real loopback socket for each framing the CLI offers.</summary>
public class NetworkIntegrationTests
{
    private static readonly MasterOptions Options = new() { ResponseTimeout = TimeSpan.FromMilliseconds(500) };

    [Theory]
    [InlineData(FramingMode.Tcp)]
    [InlineData(FramingMode.Rtu)]   // RTU over TCP
    [InlineData(FramingMode.Ascii)] // ASCII over TCP
    public async Task Read_and_write_over_tcp(FramingMode framing)
    {
        await using var slave = new TestSlave(framing);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", slave.Port), framing, Options);

        Assert.Equal(new ushort[] { 0, 10, 20 }, await master.ReadHoldingRegistersAsync(1, 0, 3));
        await master.WriteMultipleRegistersAsync(1, 5, [111, 222]);
        Assert.Equal(new ushort[] { 111, 222 }, await master.ReadHoldingRegistersAsync(1, 5, 2));
        await master.WriteSingleCoilAsync(1, 3, true);
        var coils = await master.ReadCoilsAsync(1, 0, 4);
        Assert.Equal(new[] { false, false, false, true }, coils);
    }

    [Fact]
    public async Task Read_over_udp()
    {
        await using var slave = new TestSlave(FramingMode.Tcp, udp: true);
        await using var master = new ModbusMaster(new UdpTransport("127.0.0.1", slave.Port), FramingMode.Tcp, Options);
        Assert.Equal(new ushort[] { 30, 40 }, await master.ReadHoldingRegistersAsync(1, 3, 2));
    }

    [Fact]
    public async Task Exception_from_device()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", slave.Port), FramingMode.Tcp, Options);
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 99, 5));
        Assert.Equal(ExceptionCode.IllegalDataAddress, Assert.IsType<ExceptionResponse>(t.Response).Code);
    }

    [Fact]
    public async Task Remote_close_then_reconnect()
    {
        await using var slave = new TestSlave(FramingMode.Tcp) { CloseAfterNextRequest = true };
        var transport = new TcpTransport("127.0.0.1", slave.Port);
        await using var master = new ModbusMaster(transport, FramingMode.Tcp, Options);
        var read = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1);

        Assert.Equal(TransactionOutcome.Success, (await master.ExecuteAsync(1, read)).Outcome);

        // The slave hangs up after answering; once the transport notices, the next request reconnects.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (transport.IsOpen && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.False(transport.IsOpen);
        Assert.Equal(TransactionOutcome.Success, (await master.ExecuteAsync(1, read)).Outcome);
    }

    [Fact]
    public async Task Connection_refused_is_transport_error()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", port), FramingMode.Tcp, Options);
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.Equal(TransactionOutcome.TransportError, t.Outcome);
    }
}
