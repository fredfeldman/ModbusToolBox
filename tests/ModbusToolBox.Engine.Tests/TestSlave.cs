using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests;

/// <summary>
/// Minimal slave for tests: 100 holding registers (initially address × 10) and 100 coils,
/// served over loopback TCP or UDP with MBAP, RTU or ASCII framing.
/// </summary>
internal sealed class TestSlave : IAsyncDisposable
{
    public const int Size = 100;
    private readonly FramingMode _framing;
    private readonly byte _unit;
    private readonly CancellationTokenSource _cts = new();
    private readonly TcpListener? _listener;
    private readonly UdpClient? _udp;
    private readonly Task _loop;
    private readonly List<TcpClient> _clients = [];

    public ushort[] Holding { get; } = Enumerable.Range(0, Size).Select(i => (ushort)(i * 10)).ToArray();
    public bool[] Coils { get; } = new bool[Size];
    public bool Silent { get; set; }
    public bool CloseAfterNextRequest { get; set; }
    public int Requests;
    public int Port { get; }

    public TestSlave(FramingMode framing, byte unit = 1, bool udp = false)
    {
        _framing = framing;
        _unit = unit;
        if (udp)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _loop = UdpLoopAsync();
        }
        else
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptLoopAsync();
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener!.AcceptTcpClientAsync(_cts.Token);
                lock (_clients) _clients.Add(client);
                _ = ServeAsync(client);
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var parser = NewParser();
        var buffer = new byte[1024];
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, _cts.Token);
                if (n == 0) return;
                foreach (var frame in parser.Feed(buffer.AsSpan(0, n), 0).OfType<FrameReceived>().Select(e => e.Frame))
                {
                    if (Reply(frame) is { } reply) await stream.WriteAsync(reply, _cts.Token);
                    if (CloseAfterNextRequest)
                    {
                        CloseAfterNextRequest = false;
                        client.Close();
                        return;
                    }
                }
            }
        }
        catch (Exception) { /* client gone or shutting down */ }
    }

    private async Task UdpLoopAsync()
    {
        try
        {
            while (true)
            {
                var dgram = await _udp!.ReceiveAsync(_cts.Token);
                var parser = NewParser();
                var events = new List<FramingEvent>(parser.Feed(dgram.Buffer, 0));
                events.AddRange(parser.Flush(0));
                foreach (var frame in events.OfType<FrameReceived>().Select(e => e.Frame))
                    if (Reply(frame) is { } reply)
                        await _udp.SendAsync(reply, dgram.RemoteEndPoint, _cts.Token);
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
    }

    private IFrameParser NewParser() => _framing switch
    {
        FramingMode.Rtu => new RtuStreamParser(expect: FrameDirection.Request),
        FramingMode.Ascii => new AsciiStreamParser(FrameDirection.Request),
        _ => new MbapStreamParser(FrameDirection.Request),
    };

    private byte[]? Reply(ModbusFrame frame)
    {
        Interlocked.Increment(ref Requests);
        if (Silent) return null;
        if (_framing != FramingMode.Tcp && frame.UnitId != _unit) return null;
        var pdu = Handle(frame.Pdu);
        return _framing switch
        {
            FramingMode.Rtu => RtuAdu.Encode(frame.UnitId, pdu),
            FramingMode.Ascii => AsciiAdu.Encode(frame.UnitId, pdu),
            _ => TcpAdu.Encode(frame.TransactionId!.Value, frame.UnitId, pdu),
        };
    }

    private byte[] Handle(byte[] pdu)
    {
        ModbusRequest request;
        try
        {
            request = ModbusPdu.DecodeRequest(pdu);
        }
        catch (ModbusFormatException ex)
        {
            return new ExceptionResponse((FunctionCode)(pdu[0] & 0x7F), ex.SuggestedException).ToPdu();
        }
        if (request.Validate() is { } invalid)
            return new ExceptionResponse(request.Function, invalid.Code).ToPdu();

        ModbusResponse response;
        lock (Holding)
        {
            response = request switch
            {
                ReadRegistersRequest r when r.StartAddress + r.Quantity <= Size =>
                    new ReadRegistersResponse(r.Function, Holding[r.StartAddress..(r.StartAddress + r.Quantity)]),
                ReadBitsRequest r when r.StartAddress + r.Quantity <= Size =>
                    new ReadBitsResponse(r.Function, Coils[r.StartAddress..(r.StartAddress + r.Quantity)]),
                WriteSingleRegisterRequest w when w.Address < Size =>
                    Do(() => Holding[w.Address] = w.Value, new WriteSingleRegisterResponse(w.Address, w.Value)),
                WriteMultipleRegistersRequest w when w.StartAddress + w.Values.Length <= Size =>
                    Do(() => w.Values.CopyTo(Holding, w.StartAddress), new WriteMultipleRegistersResponse(w.StartAddress, (ushort)w.Values.Length)),
                WriteSingleCoilRequest w when w.Address < Size =>
                    Do(() => Coils[w.Address] = w.Value, new WriteSingleCoilResponse(w.Address, w.RawValue)),
                WriteMultipleCoilsRequest w when w.StartAddress + w.Values.Length <= Size =>
                    Do(() => w.Values.CopyTo(Coils, w.StartAddress), new WriteMultipleCoilsResponse(w.StartAddress, (ushort)w.Values.Length)),
                ReadRegistersRequest or ReadBitsRequest or WriteSingleRegisterRequest or WriteMultipleRegistersRequest
                    or WriteSingleCoilRequest or WriteMultipleCoilsRequest =>
                    new ExceptionResponse(request.Function, ExceptionCode.IllegalDataAddress),
                _ => new ExceptionResponse(request.Function, ExceptionCode.IllegalFunction),
            };
        }
        return response.ToPdu();
    }

    private static ModbusResponse Do(Action action, ModbusResponse response)
    {
        action();
        return response;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        _udp?.Dispose();
        lock (_clients) foreach (var c in _clients) c.Dispose();
        try { await _loop; } catch (Exception) { }
        _cts.Dispose();
    }
}
