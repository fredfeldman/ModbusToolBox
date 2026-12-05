using System.Buffers.Binary;
using System.Net;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Tests.Monitoring;

public class CaptureTests
{
    private static readonly IPEndPoint Master = new(IPAddress.Parse("192.168.1.20"), 50123);
    private static readonly IPEndPoint Slave = new(IPAddress.Parse("192.168.1.10"), 502);

    [Fact]
    public void Pcapng_round_trip_keeps_packets_times_comments_and_interfaces()
    {
        var stream = new MemoryStream();
        using (var w = new PcapngWriter(stream, leaveOpen: true))
        {
            w.Write(new CapturedPacket(LinkTypes.Ethernet, 1_700_000_000_123_456, [1, 2, 3]) { Comment = "first", InterfaceName = "eth0" });
            w.Write(new CapturedPacket(LinkTypes.WiresharkUpperPdu, 1_700_000_001_000_000, [9, 8, 7, 6, 5]));
            w.Write(new CapturedPacket(LinkTypes.Ethernet, 1_700_000_002_000_001, new byte[60]) { OriginalLength = 1514, InterfaceName = "eth0" });
        }
        Assert.Equal(0, stream.Length % 4); // every pcapng block is 32-bit aligned

        stream.Position = 0;
        var packets = CaptureFileReader.Read(stream).ToList();
        Assert.Equal(3, packets.Count);
        Assert.Equal((LinkTypes.Ethernet, 1_700_000_000_123_456L, "first", "eth0"), (packets[0].LinkType, packets[0].TimestampUs, packets[0].Comment, packets[0].InterfaceName));
        Assert.Equal([1, 2, 3], packets[0].Data);
        Assert.Equal(LinkTypes.WiresharkUpperPdu, packets[1].LinkType);
        Assert.Equal([9, 8, 7, 6, 5], packets[1].Data);
        Assert.True(packets[2].IsTruncated);
        Assert.Equal(1514, packets[2].OriginalLength);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Classic_pcap_in_either_byte_order_and_resolution(bool bigEndian, bool nanoseconds)
    {
        var data = new byte[] { 0xAA, 0xBB };
        var file = new List<byte>();
        void U32(uint v) { var b = new byte[4]; if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v); else BinaryPrimitives.WriteUInt32LittleEndian(b, v); file.AddRange(b); }
        void U16(ushort v) { var b = new byte[2]; if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v); else BinaryPrimitives.WriteUInt16LittleEndian(b, v); file.AddRange(b); }
        U32(nanoseconds ? 0xA1B23C4D : 0xA1B2C3D4);
        U16(2); U16(4); U32(0); U32(0); U32(65535); U32(LinkTypes.Ethernet);
        U32(1_700_000_000); U32(nanoseconds ? 250_000_000u : 250_000u); U32(2); U32(2);
        file.AddRange(data);

        var p = Assert.Single(CaptureFileReader.Read(new MemoryStream(file.ToArray())));
        Assert.Equal(1_700_000_000_250_000, p.TimestampUs);
        Assert.Equal(data, p.Data);
    }

    [Fact]
    public void Not_a_capture_file_is_reported()
    {
        var ex = Assert.Throws<InvalidDataException>(() => CaptureFileReader.Read(new MemoryStream("hello world"u8.ToArray())).ToList());
        Assert.Contains("Not a pcap", ex.Message);
    }

    [Fact]
    public void Exported_pdu_tags_pad_to_four_bytes_and_parse_back()
    {
        var payload = new byte[] { 1, 3, 0, 0, 0, 1, 0x84, 0x0A };
        var data = ExportedPdu.Build("mbrtu", payload, null, null, 50000, 502, ExportedPdu.PortTypeUdp);
        // Tag 12, length 8 ("mbrtu" + 3 padding bytes): Wireshark counts the padding in the length.
        Assert.Equal([0x00, 0x0C, 0x00, 0x08, (byte)'m', (byte)'b', (byte)'r', (byte)'t', (byte)'u', 0, 0, 0], data[..12]);
        var info = ExportedPdu.TryParse(data)!;
        Assert.Equal("mbrtu", info.Dissector);
        Assert.Equal((50000, 502, ExportedPdu.PortTypeUdp), (info.SourcePort, info.DestinationPort, info.PortType));
        Assert.Null(info.Source);
        Assert.Equal(payload, data[info.PayloadOffset..]);

        var tcp = ExportedPdu.TryParse(ExportedPdu.Build("mbtcp", [0], Master, Slave, ExportedPdu.PortTypeTcp))!;
        Assert.Equal((Master, Slave), (tcp.Source, tcp.Destination));
    }

    [Fact]
    public void Decodes_ethernet_vlan_ipv4_tcp()
    {
        var ip = TestPackets.Tcp(Master, Slave, 1234, 99, TcpFlags.Ack | TcpFlags.Psh, [0xDE, 0xAD]);
        var s = PacketDecoder.Decode(LinkTypes.Ethernet, TestPackets.Ethernet(ip, vlan: 7))!;
        Assert.True(s.IsTcp);
        Assert.Equal((Master, Slave, 1234u, 99u), (s.Source, s.Destination, s.Sequence, s.Acknowledgement));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, s.Flags);
        Assert.Equal([0xDE, 0xAD], s.Payload);

        // Ethernet pads short frames to 60 bytes; the IP total length tells where the payload really ends.
        var padded = TestPackets.Ethernet(TestPackets.Tcp(Master, Slave, 1, 0, TcpFlags.Ack, [0x42])).Concat(new byte[10]).ToArray();
        Assert.Equal([0x42], PacketDecoder.Decode(LinkTypes.Ethernet, padded)!.Payload);
    }

    [Fact]
    public void Decodes_loopback_ipv6_and_udp_and_skips_fragments()
    {
        var a = new IPEndPoint(IPAddress.IPv6Loopback, 50000);
        var b = new IPEndPoint(IPAddress.IPv6Loopback, 502);
        var s = PacketDecoder.Decode(LinkTypes.Null, TestPackets.Null(TestPackets.Tcp(a, b, 5, 0, TcpFlags.Syn, [])))!;
        Assert.Equal((a, b, TcpFlags.Syn), (s.Source, s.Destination, s.Flags));

        var u = PacketDecoder.Decode(LinkTypes.Raw, TestPackets.Udp(Master, Slave, [1, 2, 3]))!;
        Assert.False(u.IsTcp);
        Assert.Equal([1, 2, 3], u.Payload);

        var fragment = TestPackets.Udp(Master, Slave, [1]);
        fragment[6] = 0x20; // more fragments
        Assert.Null(PacketDecoder.Decode(LinkTypes.Raw, fragment));
        Assert.Null(PacketDecoder.Decode(LinkTypes.Ethernet, [1, 2, 3]));
    }

    private static List<TcpStreamEvent> Feed(TcpReassembler r, params CapturedPacket[] packets) =>
        packets.SelectMany(p => r.Add(PacketDecoder.Decode(p.LinkType, p.Data)!, p.TimestampUs)).ToList();

    [Fact]
    public void Reassembles_split_out_of_order_and_retransmitted_segments()
    {
        var s = new TcpSession(Master, Slave);
        s.Handshake();
        var p1 = s.ClientSends([1, 2, 3]);
        var p2 = s.ClientSends([4, 5]);
        var p3 = s.ClientSends([6]);
        var r = new TcpReassembler();

        var events = Feed(r, s.Packets[0], s.Packets[1], s.Packets[2], p2, p1, p1, p3);
        Assert.IsType<TcpStreamOpened>(events[0]);
        var data = events.OfType<TcpStreamData>().ToList();
        Assert.All(data, d => Assert.True(d.FromClient));
        Assert.Equal([1, 2, 3, 4, 5, 6], data.SelectMany(d => d.Data));
        Assert.Equal(new TcpConnectionId(Master, Slave), events[0].Connection);
    }

    [Fact]
    public void Missing_segment_is_reported_as_a_gap()
    {
        var s = new TcpSession(Master, Slave);
        s.ClientSends([1, 2, 3, 4]);
        var r = new TcpReassembler();

        // Capture started mid-connection: the first segment seen sets the start.
        var e1 = Feed(r, s.Packets[0]);
        Assert.Equal([1, 2, 3, 4], e1.OfType<TcpStreamData>().Single().Data);

        var s2 = new TcpSession(Master, Slave);
        s2.Handshake();
        s2.ClientSends([1, 2, 3, 4]);
        s2.ClientSends([5, 6]);
        s2.ClientCloses();
        var r2 = new TcpReassembler();
        var events = Feed(r2, s2.Packets[0], s2.Packets[1], s2.Packets[2], s2.Packets[4], s2.Packets[5]); // segment 3 lost
        var gap = events.OfType<TcpStreamGap>().Single();
        Assert.Equal(4, gap.MissingBytes);
        Assert.Equal([5, 6], events.OfType<TcpStreamData>().Single().Data);
        Assert.Contains(events, e => e is TcpStreamClosed { Reason: "closed by the client" });
    }

    [Fact]
    public void Ignores_non_modbus_ports_and_finds_the_server_side()
    {
        var r = new TcpReassembler(new HashSet<int> { 1502 });
        var web = new IPEndPoint(IPAddress.Loopback, 80);
        Assert.Empty(r.Add(PacketDecoder.Decode(LinkTypes.Raw, TestPackets.Tcp(Master, web, 1, 0, TcpFlags.Ack, [1]))!, 0));

        var server = new IPEndPoint(IPAddress.Loopback, 1502);
        var client = new IPEndPoint(IPAddress.Loopback, 61000);
        var reply = r.Add(PacketDecoder.Decode(LinkTypes.Raw, TestPackets.Tcp(server, client, 7, 0, TcpFlags.Ack, [9]))!, 0);
        var d = reply.OfType<TcpStreamData>().Single();
        Assert.False(d.FromClient);
        Assert.Equal(new TcpConnectionId(client, server), d.Connection);
    }

    [Fact]
    public void Closed_connections_are_forgotten_after_a_while()
    {
        var r = new TcpReassembler { ClosedLinger = TimeSpan.FromSeconds(60) };
        TransportSegment Fin(int clientPort) =>
            new(new IPEndPoint(IPAddress.Loopback, clientPort), new IPEndPoint(IPAddress.Loopback, 502), true, [1]) { Flags = TcpFlags.Fin | TcpFlags.Ack };

        // A master that opens a connection for every poll, once a second for 10 minutes.
        for (var i = 0; i < 600; i++) r.Add(Fin(40000 + i), i * 1_000_000L);
        Assert.InRange(r.ConnectionCount, 60, 75);

        // Within the linger time a late segment still belongs to the closed connection: no second "opened".
        var late = r.Add(Fin(40599), 600 * 1_000_000L);
        Assert.DoesNotContain(late, e => e is TcpStreamOpened);
    }

    [Fact]
    public void Kept_packets_stay_within_the_monitor_limit_and_clear()
    {
        var analyzer = new ModbusToolBox.Engine.Monitoring.PacketAnalyzer(
            new ModbusToolBox.Engine.Monitoring.BusMonitor(new ModbusToolBox.Engine.Monitoring.MonitorOptions { MaxRecords = 100 }));
        var s = new TcpSession(Master, Slave);
        s.Handshake();
        for (var i = 0; i < 300; i++) s.ClientSends([0, (byte)i, 0, 0, 0, 6, 1, 3, 0, 0, 0, 1]);
        foreach (var p in s.Packets) analyzer.Add(p);

        var kept = analyzer.KeptPackets;
        Assert.InRange(kept.Count, 100, 110);
        Assert.Same(s.Packets[^1], kept[^1]); // the newest are kept
        Assert.Equal((long)s.Packets.Count, analyzer.ModbusPackets);

        analyzer.ClearKept();
        Assert.Empty(analyzer.KeptPackets);
    }
}
