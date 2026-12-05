using System.Buffers.Binary;
using System.Net;

namespace ModbusToolBox.Transport.Capture;

[Flags]
public enum TcpFlags : byte
{
    None = 0,
    Fin = 0x01,
    Syn = 0x02,
    Rst = 0x04,
    Psh = 0x08,
    Ack = 0x10,
}

/// <summary>A TCP segment or UDP datagram taken out of a captured packet.</summary>
public sealed record TransportSegment(IPEndPoint Source, IPEndPoint Destination, bool IsTcp, byte[] Payload)
{
    public uint Sequence { get; init; }
    public uint Acknowledgement { get; init; }
    public TcpFlags Flags { get; init; }
}

/// <summary>
/// Decodes the link, IP and TCP/UDP headers of a captured packet. Fragmented IP packets are skipped:
/// Modbus ADUs (at most 260 bytes [MB-TCP]) are never fragmented in practice.
/// </summary>
public static class PacketDecoder
{
    public static TransportSegment? Decode(int linkType, ReadOnlySpan<byte> data)
    {
        switch (linkType)
        {
            case LinkTypes.Ethernet:
                return DecodeEthernet(data);
            case LinkTypes.Null:
            case LinkTypes.Loop:
            {
                if (data.Length < 4) return null;
                // Address family: host order for NULL (little-endian on every capture we'll see), network order for LOOP.
                var family = linkType == LinkTypes.Loop ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);
                if (family > 0xFFFF) family = BinaryPrimitives.ReverseEndianness(family);
                return family switch
                {
                    2 => DecodeIpv4(data[4..]),
                    24 or 28 or 30 => DecodeIpv6(data[4..]),
                    _ => null,
                };
            }
            case LinkTypes.Raw:
                return DecodeIp(data);
            case LinkTypes.Ipv4:
                return DecodeIpv4(data);
            case LinkTypes.Ipv6:
                return DecodeIpv6(data);
            case LinkTypes.LinuxSll:
                return data.Length < 16 ? null : DecodeEtherType(BinaryPrimitives.ReadUInt16BigEndian(data[14..]), data[16..]);
            case LinkTypes.LinuxSll2:
                return data.Length < 20 ? null : DecodeEtherType(BinaryPrimitives.ReadUInt16BigEndian(data), data[20..]);
            default:
                return null;
        }
    }

    private static TransportSegment? DecodeEthernet(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14) return null;
        var offset = 12;
        var etherType = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
        while (etherType is 0x8100 or 0x88A8 or 0x9100) // VLAN tags (802.1Q, QinQ)
        {
            offset += 4;
            if (data.Length < offset + 2) return null;
            etherType = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
        }
        return DecodeEtherType(etherType, data[(offset + 2)..]);
    }

    private static TransportSegment? DecodeEtherType(ushort etherType, ReadOnlySpan<byte> data) => etherType switch
    {
        0x0800 => DecodeIpv4(data),
        0x86DD => DecodeIpv6(data),
        _ => null,
    };

    private static TransportSegment? DecodeIp(ReadOnlySpan<byte> data) =>
        data.IsEmpty ? null : (data[0] >> 4) switch { 4 => DecodeIpv4(data), 6 => DecodeIpv6(data), _ => null };

    private static TransportSegment? DecodeIpv4(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || data[0] >> 4 != 4) return null;
        var headerLength = (data[0] & 0x0F) * 4;
        var totalLength = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        var fragment = BinaryPrimitives.ReadUInt16BigEndian(data[6..]);
        if ((fragment & 0x3FFF) != 0) return null; // more-fragments flag or a fragment offset
        // Some capture paths (TSO) report total length 0; fall back to the captured length.
        var end = totalLength >= headerLength && totalLength <= data.Length ? totalLength : data.Length;
        if (headerLength < 20 || end < headerLength) return null;
        var src = new IPAddress(data.Slice(12, 4));
        var dst = new IPAddress(data.Slice(16, 4));
        return DecodeTransport(data[9], src, dst, data[headerLength..end]);
    }

    private static TransportSegment? DecodeIpv6(ReadOnlySpan<byte> data)
    {
        if (data.Length < 40 || data[0] >> 4 != 6) return null;
        var payloadLength = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        var next = data[6];
        var src = new IPAddress(data.Slice(8, 16));
        var dst = new IPAddress(data.Slice(24, 16));
        var end = payloadLength > 0 && 40 + payloadLength <= data.Length ? 40 + payloadLength : data.Length;
        var offset = 40;
        while (next is 0 or 43 or 60) // hop-by-hop, routing, destination options
        {
            if (offset + 8 > end) return null;
            var len = (data[offset + 1] + 1) * 8;
            next = data[offset];
            offset += len;
        }
        if (next == 44) return null; // fragment
        return offset > end ? null : DecodeTransport(next, src, dst, data[offset..end]);
    }

    private static TransportSegment? DecodeTransport(byte protocol, IPAddress src, IPAddress dst, ReadOnlySpan<byte> data)
    {
        if (protocol == 6)
        {
            if (data.Length < 20) return null;
            var dataOffset = (data[12] >> 4) * 4;
            if (dataOffset < 20 || dataOffset > data.Length) return null;
            return new TransportSegment(
                new IPEndPoint(src, BinaryPrimitives.ReadUInt16BigEndian(data)),
                new IPEndPoint(dst, BinaryPrimitives.ReadUInt16BigEndian(data[2..])),
                true, data[dataOffset..].ToArray())
            {
                Sequence = BinaryPrimitives.ReadUInt32BigEndian(data[4..]),
                Acknowledgement = BinaryPrimitives.ReadUInt32BigEndian(data[8..]),
                Flags = (TcpFlags)(data[13] & 0x1F),
            };
        }
        if (protocol == 17)
        {
            if (data.Length < 8) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            var end = length >= 8 && length <= data.Length ? length : data.Length;
            return new TransportSegment(
                new IPEndPoint(src, BinaryPrimitives.ReadUInt16BigEndian(data)),
                new IPEndPoint(dst, BinaryPrimitives.ReadUInt16BigEndian(data[2..])),
                false, data[8..end].ToArray());
        }
        return null;
    }
}

/// <summary>Identifies one TCP connection: the client (master) and server (slave) ends.</summary>
public readonly record struct TcpConnectionId(IPEndPoint Client, IPEndPoint Server)
{
    public override string ToString() => $"{Client} → {Server}";
}

public abstract record TcpStreamEvent(TcpConnectionId Connection, long TimestampUs);

/// <summary>In-order payload bytes from one side of a connection.</summary>
public sealed record TcpStreamData(TcpConnectionId Connection, bool FromClient, byte[] Data, long TimestampUs) : TcpStreamEvent(Connection, TimestampUs);

/// <summary>Bytes the capture missed (dropped packets, or the capture started mid-stream after data was lost).</summary>
public sealed record TcpStreamGap(TcpConnectionId Connection, bool FromClient, long MissingBytes, long TimestampUs) : TcpStreamEvent(Connection, TimestampUs);

public sealed record TcpStreamOpened(TcpConnectionId Connection, long TimestampUs) : TcpStreamEvent(Connection, TimestampUs);

public sealed record TcpStreamClosed(TcpConnectionId Connection, string Reason, long TimestampUs) : TcpStreamEvent(Connection, TimestampUs);

/// <summary>
/// Puts captured TCP segments back into byte streams per connection and direction: orders by sequence
/// number, drops retransmitted bytes, waits briefly for missing segments and reports a gap when they
/// never arrive. The side whose port is a Modbus server port (502 unless set) is the server.
/// </summary>
public sealed class TcpReassembler(IReadOnlySet<int>? serverPorts = null)
{
    /// <summary>Out-of-order bytes held while waiting for a missing segment before giving up on it.</summary>
    public int MaxBufferedBytes { get; init; } = 64 * 1024;

    private readonly IReadOnlySet<int> _serverPorts = serverPorts ?? new HashSet<int> { 502 };
    private readonly Dictionary<TcpConnectionId, Connection> _connections = [];

    private sealed class Direction
    {
        public uint Next;
        public bool Started;
        public readonly SortedDictionary<uint, byte[]> Pending = new(Comparer<uint>.Create(CompareSeq));
        public int PendingBytes;
    }

    private sealed class Connection
    {
        public readonly Direction ToServer = new();
        public readonly Direction ToClient = new();
        public bool Closed;
        public long ClosedUs;
    }

    /// <summary>How long a closed connection is remembered (for the peer's last segments and retransmissions) before it is forgotten.</summary>
    public TimeSpan ClosedLinger { get; init; } = TimeSpan.FromSeconds(60);

    private long _lastPurgeUs;

    /// <summary>Connections being tracked, closed ones included until <see cref="ClosedLinger"/> has passed.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>True when the segment belongs to a Modbus connection (one end on a server port).</summary>
    public bool IsModbus(TransportSegment s) => s.IsTcp && (_serverPorts.Contains(s.Destination.Port) || _serverPorts.Contains(s.Source.Port));

    public IReadOnlyList<TcpStreamEvent> Add(TransportSegment segment, long timestampUs)
    {
        var events = new List<TcpStreamEvent>();
        if (!IsModbus(segment)) return events;
        var fromClient = _serverPorts.Contains(segment.Destination.Port) &&
                         !(_serverPorts.Contains(segment.Source.Port) && segment.Source.Port < segment.Destination.Port);
        var id = fromClient ? new TcpConnectionId(segment.Source, segment.Destination) : new TcpConnectionId(segment.Destination, segment.Source);

        if (!_connections.TryGetValue(id, out var conn) || (conn.Closed && segment.Flags.HasFlag(TcpFlags.Syn)))
        {
            conn = new Connection();
            _connections[id] = conn;
            events.Add(new TcpStreamOpened(id, timestampUs));
        }
        var dir = fromClient ? conn.ToServer : conn.ToClient;

        var seq = segment.Sequence;
        if (segment.Flags.HasFlag(TcpFlags.Syn))
        {
            dir.Next = seq + 1;
            dir.Started = true;
            seq++;
        }
        else if (!dir.Started)
        {
            dir.Next = seq; // capture started mid-connection: take the first segment as the start
            dir.Started = true;
        }

        if (segment.Payload.Length > 0)
        {
            var payload = segment.Payload;
            var behind = (int)(dir.Next - seq);
            if (CompareSeq(seq, dir.Next) < 0)
            {
                // Retransmission: keep only bytes we haven't had yet.
                if (behind >= payload.Length) payload = [];
                else { payload = payload[behind..]; seq = dir.Next; }
            }
            if (payload.Length > 0)
            {
                if (seq == dir.Next)
                {
                    events.Add(new TcpStreamData(id, fromClient, payload, timestampUs));
                    dir.Next = seq + (uint)payload.Length;
                    Drain(id, fromClient, dir, timestampUs, events);
                }
                else if (!dir.Pending.ContainsKey(seq))
                {
                    dir.Pending[seq] = payload;
                    dir.PendingBytes += payload.Length;
                    if (dir.PendingBytes > MaxBufferedBytes) SkipGap(id, fromClient, dir, timestampUs, events);
                }
            }
        }

        // The peer acknowledged bytes we never saw: they were sent and won't be retransmitted, so stop waiting.
        var other = fromClient ? conn.ToClient : conn.ToServer;
        if (segment.Flags.HasFlag(TcpFlags.Ack) && other.Started)
        {
            while (other.Pending.Count > 0 && CompareSeq(other.Pending.First().Key, segment.Acknowledgement) < 0 &&
                   CompareSeq(other.Pending.First().Key, other.Next) > 0)
            {
                var (first, _) = other.Pending.First();
                events.Add(new TcpStreamGap(id, !fromClient, (uint)(first - other.Next), timestampUs));
                other.Next = first;
                Drain(id, !fromClient, other, timestampUs, events);
            }
        }

        if (segment.Flags.HasFlag(TcpFlags.Rst) || segment.Flags.HasFlag(TcpFlags.Fin))
        {
            if (dir.Pending.Count > 0) SkipGap(id, fromClient, dir, timestampUs, events);
            if (!conn.Closed)
            {
                conn.Closed = true;
                conn.ClosedUs = timestampUs;
                events.Add(new TcpStreamClosed(id, segment.Flags.HasFlag(TcpFlags.Rst)
                    ? $"reset by the {(fromClient ? "client" : "server")}"
                    : $"closed by the {(fromClient ? "client" : "server")}", timestampUs));
            }
        }
        PurgeClosed(timestampUs);
        return events;
    }

    /// <summary>Forgets connections closed longer ago than <see cref="ClosedLinger"/>, so a long capture of short connections doesn't grow without limit.</summary>
    private void PurgeClosed(long nowUs)
    {
        var lingerUs = (long)ClosedLinger.TotalMicroseconds;
        if (nowUs - _lastPurgeUs < Math.Min(lingerUs, 10_000_000)) return;
        _lastPurgeUs = nowUs;
        foreach (var (id, conn) in _connections.ToList())
            if (conn.Closed && nowUs - conn.ClosedUs >= lingerUs && conn.ToServer.Pending.Count == 0 && conn.ToClient.Pending.Count == 0)
                _connections.Remove(id);
    }

    /// <summary>Gives up on missing segments everywhere (end of capture), reporting gaps and delivering what's buffered.</summary>
    public IReadOnlyList<TcpStreamEvent> Flush(long timestampUs)
    {
        var events = new List<TcpStreamEvent>();
        foreach (var (id, conn) in _connections)
        {
            if (conn.ToServer.Pending.Count > 0) SkipGap(id, true, conn.ToServer, timestampUs, events);
            if (conn.ToClient.Pending.Count > 0) SkipGap(id, false, conn.ToClient, timestampUs, events);
        }
        return events;
    }

    private static void Drain(TcpConnectionId id, bool fromClient, Direction dir, long ts, List<TcpStreamEvent> events)
    {
        while (dir.Pending.Count > 0)
        {
            var (seq, data) = dir.Pending.First();
            if (CompareSeq(seq, dir.Next) > 0) return;
            dir.Pending.Remove(seq);
            dir.PendingBytes -= data.Length;
            var behind = (int)(dir.Next - seq);
            if (behind >= data.Length) continue;
            var fresh = data[behind..];
            events.Add(new TcpStreamData(id, fromClient, fresh, ts));
            dir.Next += (uint)fresh.Length;
        }
    }

    private static void SkipGap(TcpConnectionId id, bool fromClient, Direction dir, long ts, List<TcpStreamEvent> events)
    {
        var (seq, _) = dir.Pending.First();
        events.Add(new TcpStreamGap(id, fromClient, (uint)(seq - dir.Next), ts));
        dir.Next = seq;
        Drain(id, fromClient, dir, ts, events);
        if (dir.Pending.Count > 0) SkipGap(id, fromClient, dir, ts, events);
    }

    /// <summary>Sequence-number order with 32-bit wrap-around (RFC 1982 serial arithmetic).</summary>
    private static int CompareSeq(uint a, uint b) => a == b ? 0 : (int)(a - b) < 0 ? -1 : 1;
}
