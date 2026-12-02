using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace ModbusToolBox.Transport.Capture;

/// <summary>Link-layer header types used in pcap/pcapng files (tcpdump.org LINKTYPE_ values).</summary>
public static class LinkTypes
{
    /// <summary>BSD loopback: 4-byte address family in host byte order (Npcap loopback adapter).</summary>
    public const int Null = 0;
    public const int Ethernet = 1;
    /// <summary>Raw IPv4 or IPv6, told apart by the version nibble.</summary>
    public const int Raw = 101;
    /// <summary>OpenBSD loopback: 4-byte address family in network byte order.</summary>
    public const int Loop = 108;
    public const int LinuxSll = 113;
    public const int Ipv4 = 228;
    public const int Ipv6 = 229;
    /// <summary>Wireshark "exported PDU": tags name the dissector, then the payload follows.</summary>
    public const int WiresharkUpperPdu = 252;
    public const int LinuxSll2 = 276;

    public static string Name(int linkType) => linkType switch
    {
        Null => "BSD loopback",
        Ethernet => "Ethernet",
        Raw => "raw IP",
        Loop => "OpenBSD loopback",
        LinuxSll => "Linux cooked",
        Ipv4 => "IPv4",
        Ipv6 => "IPv6",
        WiresharkUpperPdu => "Wireshark exported PDU",
        LinuxSll2 => "Linux cooked v2",
        _ => $"link type {linkType}",
    };
}

/// <summary>One packet from a capture file or live capture. Timestamps are µs since the Unix epoch.</summary>
public sealed record CapturedPacket(int LinkType, long TimestampUs, byte[] Data)
{
    /// <summary>Length on the wire; larger than <see cref="Data"/> when the capture was truncated (snap length).</summary>
    public int OriginalLength { get; init; } = -1;
    public string? Comment { get; init; }
    public string? InterfaceName { get; init; }
    public bool IsTruncated => OriginalLength > Data.Length;
}

/// <summary>
/// Writes pcapng files (IETF draft-ietf-opsawg-pcapng, the format Wireshark saves by default):
/// a Section Header Block, one Interface Description Block per link type, and Enhanced Packet Blocks
/// with optional comments. Timestamps are microseconds (the default if_tsresol).
/// </summary>
public sealed class PcapngWriter : IDisposable
{
    private const uint SectionHeaderBlock = 0x0A0D0D0A;
    private const uint InterfaceDescriptionBlock = 1;
    private const uint EnhancedPacketBlock = 6;
    private const uint ByteOrderMagic = 0x1A2B3C4D;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<(int LinkType, string? Name)> _interfaces = [];

    public PcapngWriter(Stream stream, string application = "Modbus Tool Box", bool leaveOpen = false)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        var options = new List<byte>();
        AddOption(options, 4, Encoding.UTF8.GetBytes(application)); // shb_userappl
        EndOptions(options);
        var body = new byte[16 + options.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(body, ByteOrderMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1); // major
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), 0); // minor
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(8), -1); // section length unknown
        options.CopyTo(body, 16);
        WriteBlock(SectionHeaderBlock, body);
    }

    /// <summary>The interface for a link type, adding an Interface Description Block the first time.</summary>
    public int Interface(int linkType, string? name = null)
    {
        var i = _interfaces.FindIndex(x => x.LinkType == linkType && x.Name == name);
        if (i >= 0) return i;
        var options = new List<byte>();
        if (name is not null) AddOption(options, 2, Encoding.UTF8.GetBytes(name)); // if_name
        EndOptions(options);
        var body = new byte[8 + options.Count];
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)linkType);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), 0); // snap length: no limit
        options.CopyTo(body, 8);
        WriteBlock(InterfaceDescriptionBlock, body);
        _interfaces.Add((linkType, name));
        return _interfaces.Count - 1;
    }

    public void Write(CapturedPacket packet) =>
        Write(Interface(packet.LinkType, packet.InterfaceName), packet.TimestampUs, packet.Data,
            packet.OriginalLength < 0 ? packet.Data.Length : packet.OriginalLength, packet.Comment);

    public void Write(int interfaceId, long timestampUs, ReadOnlySpan<byte> data, int originalLength, string? comment = null)
    {
        var options = new List<byte>();
        if (!string.IsNullOrEmpty(comment))
        {
            AddOption(options, 1, Encoding.UTF8.GetBytes(comment)); // opt_comment
            EndOptions(options);
        }
        var padded = Pad4(data.Length);
        var body = new byte[20 + padded + options.Count];
        var ts = (ulong)timestampUs;
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)interfaceId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), (uint)(ts >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)ts);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), (uint)originalLength);
        data.CopyTo(body.AsSpan(20));
        options.CopyTo(body, 20 + padded);
        WriteBlock(EnhancedPacketBlock, body);
    }

    private void WriteBlock(uint type, byte[] body)
    {
        var total = (uint)(12 + body.Length);
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(head, type);
        BinaryPrimitives.WriteUInt32LittleEndian(head[4..], total);
        _stream.Write(head);
        _stream.Write(body);
        _stream.Write(head[4..]);
    }

    private static void AddOption(List<byte> options, ushort code, byte[] value)
    {
        Span<byte> head = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(head, code);
        BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)value.Length);
        options.AddRange(head.ToArray());
        options.AddRange(value);
        options.AddRange(new byte[Pad4(value.Length) - value.Length]);
    }

    private static void EndOptions(List<byte> options) => options.AddRange(new byte[4]);

    internal static int Pad4(int n) => (n + 3) & ~3;

    public void Flush() => _stream.Flush();

    public void Dispose()
    {
        _stream.Flush();
        if (!_leaveOpen) _stream.Dispose();
    }
}

/// <summary>
/// Reads classic pcap (µs or ns, either byte order) and pcapng (SHB, IDB, EPB, SPB; any byte order and
/// if_tsresol) files. Other pcapng blocks are skipped.
/// </summary>
public static class CaptureFileReader
{
    public static IReadOnlyList<CapturedPacket> ReadAll(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream).ToList();
    }

    public static IEnumerable<CapturedPacket> Read(Stream stream)
    {
        var magic = new byte[4];
        if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4)
            throw new InvalidDataException("File is too short to be a capture file.");
        var m = BinaryPrimitives.ReadUInt32LittleEndian(magic);
        return m switch
        {
            0x0A0D0D0A => ReadPcapng(stream, magic),
            0xA1B2C3D4 or 0xD4C3B2A1 or 0xA1B23C4D or 0x4D3CB2A1 => ReadPcap(stream, m),
            _ => throw new InvalidDataException($"Not a pcap or pcapng file (magic 0x{m:X8})."),
        };
    }

    private static IEnumerable<CapturedPacket> ReadPcap(Stream stream, uint magic)
    {
        var big = magic is 0xD4C3B2A1 or 0x4D3CB2A1;
        var nanos = magic is 0xA1B23C4D or 0x4D3CB2A1;
        var header = ReadExactly(stream, 20) ?? throw new InvalidDataException("Truncated pcap header.");
        var linkType = (int)(U32(header, 16, big) & 0x0FFFFFFF);
        while (ReadExactly(stream, 16) is { } rec)
        {
            var sec = U32(rec, 0, big);
            var frac = U32(rec, 4, big);
            var incl = (int)U32(rec, 8, big);
            var orig = (int)U32(rec, 12, big);
            if (incl is < 0 or > 1 << 26) throw new InvalidDataException($"Bad pcap record length {incl}.");
            var data = ReadExactly(stream, incl) ?? throw new InvalidDataException("Truncated pcap record.");
            var us = sec * 1_000_000L + (nanos ? frac / 1000 : frac);
            yield return new CapturedPacket(linkType, us, data) { OriginalLength = orig };
        }
    }

    private sealed record PcapngInterface(int LinkType, long UnitsPerSecond, string? Name);

    private static IEnumerable<CapturedPacket> ReadPcapng(Stream stream, byte[] firstType)
    {
        var big = false;
        var interfaces = new List<PcapngInterface>();
        var type = firstType;
        while (true)
        {
            var lenBytes = ReadExactly(stream, 4);
            if (lenBytes is null) yield break;
            var blockType = BinaryPrimitives.ReadUInt32LittleEndian(type);
            if (blockType == 0x0A0D0D0A)
            {
                // The byte-order magic decides how to read everything in this section, including this length.
                var bom = ReadExactly(stream, 4) ?? throw new InvalidDataException("Truncated section header.");
                big = BinaryPrimitives.ReadUInt32LittleEndian(bom) != 0x1A2B3C4D;
                var total = (int)U32(lenBytes, 0, big);
                if (total < 28 || total % 4 != 0) throw new InvalidDataException($"Bad section header length {total}.");
                _ = ReadExactly(stream, total - 12) ?? throw new InvalidDataException("Truncated section header.");
                interfaces.Clear();
            }
            else
            {
                var total = (int)U32(lenBytes, 0, big);
                if (total < 12 || total % 4 != 0 || total > 1 << 26) throw new InvalidDataException($"Bad pcapng block length {total}.");
                var body = ReadExactly(stream, total - 12) ?? throw new InvalidDataException("Truncated pcapng block.");
                _ = ReadExactly(stream, 4);
                var t = big ? BinaryPrimitives.ReadUInt32BigEndian(type) : blockType;
                switch (t)
                {
                    case 1: // Interface Description
                        interfaces.Add(ReadInterface(body, big));
                        break;
                    case 6: // Enhanced Packet
                    {
                        var id = (int)U32(body, 0, big);
                        var ts = ((ulong)U32(body, 4, big) << 32) | U32(body, 8, big);
                        var cap = (int)U32(body, 12, big);
                        var orig = (int)U32(body, 16, big);
                        if (id >= interfaces.Count) throw new InvalidDataException($"Packet refers to interface {id}, which isn't defined.");
                        var itf = interfaces[id];
                        var data = body.AsSpan(20, cap).ToArray();
                        string? comment = null;
                        foreach (var (code, value) in Options(body.AsSpan(20 + PcapngWriter.Pad4(cap)).ToArray(), big))
                            if (code == 1) comment = Encoding.UTF8.GetString(value);
                        yield return new CapturedPacket(itf.LinkType, ToMicros(ts, itf.UnitsPerSecond), data)
                        {
                            OriginalLength = orig,
                            Comment = comment,
                            InterfaceName = itf.Name,
                        };
                        break;
                    }
                    case 3: // Simple Packet: interface 0, no timestamp
                    {
                        if (interfaces.Count == 0) break;
                        var orig = (int)U32(body, 0, big);
                        var data = body.AsSpan(4, Math.Min(orig, body.Length - 4)).ToArray();
                        yield return new CapturedPacket(interfaces[0].LinkType, 0, data) { OriginalLength = orig };
                        break;
                    }
                }
            }
            type = ReadExactly(stream, 4)!;
            if (type is null) yield break;
        }
    }

    private static PcapngInterface ReadInterface(byte[] body, bool big)
    {
        var linkType = big ? BinaryPrimitives.ReadUInt16BigEndian(body) : BinaryPrimitives.ReadUInt16LittleEndian(body);
        long units = 1_000_000;
        string? name = null;
        foreach (var (code, value) in Options(body[8..], big))
        {
            if (code == 2) name = Encoding.UTF8.GetString(value).TrimEnd('\0');
            if (code == 9 && value.Length >= 1) // if_tsresol: 10^-n, or 2^-n when the high bit is set
            {
                var r = value[0];
                units = (r & 0x80) != 0 ? 1L << Math.Min(r & 0x7F, 62) : (long)Math.Pow(10, Math.Min((int)r, 18));
            }
        }
        return new PcapngInterface(linkType, units, name);
    }

    private static long ToMicros(ulong ticks, long unitsPerSecond) => unitsPerSecond == 1_000_000
        ? (long)ticks
        : (long)(ticks / (ulong)unitsPerSecond * 1_000_000 + ticks % (ulong)unitsPerSecond * 1_000_000 / (ulong)unitsPerSecond);

    private static IEnumerable<(ushort Code, byte[] Value)> Options(byte[] data, bool big)
    {
        var i = 0;
        while (i + 4 <= data.Length)
        {
            var code = big ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i)) : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i));
            var len = big ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 2)) : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i + 2));
            if (code == 0 || i + 4 + len > data.Length) yield break;
            yield return (code, data.AsSpan(i + 4, len).ToArray());
            i += 4 + PcapngWriter.Pad4(len);
        }
    }

    private static uint U32(byte[] b, int offset, bool big) =>
        big ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(offset)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset));

    private static byte[]? ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        var n = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
        if (n == 0) return null;
        if (n < count) throw new InvalidDataException("Capture file ends in the middle of a record.");
        return buffer;
    }
}

/// <summary>
/// Wireshark's exported-PDU encapsulation (link type 252): big-endian tags (tag, length, value padded to
/// 4 bytes; the length includes the padding), ended by tag 0, then the payload. The dissector-name tag
/// sends the payload straight to a named dissector such as <c>mbrtu</c> or <c>mbtcp</c>, so no Lua plugin
/// or "Decode As" setting is needed.
/// </summary>
public static class ExportedPdu
{
    public const ushort TagEnd = 0;
    public const ushort TagDissectorName = 12;
    public const ushort TagIpv4Source = 20;
    public const ushort TagIpv4Destination = 21;
    public const ushort TagIpv6Source = 22;
    public const ushort TagIpv6Destination = 23;
    public const ushort TagPortType = 24;
    public const ushort TagSourcePort = 25;
    public const ushort TagDestinationPort = 26;

    public const uint PortTypeTcp = 2;
    public const uint PortTypeUdp = 3;

    public sealed record Info(string? Dissector, IPEndPoint? Source, IPEndPoint? Destination, uint PortType, int PayloadOffset)
    {
        public int SourcePort { get; init; }
        public int DestinationPort { get; init; }
    }

    public static byte[] Build(string dissector, ReadOnlySpan<byte> payload, IPEndPoint? source = null, IPEndPoint? destination = null, uint portType = PortTypeUdp) =>
        Build(dissector, payload, source?.Address, destination?.Address, source?.Port, destination?.Port, portType);

    /// <summary>
    /// Addresses and ports are optional and independent: serial frames carry ports only, which is enough for
    /// Wireshark to tell requests from replies.
    /// </summary>
    public static byte[] Build(string dissector, ReadOnlySpan<byte> payload, IPAddress? sourceAddress, IPAddress? destinationAddress,
        int? sourcePort, int? destinationPort, uint portType)
    {
        var b = new List<byte>(payload.Length + 64);
        AddTag(b, TagDissectorName, Encoding.ASCII.GetBytes(dissector));
        if (sourceAddress is not null && destinationAddress is not null)
        {
            var v6 = sourceAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ||
                     destinationAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            AddTag(b, v6 ? TagIpv6Source : TagIpv4Source, (v6 ? sourceAddress.MapToIPv6() : sourceAddress).GetAddressBytes());
            AddTag(b, v6 ? TagIpv6Destination : TagIpv4Destination, (v6 ? destinationAddress.MapToIPv6() : destinationAddress).GetAddressBytes());
        }
        if (sourcePort is not null || destinationPort is not null)
        {
            AddTag(b, TagPortType, U32(portType));
            AddTag(b, TagSourcePort, U32((uint)(sourcePort ?? 0)));
            AddTag(b, TagDestinationPort, U32((uint)(destinationPort ?? 0)));
        }
        b.AddRange(new byte[4]); // end of tags
        b.AddRange(payload.ToArray());
        return [.. b];
    }

    public static Info? TryParse(ReadOnlySpan<byte> data)
    {
        string? dissector = null;
        IPAddress? src = null, dst = null;
        int srcPort = 0, dstPort = 0;
        uint portType = 0;
        var i = 0;
        while (i + 4 <= data.Length)
        {
            var tag = BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            var len = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            i += 4;
            if (tag == TagEnd)
            {
                var endpoints = src is not null && dst is not null;
                return new Info(dissector,
                    endpoints ? new IPEndPoint(src!, srcPort) : null,
                    endpoints ? new IPEndPoint(dst!, dstPort) : null,
                    portType, i)
                {
                    SourcePort = srcPort,
                    DestinationPort = dstPort,
                };
            }
            if (i + len > data.Length) return null;
            var value = data.Slice(i, len);
            switch (tag)
            {
                case TagDissectorName: dissector = Encoding.ASCII.GetString(value).TrimEnd('\0'); break;
                case TagIpv4Source when len >= 4: src = new IPAddress(value[..4]); break;
                case TagIpv4Destination when len >= 4: dst = new IPAddress(value[..4]); break;
                case TagIpv6Source when len >= 16: src = new IPAddress(value[..16]); break;
                case TagIpv6Destination when len >= 16: dst = new IPAddress(value[..16]); break;
                case TagPortType when len >= 4: portType = BinaryPrimitives.ReadUInt32BigEndian(value); break;
                case TagSourcePort when len >= 4: srcPort = (int)BinaryPrimitives.ReadUInt32BigEndian(value); break;
                case TagDestinationPort when len >= 4: dstPort = (int)BinaryPrimitives.ReadUInt32BigEndian(value); break;
            }
            i += len;
        }
        return null;
    }

    private static void AddTag(List<byte> b, ushort tag, byte[] value)
    {
        var padded = PcapngWriter.Pad4(value.Length);
        b.Add((byte)(tag >> 8)); b.Add((byte)tag);
        b.Add((byte)(padded >> 8)); b.Add((byte)padded); // Wireshark counts the padding in the length
        b.AddRange(value);
        b.AddRange(new byte[padded - value.Length]);
    }

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }
}
