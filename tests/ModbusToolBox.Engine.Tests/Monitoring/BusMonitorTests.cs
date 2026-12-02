using System.Net;
using System.Text;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Tests.Monitoring;

public class BusMonitorTests
{
    private static byte[] Rtu(byte unit, string pduHex) => RtuAdu.Encode(unit, Convert.FromHexString(pduHex.Replace(" ", "")));

    /// <summary>A typical poll cycle: reads, writes, an exception, a broadcast and FC 05/06 echoes (ambiguous by length).</summary>
    private static readonly (byte[] Frame, bool Request)[] Conversation =
    [
        (Rtu(1, "03 0000 0002"), true), (Rtu(1, "03 04 0001 0002"), false),
        (Rtu(2, "10 000A 0002 04 0001 0002"), true), (Rtu(2, "10 000A 0002"), false),
        (Rtu(1, "05 0003 FF00"), true), (Rtu(1, "05 0003 FF00"), false),
        (Rtu(3, "03 0100 0001"), true), (Rtu(3, "83 02"), false),
        (Rtu(0, "06 0001 0005"), true),
        (Rtu(1, "01 0000 0008"), true), (Rtu(1, "01 01 55"), false),
        (Rtu(2, "06 0004 0007"), true), (Rtu(2, "06 0004 0007"), false),
    ];

    private static void Feed(BusMonitor m, IEnumerable<(byte[] Data, long Ts)> chunks)
    {
        foreach (var (data, ts) in chunks) m.FeedSerial("COM1", data, ts);
    }

    [Theory]
    [InlineData(9600, 0)]
    [InlineData(19200, 0)]
    [InlineData(38400, 0)]
    [InlineData(57600, 0)]
    [InlineData(115200, 0)]
    [InlineData(9600, 16000)]
    [InlineData(19200, 4000)]
    [InlineData(115200, 1000)]
    [InlineData(115200, 16000)]
    public void Splits_and_pairs_a_poll_cycle(int baud, int usbLatencyUs)
    {
        // M5 exit criterion: correct frame splitting at 9600–115200, with exact byte times or USB-style bursts.
        var timing = SerialTiming.ForBaudRate(baud);
        var frames = Conversation.Select(c => c.Frame).ToList();
        // t3.5 between frames (the minimum [MB-SL] allows) and 2 ms turnaround before each reply.
        var wire = SerialBus.Wire(frames, timing, i => timing.T35Us + (i > 0 && !Conversation[i].Request ? 2000 : 0));
        var monitor = new BusMonitor(new MonitorOptions { Timing = timing, TimestampsReliable = usbLatencyUs == 0 });
        Feed(monitor, usbLatencyUs == 0 ? SerialBus.PerByte(wire) : SerialBus.Bursts(wire, usbLatencyUs));
        monitor.Flush(wire[^1].EndUs + 100_000);

        var records = monitor.Records;
        Assert.All(records, r => Assert.Equal(MonitorRecordKind.Frame, r.Kind));
        Assert.Equal(frames.Count, records.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.Equal(frames[i], records[i].Bytes);
            Assert.Equal(Conversation[i].Request ? FrameDirection.Request : FrameDirection.Response, records[i].Direction);
            Assert.Empty(records[i].Issues);
        }
        Assert.All(records.Where(r => r.IsResponse), r => Assert.Equal(r.Sequence - 1, r.PairedSequence));
        Assert.Contains("Broadcast", records[8].Summary);
        Assert.True(records[7].IsException);

        var stats = monitor.Statistics;
        Assert.Equal((13L, 7L, 6L, 1L, 0L, 0L, 1L), (stats.Frames, stats.Requests, stats.Responses, stats.Exceptions, stats.NoReply, stats.FramingErrors, stats.Broadcasts));
        if (usbLatencyUs == 0)
        {
            // Exact timing: reply time = silence after the request = t3.5 + 2 ms turnaround.
            Assert.All(records.Where(r => r.IsResponse), r => Assert.InRange(r.ReplyTimeMs!.Value, (timing.T35Us + 2000) / 1000 - 0.01, (timing.T35Us + 2000) / 1000 + 0.01));
            Assert.All(records.Skip(1), r => Assert.True(r.GapBeforeUs >= timing.T35Us - 1));
        }
        else
        {
            Assert.All(records.Where(r => r.IsResponse), r => Assert.True(r.ReplyTimeMs >= 0));
        }
    }

    [Fact]
    public void Crc_error_unanswered_request_and_garbled_reply()
    {
        var timing = SerialTiming.ForBaudRate(19200);
        var bad = Rtu(1, "03 04 0001 0002");
        bad[^1] ^= 0x55;
        var frames = new List<byte[]> { Rtu(1, "03 0000 0002"), bad, Rtu(1, "03 0000 0002"), Rtu(1, "03 04 0001 0002") };
        var wire = SerialBus.Wire(frames, timing, _ => 5000);
        var monitor = new BusMonitor(new MonitorOptions { Timing = timing, TimestampsReliable = true });
        Feed(monitor, SerialBus.PerByte(wire));
        monitor.Flush(wire[^1].EndUs + 10_000);

        var r = monitor.Records;
        Assert.Equal(4, r.Count);
        Assert.Equal(MonitorRecordKind.FramingError, r[1].Kind);
        Assert.Equal(FramingErrorKind.CrcError, r[1].ErrorKind);
        Assert.Contains(r[1].Issues, i => i.StartsWith("Garbled data while waiting for the reply to #1"));
        Assert.Contains(r[0].Issues, i => i == "No reply before the next request (#3).");
        Assert.Equal(3, r[3].PairedSequence);
        var stats = monitor.Statistics;
        Assert.Equal((1L, 1L, 1L), (stats.NoReply, stats.FramingErrors, stats.ChecksumErrors));
    }

    [Fact]
    public void Orphan_reply_broadcast_reply_and_reply_to_an_earlier_request()
    {
        var timing = SerialTiming.ForBaudRate(19200);
        var frames = new List<byte[]>
        {
            Rtu(1, "03 02 0001"),                       // reply with no request
            Rtu(0, "06 0001 0005"), Rtu(0, "06 0001 0005"), // a broadcast and a "reply" from address 0
            Rtu(5, "04 0000 0001"),                     // request A
            Rtu(5, "03 0000 0001"),                     // request B: the master gave up on A
            Rtu(5, "04 02 0007"),                       // ...then A's reply arrives
        };
        var monitor = new BusMonitor(new MonitorOptions { Timing = timing });
        Feed(monitor, SerialBus.PerByte(SerialBus.Wire(frames, timing, _ => 5000)));
        monitor.Flush(long.MaxValue / 2);

        var r = monitor.Records;
        Assert.Contains(r[0].Issues, i => i.StartsWith("Reply without a matching request"));
        Assert.Equal(FrameDirection.Request, r[1].Direction);
        // FC 06 is the same both ways; with nothing outstanding after a broadcast, the second copy reads as another request.
        Assert.Equal(FrameDirection.Request, r[2].Direction);
        Assert.Contains(r[5].Issues, i => i.StartsWith("Reply to request #4, which the master had already given up on"));
        Assert.Equal(4, r[5].PairedSequence);
        Assert.DoesNotContain(r[3].Issues, i => i.StartsWith("No reply"));
        Assert.Equal(1, monitor.Statistics.LateReplies);
    }

    [Fact]
    public void Reply_from_the_broadcast_address_is_flagged()
    {
        var monitor = new BusMonitor();
        monitor.FeedSerial("COM1", Rtu(0, "03 0000 0001"), 1_000);
        monitor.FeedSerial("COM1", Rtu(0, "03 02 0001"), 20_000);
        Assert.Contains(monitor.Records[1].Issues, i => i.Contains("must never answer a broadcast"));
    }

    [Fact]
    public void Late_reply_after_the_timeout()
    {
        var monitor = new BusMonitor(new MonitorOptions { ReplyTimeout = TimeSpan.FromMilliseconds(100) });
        monitor.FeedSerial("COM1", Rtu(1, "03 0000 0001"), 1_000_000);
        monitor.CheckIdle(1_200_000);
        Assert.Contains(monitor.Records[0].Issues, i => i.StartsWith("No reply within the 100 ms"));
        monitor.FeedSerial("COM1", Rtu(1, "03 02 0001"), 1_300_000);
        Assert.Contains(monitor.Records[1].Issues, i => i.StartsWith("Late reply"));
        Assert.Equal(300, monitor.Records[1].ReplyTimeMs);
        Assert.Equal((0L, 1L), (monitor.Statistics.NoReply, monitor.Statistics.LateReplies));
    }

    [Fact]
    public void Strict_timing_flags_short_silences_and_gaps_inside_frames()
    {
        var timing = SerialTiming.ForBaudRate(9600);
        var frames = new List<byte[]> { Rtu(1, "03 0000 0001"), Rtu(1, "03 02 0001"), Rtu(1, "03 0000 0001") };
        // Reply after 1 character time (needs t3.5); pause of 2.5 character times inside the last frame (allowed: t1.5).
        var wire = SerialBus.Wire(frames, timing, i => i == 1 ? timing.CharacterTimeUs : 20_000,
            pauseInside: (f, b) => f == 2 && b == 4 ? 2.5 * timing.CharacterTimeUs : 0);
        var strict = new BusMonitor(new MonitorOptions { Timing = timing, TimestampsReliable = true });
        Feed(strict, SerialBus.PerByte(wire));

        var r = strict.Records;
        Assert.Equal(3, r.Count(x => x.Kind == MonitorRecordKind.Frame));
        Assert.Contains(r[1].Issues, i => i.StartsWith("Only 1146 µs of silence before this frame") || i.StartsWith("Only 1145 µs of silence"));
        Assert.Contains(r[2].Issues, i => i.StartsWith("Silence longer than t1.5"));

        // Without reliable timestamps (USB adapter) the same traffic isn't judged on timing.
        var relaxed = new BusMonitor(new MonitorOptions { Timing = timing });
        Feed(relaxed, SerialBus.PerByte(wire));
        Assert.All(relaxed.Records, x => Assert.Empty(x.Issues));
    }

    [Fact]
    public void Ascii_line_with_an_lrc_error()
    {
        var monitor = new BusMonitor(new MonitorOptions { SerialFormat = FrameFormat.Ascii });
        var req = AsciiAdu.Encode(1, Convert.FromHexString("0300000002"));
        var resp = AsciiAdu.Encode(1, Convert.FromHexString("030400010002"));
        var bad = Encoding.ASCII.GetBytes(":0103040001000300\r\n");
        monitor.FeedSerial("COM2", req, 1_000);
        monitor.FeedSerial("COM2", resp, 50_000);
        monitor.FeedSerial("COM2", req, 100_000);
        monitor.FeedSerial("COM2", bad, 150_000);
        var r = monitor.Records;
        Assert.Equal(FrameFormat.Ascii, r[0].Format);
        Assert.Equal(1, r[1].PairedSequence);
        Assert.Equal(FramingErrorKind.LrcError, r[3].ErrorKind);
        Assert.Contains(r[3].Issues, i => i.StartsWith("Garbled data"));
    }

    // ---------------- TCP from captured packets ----------------

    private static readonly IPEndPoint Client = new(IPAddress.Parse("10.0.0.5"), 49152);
    private static readonly IPEndPoint Server = new(IPAddress.Parse("10.0.0.9"), 502);

    private static byte[] Mbap(ushort tid, byte unit, string pduHex) => TcpAdu.Encode(tid, unit, Convert.FromHexString(pduHex.Replace(" ", "")));

    [Fact]
    public void Tcp_capture_pairs_by_transaction_id_across_split_and_pipelined_segments()
    {
        var s = new TcpSession(Client, Server);
        s.Handshake();
        // Two requests in one segment (pipelining), answered out of order; the second reply split over two segments.
        s.ClientSends([.. Mbap(1, 1, "03 0000 0002"), .. Mbap(2, 1, "04 0010 0001")]);
        var reply2 = Mbap(2, 1, "04 02 00FF");
        s.ServerSends(reply2[..5], 3000);
        s.ServerSends(reply2[5..], 200);
        s.ServerSends(Mbap(1, 1, "03 04 0001 0002"), 1000);
        s.ClientSends(Mbap(3, 1, "03 0000 0001"));   // never answered
        s.ClientCloses();

        var monitor = new BusMonitor();
        var analyzer = new PacketAnalyzer(monitor);
        foreach (var p in s.Packets) analyzer.Add(p);
        analyzer.Finish();

        var frames = monitor.Records.Where(r => r.Kind == MonitorRecordKind.Frame).ToList();
        Assert.Equal(5, frames.Count);
        var (req1, req2, rep2, rep1, req3) = (frames[0], frames[1], frames[2], frames[3], frames[4]);
        Assert.Equal((req2.Sequence, req1.Sequence), (rep2.PairedSequence, rep1.PairedSequence));
        Assert.Equal(3.0, rep2.ReplyTimeMs!.Value, 3); // measured to the first byte of the reply, as on a serial line
        Assert.Equal($"{Client} → {Server}", req1.Link);
        Assert.Equal(Server, rep1.Source);
        Assert.Contains(req3.Issues, i => i.StartsWith("No reply before the connection was closed by the client"));
        Assert.Contains(monitor.Records, r => r.Kind == MonitorRecordKind.Event && r.Summary.StartsWith("Connection opened"));
        Assert.All(monitor.Records, r => Assert.True(r.FromCapturedPacket));
        Assert.Equal(s.Packets.Count, analyzer.KeptPackets.Count);
    }

    [Fact]
    public void Tcp_transaction_id_reuse_and_mismatched_reply()
    {
        var s = new TcpSession(Client, Server);
        s.ClientSends(Mbap(7, 1, "03 0000 0001"));
        s.ClientSends(Mbap(7, 1, "03 0000 0001"));
        s.ServerSends(Mbap(7, 2, "03 02 0000"));
        s.ServerSends(Mbap(99, 1, "03 02 0000"));
        var monitor = new BusMonitor();
        var analyzer = new PacketAnalyzer(monitor);
        foreach (var p in s.Packets) analyzer.Add(p);

        var r = monitor.Records.Where(x => x.Kind == MonitorRecordKind.Frame).ToList();
        Assert.Contains(r[1].Issues, i => i.StartsWith("Transaction ID 7 reused"));
        Assert.Contains(r[2].Issues, i => i.Contains("but it was for unit 1"));
        Assert.Contains(r[3].Issues, i => i.StartsWith("Reply without a matching request"));
    }

    [Fact]
    public void Lost_packets_are_reported_and_the_stream_recovers()
    {
        var s = new TcpSession(Client, Server);
        s.Handshake();
        s.ClientSends(Mbap(1, 1, "03 0000 0001"));
        var lost = s.ServerSends(Mbap(1, 1, "03 02 0001"));
        s.ClientSends(Mbap(2, 1, "03 0000 0001"));
        s.ServerSends(Mbap(2, 1, "03 02 0002"));
        s.ClientCloses();
        s.Packets.Remove(lost);

        var monitor = new BusMonitor();
        var analyzer = new PacketAnalyzer(monitor);
        foreach (var p in s.Packets) analyzer.Add(p);
        analyzer.Finish();

        Assert.Contains(monitor.Records, r => r.Summary.Contains("weren't captured") && r.Issues.Any(i => i.StartsWith("Capture gap")));
        var last = monitor.Records.Last(r => r.IsResponse);
        Assert.NotNull(last.PairedSequence);
        Assert.Equal(1, monitor.Statistics.Gaps);
    }

    [Fact]
    public void Modbus_over_udp_datagrams()
    {
        var monitor = new BusMonitor();
        var analyzer = new PacketAnalyzer(monitor);
        analyzer.Add(new CapturedPacket(LinkTypes.Raw, 1000, TestPackets.Udp(Client, Server, Mbap(5, 1, "11"))));
        analyzer.Add(new CapturedPacket(LinkTypes.Raw, 3000, TestPackets.Udp(Server, Client, Mbap(5, 1, "11 02 01 FF"))));
        var r = monitor.Records;
        Assert.Equal(2, r.Count);
        Assert.Equal(1, r[1].PairedSequence);
        Assert.Equal(2.0, r[1].ReplyTimeMs);
    }
}
