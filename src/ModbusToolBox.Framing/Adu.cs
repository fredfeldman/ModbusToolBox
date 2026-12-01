using System.Text;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

/// <summary>RTU ADU: address, PDU, CRC-16 low byte first [MB-SL] (RTU framing).</summary>
public static class RtuAdu
{
    public static byte[] Encode(byte address, ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length is < 1 or > ModbusLimits.MaxPduLength)
            throw new ArgumentException($"PDU must be 1–{ModbusLimits.MaxPduLength} bytes.", nameof(pdu));
        var frame = new byte[pdu.Length + 3];
        frame[0] = address;
        pdu.CopyTo(frame.AsSpan(1));
        var crc = Crc16.Compute(frame.AsSpan(0, frame.Length - 2));
        frame[^2] = (byte)crc;
        frame[^1] = (byte)(crc >> 8);
        return frame;
    }

    /// <summary>Checks CRC and size. Returns null and an error message on failure.</summary>
    public static (byte Address, byte[] Pdu)? TryDecode(ReadOnlySpan<byte> frame, out string? error)
    {
        if (frame.Length < 4)
        {
            error = $"Frame is {frame.Length} bytes; an RTU frame is at least 4 (address, function, CRC).";
            return null;
        }
        if (frame.Length > ModbusLimits.MaxRtuAduLength)
        {
            error = $"Frame is {frame.Length} bytes; the RTU maximum is {ModbusLimits.MaxRtuAduLength}.";
            return null;
        }
        if (!Crc16.IsValid(frame))
        {
            var expected = Crc16.Compute(frame[..^2]);
            error = $"CRC mismatch: frame has {frame[^2]:X2} {frame[^1]:X2}, calculated {(byte)expected:X2} {(byte)(expected >> 8):X2}.";
            return null;
        }
        error = null;
        return (frame[0], frame[1..^2].ToArray());
    }
}

/// <summary>
/// ASCII ADU [MB-SL] (ASCII framing): ':' then address, PDU and LRC as uppercase hex pairs, then CR and
/// a line-feed character (LF by default; changeable with FC 08 sub-function 3).
/// </summary>
public static class AsciiAdu
{
    public const byte Start = (byte)':';
    public const byte CarriageReturn = (byte)'\r';
    public const byte DefaultLineFeed = (byte)'\n';

    public static byte[] Encode(byte address, ReadOnlySpan<byte> pdu, byte lineFeed = DefaultLineFeed)
    {
        if (pdu.Length is < 1 or > ModbusLimits.MaxPduLength)
            throw new ArgumentException($"PDU must be 1–{ModbusLimits.MaxPduLength} bytes.", nameof(pdu));
        var body = new byte[pdu.Length + 2];
        body[0] = address;
        pdu.CopyTo(body.AsSpan(1));
        body[^1] = Lrc.Compute(body.AsSpan(0, body.Length - 1));

        var sb = new StringBuilder(body.Length * 2 + 3);
        sb.Append(':');
        sb.Append(Convert.ToHexString(body));
        sb.Append('\r');
        sb.Append((char)lineFeed);
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>
    /// Decodes the characters between ':' and CR (exclusive). Returns the binary address+PDU with the LRC
    /// checked. <paramref name="lowercase"/> reports lowercase hex, which [MB-SL] doesn't allow.
    /// </summary>
    public static (byte Address, byte[] Pdu)? TryDecodeHex(ReadOnlySpan<byte> hexChars, out bool lowercase, out string? error)
    {
        lowercase = false;
        if (hexChars.Length % 2 != 0)
        {
            error = $"Odd number of hex characters ({hexChars.Length}).";
            return null;
        }
        var bytes = new byte[hexChars.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            var hi = HexValue(hexChars[2 * i], ref lowercase);
            var lo = HexValue(hexChars[2 * i + 1], ref lowercase);
            if (hi < 0 || lo < 0)
            {
                error = $"Non-hex character at position {2 * i + (hi < 0 ? 0 : 1)} (0x{hexChars[2 * i + (hi < 0 ? 0 : 1)]:X2}).";
                return null;
            }
            bytes[i] = (byte)((hi << 4) | lo);
        }
        if (bytes.Length < 3)
        {
            error = $"Frame holds {bytes.Length} bytes; an ASCII frame needs at least address, function and LRC.";
            return null;
        }
        var lrc = Lrc.Compute(bytes.AsSpan(0, bytes.Length - 1));
        if (lrc != bytes[^1])
        {
            error = $"LRC mismatch: frame has {bytes[^1]:X2}, calculated {lrc:X2}.";
            return null;
        }
        error = null;
        return (bytes[0], bytes[1..^1]);
    }

    private static int HexValue(byte c, ref bool lowercase)
    {
        if (c is >= (byte)'0' and <= (byte)'9') return c - '0';
        if (c is >= (byte)'A' and <= (byte)'F') return c - 'A' + 10;
        if (c is >= (byte)'a' and <= (byte)'f') { lowercase = true; return c - 'a' + 10; }
        return -1;
    }
}

/// <summary>
/// MBAP header [MB-TCP]: Transaction ID (2), Protocol ID (2, 0 = Modbus), Length (2, bytes that follow:
/// Unit ID + PDU), Unit ID (1). All big-endian.
/// </summary>
public readonly record struct MbapHeader(ushort TransactionId, ushort ProtocolId, ushort Length, byte UnitId)
{
    public const int Size = 7;
    public const ushort ModbusProtocolId = 0;

    /// <summary>[MB-TCP] recommends Unit ID 0xFF when addressing a TCP device directly (no serial device behind it).</summary>
    public const byte DirectUnitId = 0xFF;

    public static MbapHeader Read(ReadOnlySpan<byte> b) =>
        new((ushort)((b[0] << 8) | b[1]), (ushort)((b[2] << 8) | b[3]), (ushort)((b[4] << 8) | b[5]), b[6]);

    public void Write(Span<byte> b)
    {
        b[0] = (byte)(TransactionId >> 8); b[1] = (byte)TransactionId;
        b[2] = (byte)(ProtocolId >> 8); b[3] = (byte)ProtocolId;
        b[4] = (byte)(Length >> 8); b[5] = (byte)Length;
        b[6] = UnitId;
    }
}

public static class TcpAdu
{
    public static byte[] Encode(ushort transactionId, byte unitId, ReadOnlySpan<byte> pdu, ushort protocolId = MbapHeader.ModbusProtocolId)
    {
        if (pdu.Length is < 1 or > ModbusLimits.MaxPduLength)
            throw new ArgumentException($"PDU must be 1–{ModbusLimits.MaxPduLength} bytes.", nameof(pdu));
        var frame = new byte[MbapHeader.Size + pdu.Length];
        new MbapHeader(transactionId, protocolId, (ushort)(pdu.Length + 1), unitId).Write(frame);
        pdu.CopyTo(frame.AsSpan(MbapHeader.Size));
        return frame;
    }
}
