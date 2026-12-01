using System.Text;

namespace ModbusToolBox.Framing.Tests;

public class AsciiStreamParserTests
{
    private static byte[] A(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void Parses_frame_fed_byte_by_byte()
    {
        var frame = AsciiAdu.Encode(0x11, Hex.Bytes("03 006B 0003"));
        var parsed = Assert.Single(new AsciiStreamParser().FeedBytewise(frame).Frames());
        Assert.Equal(0x11, parsed.UnitId);
        Assert.Equal("03006B0003", Hex.Of(parsed.Pdu));
        Assert.Equal(FrameDirection.Request, parsed.Direction);
        Assert.Equal(FrameIssues.None, parsed.Issues);
    }

    [Fact]
    public void Noise_between_frames_is_reported()
    {
        var events = new AsciiStreamParser().FeedAll([.. A("xyz"), .. A(":010300000001FB\r\n"), .. A("\0")]);
        Assert.Single(events.Frames());
        var errors = events.Errors();
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal(FramingErrorKind.Noise, e.Kind));
    }

    [Fact]
    public void Lrc_error() =>
        Assert.Equal(FramingErrorKind.LrcError,
            Assert.Single(new AsciiStreamParser().FeedAll(A(":010300000001FC\r\n")).Errors()).Kind);

    [Fact]
    public void Lowercase_hex_is_accepted_and_flagged()
    {
        var frame = Assert.Single(new AsciiStreamParser().FeedAll(A(":010300000001fb\r\n")).Frames());
        Assert.True(frame.Issues.HasFlag(FrameIssues.LowercaseHex));
    }

    [Fact]
    public void New_colon_restarts_frame()
    {
        var events = new AsciiStreamParser().FeedAll(A(":0103:010300000001FB\r\n"));
        Assert.Equal(FramingErrorKind.Incomplete, Assert.Single(events.Errors()).Kind);
        Assert.Single(events.Frames());
    }

    [Fact]
    public void Custom_line_feed()
    {
        var parser = new AsciiStreamParser { LineFeed = (byte)'!' };
        var frame = AsciiAdu.Encode(1, Hex.Bytes("03 0000 0001"), (byte)'!');
        Assert.Single(parser.FeedAll(frame).Frames());
    }

    [Fact]
    public void Cr_without_line_feed_is_invalid() =>
        Assert.Equal(FramingErrorKind.InvalidCharacter,
            Assert.Single(new AsciiStreamParser().FeedAll(A(":010300000001FB\rX")).Errors()).Kind);

    [Fact]
    public void Inter_character_timeout()
    {
        var parser = new AsciiStreamParser();
        parser.Feed(A(":0103"), 0);
        var events = new List<FramingEvent>(parser.Feed(A("00000001FB\r\n"), 2_000_000));
        Assert.Equal(FramingErrorKind.Incomplete, Assert.Single(events.Errors()).Kind);
        Assert.Empty(events.Frames());
    }
}

public class MbapStreamParserTests
{
    private static readonly byte[] Request = TcpAdu.Encode(1, 0xFF, Hex.Bytes("03 006B 0003"));
    private static readonly byte[] Response = TcpAdu.Encode(1, 0xFF, Hex.Bytes("03 06 022B 0000 0064"));

    [Fact]
    public void Two_adus_in_one_segment()
    {
        var frames = new MbapStreamParser().FeedAll([.. Request, .. Response]).Frames();
        Assert.Equal(2, frames.Count);
        Assert.Equal((ushort)1, frames[0].TransactionId);
        Assert.Equal(FrameDirection.Request, frames[0].Direction);
        Assert.Equal(FrameDirection.Response, frames[1].Direction);
    }

    [Fact]
    public void Adu_split_across_segments()
    {
        var parser = new MbapStreamParser();
        Assert.Empty(parser.Feed(Response.AsSpan(0, 3), 0));
        Assert.Empty(parser.Feed(Response.AsSpan(3, 6), 1));
        var frame = Assert.Single(parser.Feed(Response.AsSpan(9), 2).Frames());
        Assert.Equal(0xFF, frame.UnitId);
        Assert.Equal(0, frame.TimestampUs);
    }

    [Fact]
    public void Bad_length_drops_stream() =>
        Assert.Equal(FramingErrorKind.BadMbapLength,
            Assert.Single(new MbapStreamParser().FeedAll(Hex.Bytes("0001 0000 0400 FF 03")).Errors()).Kind);

    [Fact]
    public void Non_modbus_protocol_id_is_skipped()
    {
        var other = TcpAdu.Encode(2, 1, Hex.Bytes("03 0000 0001"), protocolId: 5);
        var events = new MbapStreamParser().FeedAll([.. other, .. Request]);
        Assert.Equal(FramingErrorKind.NonModbusProtocolId, Assert.Single(events.Errors()).Kind);
        Assert.Single(events.Frames());
    }

    [Fact]
    public void Incomplete_adu_at_end_of_stream() =>
        Assert.Equal(FramingErrorKind.Incomplete,
            Assert.Single(new MbapStreamParser().FeedAll(Request[..^1]).Errors()).Kind);
}
