using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests;

public class MasterTests
{
    private static readonly ReadRegistersRequest Read3 = new(FunctionCode.ReadHoldingRegisters, 0x6B, 3);
    private static readonly byte[] GoodReplyPdu = Convert.FromHexString("0306022B00000064");
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(80), BroadcastTurnaround = TimeSpan.FromMilliseconds(10) };

    private static ModbusMaster Rtu(Func<byte[], int, IEnumerable<byte[]>> responder, MasterOptions? options = null) =>
        new(new FakeTransport(responder), FramingMode.Rtu, options ?? Fast);

    [Fact]
    public async Task Rtu_read_with_reply_arriving_byte_by_byte()
    {
        await using var master = Rtu((_, _) => FakeTransport.Bytewise(RtuAdu.Encode(1, GoodReplyPdu)));
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Success, t.Outcome);
        Assert.Equal(new ushort[] { 555, 0, 100 }, Assert.IsType<ReadRegistersResponse>(t.Response).Values);
        Assert.Equal(Convert.ToHexString(RtuAdu.Encode(1, Read3.ToPdu())), Convert.ToHexString(t.RequestAdu));
        Assert.NotNull(t.RoundTrip);
        Assert.Empty(t.OtherEvents);
    }

    [Fact]
    public async Task Ignores_other_units_and_noise()
    {
        await using var master = Rtu((_, _) =>
        [
            [0x00, 0xFF],                                  // line noise
            RtuAdu.Encode(2, GoodReplyPdu),                // another slave
            RtuAdu.Encode(1, GoodReplyPdu),
        ]);
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Success, t.Outcome);
        Assert.Contains(t.OtherEvents, e => e is FrameReceived { Frame.UnitId: 2 });
        Assert.Contains(t.OtherEvents, e => e is FramingError);
    }

    [Fact]
    public async Task Timeout_retries_then_gives_up()
    {
        var transport = new FakeTransport((_, _) => []);
        await using var master = new ModbusMaster(transport, FramingMode.Rtu, Fast with { Retries = 2 });
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        Assert.Equal(3, t.Attempts);
        Assert.Equal(3, transport.Sent.Count);
    }

    [Fact]
    public async Task Crc_error_then_success_on_retry()
    {
        await using var master = Rtu((_, n) =>
        {
            var reply = RtuAdu.Encode(1, GoodReplyPdu);
            if (n == 1) reply[^1] ^= 0xFF;
            return [reply];
        }, Fast with { Retries = 1 });
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Success, t.Outcome);
        Assert.Equal(2, t.Attempts);
        Assert.Contains(t.OtherEvents, e => e is FramingError { Kind: FramingErrorKind.CrcError });
    }

    [Fact]
    public async Task Exception_response_and_convenience_method_throws()
    {
        await using var master = Rtu((_, _) => [RtuAdu.Encode(1, [0x83, 0x02])]);
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.ExceptionResponse, t.Outcome);
        Assert.Equal(1, t.Attempts);

        var ex = await Assert.ThrowsAsync<ModbusTransactionException>(() => master.ReadHoldingRegistersAsync(1, 0x6B, 3));
        Assert.Contains("IllegalDataAddress", ex.Message);
    }

    [Fact]
    public async Task Byte_count_mismatch_is_invalid_response()
    {
        await using var master = Rtu((_, _) => [RtuAdu.Encode(1, Convert.FromHexString("030400010002"))]);
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.InvalidResponse, t.Outcome);
        Assert.NotNull(t.ResponseAdu);
    }

    [Fact]
    public async Task Serial_broadcast_expects_no_reply()
    {
        var transport = new FakeTransport((_, _) => []);
        await using var master = new ModbusMaster(transport, FramingMode.Rtu, Fast);
        var t = await master.ExecuteAsync(0, new WriteSingleRegisterRequest(1, 3));
        Assert.Equal(TransactionOutcome.NoResponseExpected, t.Outcome);
        Assert.Single(transport.Sent);
    }

    [Fact]
    public async Task Tcp_ignores_stale_transaction_id()
    {
        await using var master = new ModbusMaster(new FakeTransport((adu, _) =>
        {
            var tid = (ushort)((adu[0] << 8) | adu[1]);
            return [TcpAdu.Encode((ushort)(tid - 1), 1, GoodReplyPdu), TcpAdu.Encode(tid, 1, GoodReplyPdu)];
        }), FramingMode.Tcp, Fast);
        var t = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Success, t.Outcome);
        Assert.Single(t.OtherEvents.OfType<FrameReceived>());
        Assert.Equal((ushort)1, t.TransactionId);
    }

    [Fact]
    public async Task Ascii_round_trip()
    {
        await using var master = new ModbusMaster(new FakeTransport((_, _) => FakeTransport.Bytewise(AsciiAdu.Encode(1, GoodReplyPdu))), FramingMode.Ascii, Fast);
        Assert.Equal(new ushort[] { 555, 0, 100 }, await master.ReadHoldingRegistersAsync(1, 0x6B, 3));
    }

    [Fact]
    public async Task Link_drop_is_transport_error_and_next_call_reopens()
    {
        var transport = new FakeTransport((_, _) => [RtuAdu.Encode(1, GoodReplyPdu)]) { CloseOnNextSend = true };
        await using var master = new ModbusMaster(transport, FramingMode.Rtu, Fast);
        var first = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.TransportError, first.Outcome);
        Assert.False(transport.IsOpen);

        var second = await master.ExecuteAsync(1, Read3);
        Assert.Equal(TransactionOutcome.Success, second.Outcome);
    }
}
