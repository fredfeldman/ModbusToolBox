using ModbusToolBox.Framing;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Monitoring;

/// <summary>
/// Feeds captured packets (live from Npcap, or from a pcap/pcapng file) into a <see cref="BusMonitor"/>:
/// decodes IP and TCP/UDP, reassembles TCP streams, and passes Modbus/TCP payload on. Packets that belong
/// to Modbus connections are kept so they can be exported unchanged. Files this tool exported (Wireshark
/// exported-PDU packets for serial and proxy frames) are read back as frames.
/// </summary>
public sealed class PacketAnalyzer
{
    private readonly object _gate = new();
    private readonly BusMonitor _monitor;
    private readonly TcpReassembler _tcp;
    private readonly IReadOnlySet<int> _serverPorts;
    private readonly List<CapturedPacket> _kept = [];
    private long _lastTimestampUs;

    public PacketAnalyzer(BusMonitor monitor, IReadOnlySet<int>? serverPorts = null)
    {
        _monitor = monitor;
        _serverPorts = serverPorts ?? new HashSet<int> { 502 };
        _tcp = new TcpReassembler(_serverPorts);
    }

    public IReadOnlySet<int> ServerPorts => _serverPorts;
    public long Packets { get; private set; }
    public long ModbusPackets { get; private set; }

    /// <summary>The Modbus packets seen, as captured. Exported to PCAPNG as-is.</summary>
    public IReadOnlyList<CapturedPacket> KeptPackets
    {
        get { lock (_gate) return _kept.ToArray(); }
    }

    /// <summary>Keep packets for export (on by default). Turn off for very long captures to save memory.</summary>
    public bool KeepPackets { get; init; } = true;

    /// <summary>
    /// About this many packets are kept: once 10% more have arrived, the oldest are dropped back to it, as the
    /// monitor drops its oldest records. Defaults to the monitor's record limit.
    /// </summary>
    public int MaxKeptPackets { get; init; }

    private int KeepLimit => MaxKeptPackets > 0 ? MaxKeptPackets : Math.Max(1, _monitor.Options.MaxRecords);

    /// <summary>Forgets the packets kept so far (the monitor's records were cleared).</summary>
    public void ClearKept()
    {
        lock (_gate) _kept.Clear();
    }

    public void Add(CapturedPacket packet)
    {
        lock (_gate)
        {
            Packets++;
            _lastTimestampUs = Math.Max(_lastTimestampUs, packet.TimestampUs);
            if (packet.LinkType == LinkTypes.WiresharkUpperPdu)
            {
                AddExported(packet);
                return;
            }

            var segment = PacketDecoder.Decode(packet.LinkType, packet.Data);
            if (segment is null) return;
            if (segment.IsTcp)
            {
                if (!_tcp.IsModbus(segment)) return;
                Keep(packet);
                foreach (var ev in _tcp.Add(segment, packet.TimestampUs))
                {
                    switch (ev)
                    {
                        case TcpStreamOpened o: _monitor.TcpOpened(o.Connection, o.TimestampUs); break;
                        case TcpStreamData d: _monitor.FeedTcp(d.Connection, d.FromClient, d.Data, d.TimestampUs); break;
                        case TcpStreamGap g: _monitor.TcpGap(g.Connection, g.FromClient, g.MissingBytes, g.TimestampUs); break;
                        case TcpStreamClosed c: _monitor.TcpClosed(c.Connection, c.Reason, c.TimestampUs); break;
                    }
                }
            }
            else if (_serverPorts.Contains(segment.Destination.Port) || _serverPorts.Contains(segment.Source.Port))
            {
                Keep(packet);
                var toServer = _serverPorts.Contains(segment.Destination.Port);
                _monitor.FeedDatagram(segment.Source, segment.Destination, toServer, segment.Payload, packet.TimestampUs);
            }
        }
    }

    private void Keep(CapturedPacket packet)
    {
        ModbusPackets++;
        if (!KeepPackets) return;
        _kept.Add(packet);
        // Drop in chunks so a capture at the limit doesn't shift the whole list for every packet.
        var limit = KeepLimit;
        if (_kept.Count > limit + Math.Max(1, limit / 10)) _kept.RemoveRange(0, _kept.Count - limit);
    }

    private void AddExported(CapturedPacket packet)
    {
        if (ExportedPdu.TryParse(packet.Data) is not { } info) return;
        var payload = packet.Data.AsSpan(info.PayloadOffset);
        ModbusPackets++;
        switch (info.Dissector)
        {
            case "mbtcp" when info.Source is not null && info.Destination is not null:
            {
                var toServer = info.DestinationPort == 502 || (info.SourcePort != 502 && _serverPorts.Contains(info.DestinationPort));
                var id = toServer ? new TcpConnectionId(info.Source, info.Destination) : new TcpConnectionId(info.Destination, info.Source);
                _monitor.FeedTcp(id, toServer, payload, packet.TimestampUs, fromCapturedPacket: false);
                break;
            }
            case "mbrtu":
            case "data":
                // Serial frames (and garbled bytes) as this tool exports them; the comment says if it was ASCII.
                var (link, text) = SplitComment(packet.Comment);
                link ??= packet.InterfaceName ?? "serial";
                if (TryAsciiFromComment(text) is { } ascii)
                    _monitor.FeedSerialAs(link, FrameFormat.Ascii, ascii, packet.TimestampUs);
                else
                    _monitor.FeedSerialAs(link, FrameFormat.Rtu, payload, packet.TimestampUs);
                break;
        }
    }

    /// <summary>This tool's comments start "#seq link: …"; returns the link and the rest.</summary>
    private static (string? Link, string? Text) SplitComment(string? comment)
    {
        if (comment is null || !comment.StartsWith('#')) return (null, comment);
        var space = comment.IndexOf(' ');
        var colon = space < 0 ? -1 : comment.IndexOf(": ", space, StringComparison.Ordinal);
        return colon < 0 ? (null, comment) : (comment[(space + 1)..colon], comment[(colon + 2)..]);
    }

    /// <summary>Exports of ASCII frames carry the original characters in the comment: "ASCII :0103…\r\n …".</summary>
    private static byte[]? TryAsciiFromComment(string? text)
    {
        if (text is null || !text.StartsWith("ASCII :", StringComparison.Ordinal)) return null;
        var end = text.IndexOf("\\r\\n", StringComparison.Ordinal);
        if (end < 0) return null;
        return System.Text.Encoding.ASCII.GetBytes(text[6..end] + "\r\n");
    }

    /// <summary>End of input: reports TCP data the capture never filled in and closes out outstanding requests.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            foreach (var ev in _tcp.Flush(_lastTimestampUs))
            {
                switch (ev)
                {
                    case TcpStreamData d: _monitor.FeedTcp(d.Connection, d.FromClient, d.Data, d.TimestampUs); break;
                    case TcpStreamGap g: _monitor.TcpGap(g.Connection, g.FromClient, g.MissingBytes, g.TimestampUs); break;
                }
            }
        }
        _monitor.Flush(_lastTimestampUs);
    }

    /// <summary>Reads a whole pcap/pcapng file into the monitor.</summary>
    public static PacketAnalyzer AnalyzeFile(string path, BusMonitor monitor, IReadOnlySet<int>? serverPorts = null)
    {
        var analyzer = new PacketAnalyzer(monitor, serverPorts);
        using (var stream = File.OpenRead(path))
            foreach (var p in CaptureFileReader.Read(stream))
                analyzer.Add(p);
        analyzer.Finish();
        return analyzer;
    }
}
