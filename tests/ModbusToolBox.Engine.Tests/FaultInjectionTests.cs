using System.Net.Sockets;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests;

/// <summary>Every fault type, seen from our own master (M3 exit criterion).</summary>
public sealed class FaultInjectionTests
{
    private static readonly ReadRegistersRequest Read = new(FunctionCode.ReadHoldingRegisters, 0, 2);
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(250) };

    private static async Task<SimulatorIntegrationTests.Rig> Start(Link link, FramingMode framing, string fault, MasterOptions? options = null)
    {
        var rig = await SimulatorIntegrationTests.Start(link, framing, options ?? Fast);
        rig.Sim.Faults.Add(FaultRule.Parse(fault));
        return rig;
    }

    [Theory]
    [InlineData(0x01)] [InlineData(0x02)] [InlineData(0x03)] [InlineData(0x04)] [InlineData(0x05)]
    [InlineData(0x06)] [InlineData(0x08)] [InlineData(0x0A)] [InlineData(0x0B)]
    public async Task Every_exception_code(byte code)
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, $"exception=0x{code:X2}");
        var t = await rig.Master.ExecuteAsync(1, new WriteSingleRegisterRequest(0, 5));
        Assert.Equal(TransactionOutcome.ExceptionResponse, t.Outcome);
        Assert.Equal((ExceptionCode)code, Assert.IsType<ExceptionResponse>(t.Response).Code);
        Assert.Equal(0, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 0)); // not executed
    }

    [Fact]
    public async Task Delay_beyond_the_timeout_then_recovery()
    {
        // The simulator serves one request at a time per link, like a real device: the retry is
        // answered once the delayed reply (with the old transaction ID) has gone out.
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "delay=400,times=1", Fast with { Retries = 1 });
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.Success, t.Outcome);
        Assert.Equal(2, t.Attempts);
    }

    [Fact]
    public async Task Delay_within_the_timeout_shows_in_round_trip()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "delay=100", Fast with { ResponseTimeout = TimeSpan.FromSeconds(1) });
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.True(t.IsSuccess);
        Assert.True(t.RoundTrip >= TimeSpan.FromMilliseconds(90), $"{t.RoundTrip}");
    }

    [Theory]
    [InlineData(Link.Tcp, FramingMode.Tcp)]
    [InlineData(Link.Serial, FramingMode.Rtu)]
    [InlineData(Link.Udp, FramingMode.Tcp)]
    public async Task Drop(Link link, FramingMode framing)
    {
        await using var rig = await Start(link, framing, "drop");
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(1, Read)).Outcome);
    }

    [Theory]
    [InlineData(FramingMode.Rtu, FramingErrorKind.CrcError)]
    [InlineData(FramingMode.Ascii, FramingErrorKind.LrcError)]
    public async Task Bad_checksum(FramingMode framing, FramingErrorKind expected)
    {
        await using var rig = await Start(Link.Serial, framing, "crc");
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        Assert.Contains(t.OtherEvents, e => e is FramingError err && err.Kind == expected);
    }

    [Fact]
    public async Task Wrong_unit_id()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Rtu, "wrong-unit");
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        Assert.Contains(t.OtherEvents, e => e is FrameReceived { Frame.UnitId: 2 });
    }

    [Fact]
    public async Task Wrong_byte_count()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "byte-count");
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.InvalidResponse, t.Outcome);
    }

    [Theory]
    [InlineData(Link.Tcp, FramingMode.Tcp)]
    [InlineData(Link.Serial, FramingMode.Rtu)]
    [InlineData(Link.Serial, FramingMode.Ascii)]
    public async Task Truncated_frame(Link link, FramingMode framing)
    {
        await using var rig = await Start(link, framing, "truncate=2");
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(1, Read)).Outcome);
    }

    [Fact]
    public async Task Wrong_mbap_length()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "mbap-length");
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(1, Read)).Outcome);
    }

    [Fact]
    public async Task Wrong_transaction_id()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "tid");
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        Assert.Contains(t.OtherEvents, e => e is FrameReceived { Frame.TransactionId: 2 });
    }

    [Fact]
    public async Task Close_connection_then_reconnect()
    {
        await using var rig = await Start(Link.Tcp, FramingMode.Tcp, "close,times=1");
        Assert.Equal(TransactionOutcome.TransportError, (await rig.Master.ExecuteAsync(1, Read)).Outcome);
        Assert.Equal(TransactionOutcome.Success, (await rig.Master.ExecuteAsync(1, Read)).Outcome);
    }

    [Fact]
    public async Task Reply_twice()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Rtu, "twice");
        var pipe = (PipeTransport)rig.Master.Transport;
        await pipe.OpenAsync();
        await pipe.SendAsync(RtuAdu.Encode(1, Read.ToPdu()));
        var frames = await CollectFrames(pipe, TimeSpan.FromMilliseconds(200));
        Assert.Equal(2, frames.Count);
        Assert.Equal(frames[0].Raw, frames[1].Raw);
    }

    [Fact]
    public async Task Inter_character_gap_splits_the_frame()
    {
        await using var rig = await Start(Link.Serial, FramingMode.Rtu, "gap=30");
        var pipe = (PipeTransport)rig.Master.Transport;
        await pipe.OpenAsync();
        await pipe.SendAsync(RtuAdu.Encode(1, Read.ToPdu()));
        var first = await pipe.ReceiveAsync(new CancellationTokenSource(1000).Token);
        var second = await pipe.ReceiveAsync(new CancellationTokenSource(1000).Token);
        Assert.Equal(RtuAdu.Encode(1, [0x03, 0x04, 0, 0, 0, 0]), first.Data.Concat(second.Data).ToArray());
        Assert.True(second.TimestampUs - first.TimestampUs >= 20_000);

        // A master with [MB-SL] timing sees silence over t3.5 inside the frame and discards it.
        var t = await rig.Master.ExecuteAsync(1, Read);
        Assert.Equal(TransactionOutcome.Timeout, t.Outcome);
        Assert.NotEmpty(t.OtherEvents.OfType<FramingError>());
    }

    [Fact]
    public async Task Rules_fire_by_count_function_address_unit_and_limit()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast, 1, 2);
        var faults = rig.Sim.Faults;

        var every3 = FaultRule.Parse("exception=6,every=3");
        faults.Add(every3);
        var outcomes = new List<TransactionOutcome>();
        for (var i = 0; i < 6; i++) outcomes.Add((await rig.Master.ExecuteAsync(1, Read)).Outcome);
        Assert.Equal([TransactionOutcome.Success, TransactionOutcome.Success, TransactionOutcome.ExceptionResponse,
                      TransactionOutcome.Success, TransactionOutcome.Success, TransactionOutcome.ExceptionResponse], outcomes);
        Assert.Equal(2, faults.FiredCount(every3));
        faults.Clear();

        faults.Add(FaultRule.Parse("exception=4,fc=16"));
        Assert.True((await rig.Master.ExecuteAsync(1, Read)).IsSuccess);
        Assert.Equal(TransactionOutcome.ExceptionResponse, (await rig.Master.ExecuteAsync(1, new WriteMultipleRegistersRequest(0, [1]))).Outcome);
        faults.Clear();

        faults.Add(FaultRule.Parse("exception=2,address=100-109"));
        Assert.True((await rig.Master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 90, 10))).IsSuccess);
        Assert.False((await rig.Master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 95, 10))).IsSuccess);
        Assert.False((await rig.Master.ExecuteAsync(1, new WriteSingleRegisterRequest(109, 1))).IsSuccess);
        Assert.True((await rig.Master.ExecuteAsync(1, new WriteSingleRegisterRequest(110, 1))).IsSuccess);
        faults.Clear();

        faults.Add(FaultRule.Parse("drop,unit=2,times=2"));
        Assert.True((await rig.Master.ExecuteAsync(1, Read)).IsSuccess);
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(2, Read)).Outcome);
        Assert.Equal(TransactionOutcome.Timeout, (await rig.Master.ExecuteAsync(2, Read)).Outcome);
        Assert.True((await rig.Master.ExecuteAsync(2, Read)).IsSuccess);
        faults.Clear();

        faults.Add(FaultRule.Parse("drop,percent=0"));
        for (var i = 0; i < 5; i++) Assert.True((await rig.Master.ExecuteAsync(1, Read)).IsSuccess);
    }

    [Theory]
    [InlineData("exception=6,every=3", FaultKind.Exception, 6)]
    [InlineData("delay=500,fc=0x03", FaultKind.Delay, 500)]
    [InlineData("truncate", FaultKind.Truncate, 1)]
    [InlineData("gap", FaultKind.InterCharacterGap, 20)]
    [InlineData("LRC", FaultKind.BadChecksum, 0)]
    [InlineData("close,times=1", FaultKind.CloseConnection, 0)]
    public void Parse_fault(string text, FaultKind kind, int parameter)
    {
        var rule = FaultRule.Parse(text);
        Assert.Equal(kind, rule.Kind);
        Assert.Equal(parameter, rule.Parameter);
        Assert.Equal(rule, FaultRule.Parse(rule.ToString()));
    }

    [Fact]
    public void Parse_fault_options()
    {
        var rule = FaultRule.Parse("drop, unit=3, address=10-20, percent=25, times=4, every=2");
        Assert.Equal((byte)3, rule.UnitId);
        Assert.Equal((ushort)10, rule.AddressFrom);
        Assert.Equal((ushort)20, rule.AddressTo);
        Assert.Equal(0.25, rule.Probability);
        Assert.Equal(4, rule.MaxTimes);
        Assert.Equal(2, rule.Every);
    }

    [Theory]
    [InlineData("")]
    [InlineData("explode")]
    [InlineData("exception")]
    [InlineData("exception=0")]
    [InlineData("drop=5")]
    [InlineData("drop,every=0")]
    [InlineData("drop,percent=150")]
    [InlineData("drop,address=20-10")]
    [InlineData("drop,colour=red")]
    public void Parse_fault_rejects(string text) => Assert.Throws<FormatException>(() => FaultRule.Parse(text));

    private static async Task<List<ModbusFrame>> CollectFrames(IModbusTransport link, TimeSpan window)
    {
        var parser = new RtuStreamParser(expect: FrameDirection.Response);
        var frames = new List<ModbusFrame>();
        using var cts = new CancellationTokenSource(window);
        try
        {
            while (true)
            {
                var chunk = await link.ReceiveAsync(cts.Token);
                frames.AddRange(parser.Feed(chunk.Data, chunk.TimestampUs).OfType<FrameReceived>().Select(f => f.Frame));
            }
        }
        catch (OperationCanceledException) { }
        return frames;
    }
}
