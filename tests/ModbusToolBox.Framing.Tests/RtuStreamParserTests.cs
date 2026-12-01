using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing.Tests;

public class RtuStreamParserTests
{
    private static readonly byte[] Request = RtuAdu.Encode(1, Hex.Bytes("03 006B 0003"));
    private static readonly byte[] Response = RtuAdu.Encode(1, Hex.Bytes("03 06 022B 0000 0064"));
    private static readonly SerialTiming Timing9600 = SerialTiming.ForBaudRate(9600);

    [Fact]
    public void Splits_request_and_response_fed_byte_by_byte()
    {
        var events = new RtuStreamParser().FeedBytewise([.. Request, .. Response]);
        Assert.Empty(events.Errors());
        var frames = events.Frames();
        Assert.Equal(2, frames.Count);
        Assert.Equal(FrameDirection.Request, frames[0].Direction);
        Assert.Equal(FrameDirection.Response, frames[1].Direction);
        Assert.Equal(Hex.Of(Request), Hex.Of(frames[0].Raw));
        Assert.Equal("03 06 022B 0000 0064".Replace(" ", ""), Hex.Of(frames[1].Pdu));
    }

    [Fact]
    public void Splits_frames_merged_in_one_chunk()
    {
        var frames = new RtuStreamParser().FeedAll([.. Request, .. Response, .. Request]).Frames();
        Assert.Equal(3, frames.Count);
    }

    [Fact]
    public void Skips_leading_noise()
    {
        var events = new RtuStreamParser().FeedAll([0xFF, 0xFF, 0x00, .. Request]);
        var error = Assert.Single(events.Errors());
        Assert.Equal(FramingErrorKind.Noise, error.Kind);
        Assert.Equal("FFFF00", Hex.Of(error.Bytes));
        Assert.Single(events.Frames());
    }

    [Fact]
    public void Reports_crc_error_and_recovers()
    {
        var bad = (byte[])Request.Clone();
        bad[^1] ^= 0x5A;
        var events = new RtuStreamParser().FeedAll([.. bad, .. Response]);
        var error = Assert.Single(events.Errors());
        Assert.Equal(FramingErrorKind.CrcError, error.Kind);
        Assert.Equal(Hex.Of(bad), Hex.Of(error.Bytes));
        var frame = Assert.Single(events.Frames());
        Assert.Equal(Hex.Of(Response), Hex.Of(frame.Raw));
    }

    [Fact]
    public void Unknown_length_found_by_crc()
    {
        // FC 08 sub-function 0 (Return Query Data) has no fixed length.
        var echo = RtuAdu.Encode(7, Hex.Bytes("08 0000 A537 1234"));
        var frames = new RtuStreamParser().FeedBytewise([.. echo, .. Request]).Frames();
        Assert.Equal(2, frames.Count);
        Assert.Equal(Hex.Of(echo), Hex.Of(frames[0].Raw));
        Assert.Equal(7, frames[0].UnitId);
    }

    [Fact]
    public void Exception_and_broadcast_frames()
    {
        var exception = RtuAdu.Encode(1, Hex.Bytes("83 02"));
        var broadcast = RtuAdu.Encode(0, Hex.Bytes("06 0001 0003"));
        var frames = new RtuStreamParser().FeedBytewise([.. exception, .. broadcast]).Frames();
        Assert.Equal(2, frames.Count);
        Assert.Equal(FrameDirection.Response, frames[0].Direction);
        Assert.True(frames[1].IsBroadcast);
        Assert.True(frames[1].Issues.HasFlag(FrameIssues.AmbiguousDirection)); // FC06 echo looks the same both ways
    }

    [Fact]
    public void Expected_direction_resolves_ambiguity()
    {
        var frame = RtuAdu.Encode(1, Hex.Bytes("06 0001 0003"));
        var parsed = Assert.Single(new RtuStreamParser(expect: FrameDirection.Response).FeedAll(frame).Frames());
        Assert.Equal(FrameDirection.Response, parsed.Direction);
        Assert.Equal(FrameIssues.None, parsed.Issues);
    }

    [Fact]
    public void Silence_ends_an_incomplete_frame()
    {
        var parser = new RtuStreamParser(Timing9600);
        var c = Timing9600.CharacterTimeUs;
        var events = new List<FramingEvent>();
        events.AddRange(parser.Feed(Request.AsSpan(0, 5), (long)(5 * c)));
        // Next chunk starts 10 ms later: well past t3.5 (4.0 ms).
        var start = (long)(5 * c) + 10_000;
        events.AddRange(parser.Feed(Response, start + (long)(Response.Length * c)));
        events.AddRange(parser.Flush(0));

        var error = Assert.Single(events.Errors());
        Assert.Equal(FramingErrorKind.Incomplete, error.Kind);
        var frame = Assert.Single(events.Frames());
        Assert.Equal(Hex.Of(Response), Hex.Of(frame.Raw));
    }

    [Fact]
    public void Gap_between_t15_and_t35_is_flagged()
    {
        var parser = new RtuStreamParser(Timing9600);
        var c = Timing9600.CharacterTimeUs;
        var t1 = (long)(4 * c);
        parser.Feed(Request.AsSpan(0, 4), t1);
        var t2 = t1 + 2_500 + (long)(4 * c); // 2.5 ms gap: above t1.5 (1.7 ms), below t3.5 (4.0 ms)
        var frame = Assert.Single(parser.Feed(Request.AsSpan(4), t2).Frames());
        Assert.True(frame.Issues.HasFlag(FrameIssues.InterCharacterGap));
    }

    [Fact]
    public void Timing_mode_splits_on_silence_only()
    {
        var parser = new RtuStreamParser(Timing9600, RtuSplitMode.Timing);
        var c = Timing9600.CharacterTimeUs;
        var events = new List<FramingEvent>();
        var t = (long)(Request.Length * c);
        events.AddRange(parser.Feed(Request, t));
        t += 5_000 + (long)(Response.Length * c);
        events.AddRange(parser.Feed(Response, t));
        events.AddRange(parser.CheckIdle(t + 5_000));

        Assert.Empty(events.Errors());
        Assert.Equal(2, events.Frames().Count);
    }

    [Fact]
    public void Timing_mode_reports_crc_error()
    {
        var bad = (byte[])Response.Clone();
        bad[4] ^= 0x01;
        var parser = new RtuStreamParser(Timing9600, RtuSplitMode.Timing);
        var events = new List<FramingEvent>(parser.Feed(bad, 10_000));
        events.AddRange(parser.CheckIdle(20_000));
        var error = Assert.Single(events.Errors());
        Assert.Equal(FramingErrorKind.CrcError, error.Kind);
    }

    [Fact]
    public void Random_chunking_never_loses_frames()
    {
        var rng = new Random(1234);
        var pdus = new List<byte[]>
        {
            new ReadBitsRequest(FunctionCode.ReadCoils, 19, 19).ToPdu(),
            new ReadBitsResponse(FunctionCode.ReadCoils, new bool[19]).ToPdu(),
            new WriteMultipleRegistersRequest(1, [10, 258]).ToPdu(),
            new WriteMultipleRegistersResponse(1, 2).ToPdu(),
            new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Basic).ToPdu(),
            new ReadFifoQueueResponse([0x01B8, 0x1284]).ToPdu(),
            new ExceptionResponse(FunctionCode.ReadHoldingRegisters, ExceptionCode.IllegalDataAddress).ToPdu(),
            new ReadRegistersResponse(FunctionCode.ReadHoldingRegisters, Enumerable.Range(0, 125).Select(i => (ushort)i).ToArray()).ToPdu(),
        };
        var stream = new List<byte>();
        var expected = new List<string>();
        for (var i = 0; i < 200; i++)
        {
            var frame = RtuAdu.Encode((byte)rng.Next(1, 248), pdus[rng.Next(pdus.Count)]);
            stream.AddRange(frame);
            expected.Add(Hex.Of(frame));
        }

        var parser = new RtuStreamParser();
        var events = new List<FramingEvent>();
        var data = stream.ToArray();
        for (var pos = 0; pos < data.Length;)
        {
            var n = Math.Min(rng.Next(1, 40), data.Length - pos);
            events.AddRange(parser.Feed(data.AsSpan(pos, n), pos));
            pos += n;
        }
        events.AddRange(parser.Flush(data.Length));

        Assert.Empty(events.Errors());
        Assert.Equal(expected, events.Frames().Select(f => Hex.Of(f.Raw)));
    }
}
