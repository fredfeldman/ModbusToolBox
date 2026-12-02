using System.Buffers.Binary;
using System.Net;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Tests.Monitoring;

/// <summary>Builds Ethernet/IP/TCP/UDP packets byte by byte, as a capture would contain them.</summary>
internal static class TestPackets
{
    public static readonly byte[] MacA = [0x02, 0, 0, 0, 0, 0x0A];
    public static readonly byte[] MacB = [0x02, 0, 0, 0, 0, 0x0B];

    public static byte[] Ethernet(byte[] ipPacket, ushort? vlan = null)
    {
        var v6 = ipPacket[0] >> 4 == 6;
        var header = new List<byte>(MacB.Concat(MacA));
        if (vlan is { } id) header.AddRange([0x81, 0x00, (byte)(id >> 8), (byte)id]);
        header.AddRange(v6 ? [0x86, 0xDD] : [0x08, 0x00]);
        return [.. header, .. ipPacket];
    }

    /// <summary>BSD loopback (DLT_NULL) header as Npcap's loopback adapter writes it: address family, little-endian.</summary>
    public static byte[] Null(byte[] ipPacket) => [(byte)(ipPacket[0] >> 4 == 6 ? 24 : 2), 0, 0, 0, .. ipPacket];

    public static byte[] Tcp(IPEndPoint src, IPEndPoint dst, uint seq, uint ack, TcpFlags flags, byte[] payload)
    {
        var tcp = new byte[20 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(tcp, (ushort)src.Port);
        BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(2), (ushort)dst.Port);
        BinaryPrimitives.WriteUInt32BigEndian(tcp.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(tcp.AsSpan(8), ack);
        tcp[12] = 5 << 4;
        tcp[13] = (byte)flags;
        BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(14), 65535);
        payload.CopyTo(tcp, 20);
        return Ip(src.Address, dst.Address, 6, tcp);
    }

    public static byte[] Udp(IPEndPoint src, IPEndPoint dst, byte[] payload)
    {
        var udp = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(udp, (ushort)src.Port);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(2), (ushort)dst.Port);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(4), (ushort)udp.Length);
        payload.CopyTo(udp, 8);
        return Ip(src.Address, dst.Address, 17, udp);
    }

    private static byte[] Ip(IPAddress src, IPAddress dst, byte protocol, byte[] payload)
    {
        if (src.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var v6 = new byte[40 + payload.Length];
            v6[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(v6.AsSpan(4), (ushort)payload.Length);
            v6[6] = protocol;
            v6[7] = 64;
            src.GetAddressBytes().CopyTo(v6, 8);
            dst.GetAddressBytes().CopyTo(v6, 24);
            payload.CopyTo(v6, 40);
            return v6;
        }
        var ip = new byte[20 + payload.Length];
        ip[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(2), (ushort)ip.Length);
        ip[6] = 0x40; // don't fragment
        ip[8] = 64;
        ip[9] = protocol;
        src.GetAddressBytes().CopyTo(ip, 12);
        dst.GetAddressBytes().CopyTo(ip, 16);
        payload.CopyTo(ip, 20);
        return ip;
    }
}

/// <summary>A TCP connection between a master and a slave, producing captured Ethernet packets with real sequence numbers.</summary>
internal sealed class TcpSession(IPEndPoint client, IPEndPoint server, long startUs = 1_700_000_000_000_000)
{
    private uint _clientSeq = 1000;
    private uint _serverSeq = 90000;
    public long Now = startUs;
    public readonly List<CapturedPacket> Packets = [];

    public IPEndPoint Client => client;
    public IPEndPoint Server => server;

    private CapturedPacket Add(byte[] ip, long stepUs)
    {
        Now += stepUs;
        var p = new CapturedPacket(LinkTypes.Ethernet, Now, TestPackets.Ethernet(ip));
        Packets.Add(p);
        return p;
    }

    public void Handshake()
    {
        Add(TestPackets.Tcp(client, server, _clientSeq++, 0, TcpFlags.Syn, []), 100);
        Add(TestPackets.Tcp(server, client, _serverSeq++, _clientSeq, TcpFlags.Syn | TcpFlags.Ack, []), 100);
        Add(TestPackets.Tcp(client, server, _clientSeq, _serverSeq, TcpFlags.Ack, []), 100);
    }

    /// <summary>Sends data from the client; returns the packet (callers can drop or reorder it).</summary>
    public CapturedPacket ClientSends(byte[] data, long stepUs = 1000)
    {
        var p = Add(TestPackets.Tcp(client, server, _clientSeq, _serverSeq, TcpFlags.Ack | TcpFlags.Psh, data), stepUs);
        _clientSeq += (uint)data.Length;
        return p;
    }

    public CapturedPacket ServerSends(byte[] data, long stepUs = 1000)
    {
        var p = Add(TestPackets.Tcp(server, client, _serverSeq, _clientSeq, TcpFlags.Ack | TcpFlags.Psh, data), stepUs);
        _serverSeq += (uint)data.Length;
        return p;
    }

    public void ClientCloses()
    {
        Add(TestPackets.Tcp(client, server, _clientSeq++, _serverSeq, TcpFlags.Fin | TcpFlags.Ack, []), 500);
    }
}

/// <summary>
/// Lays RTU frames on a simulated RS-485 line at a baud rate, then delivers the bytes the way an
/// interface would: one byte at a time with exact times, or in bursts like a USB adapter.
/// </summary>
internal static class SerialBus
{
    public readonly record struct WireByte(byte Value, long EndUs);

    /// <summary>Frames back to back; <paramref name="silenceBefore"/> gives the silence before frame i (µs).</summary>
    public static List<WireByte> Wire(IReadOnlyList<byte[]> frames, SerialTiming timing, Func<int, double> silenceBefore,
        long startUs = 1_700_000_000_000_000, Func<int, int, double>? pauseInside = null)
    {
        var wire = new List<WireByte>();
        double t = startUs;
        for (var i = 0; i < frames.Count; i++)
        {
            t += silenceBefore(i);
            for (var j = 0; j < frames[i].Length; j++)
            {
                if (pauseInside is not null) t += pauseInside(i, j);
                t += timing.CharacterTimeUs;
                wire.Add(new WireByte(frames[i][j], (long)Math.Round(t)));
            }
        }
        return wire;
    }

    /// <summary>A precise interface: each byte is timestamped as it ends.</summary>
    public static IEnumerable<(byte[] Data, long TimestampUs)> PerByte(List<WireByte> wire) =>
        wire.Select(b => (new[] { b.Value }, b.EndUs));

    /// <summary>A USB adapter: everything received since the last poll is delivered at the next poll tick.</summary>
    public static IEnumerable<(byte[] Data, long TimestampUs)> Bursts(List<WireByte> wire, long periodUs)
    {
        var i = 0;
        var tick = wire[0].EndUs - wire[0].EndUs % periodUs + periodUs;
        while (i < wire.Count)
        {
            var chunk = new List<byte>();
            while (i < wire.Count && wire[i].EndUs <= tick) chunk.Add(wire[i++].Value);
            if (chunk.Count > 0) yield return (chunk.ToArray(), tick);
            tick += periodUs;
        }
    }
}
