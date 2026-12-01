namespace ModbusToolBox.Protocol;

/// <summary>Big-endian writer for PDU fields ([MB-AP] §4.2: big-endian for addresses and data items).</summary>
internal sealed class PduWriter
{
    private readonly List<byte> _bytes = new(ModbusLimits.MaxPduLength);

    public int Length => _bytes.Count;

    public PduWriter Byte(byte value) { _bytes.Add(value); return this; }

    public PduWriter UInt16(ushort value)
    {
        _bytes.Add((byte)(value >> 8));
        _bytes.Add((byte)value);
        return this;
    }

    public PduWriter Bytes(ReadOnlySpan<byte> values)
    {
        foreach (var b in values) _bytes.Add(b);
        return this;
    }

    public PduWriter Registers(ReadOnlySpan<ushort> values)
    {
        foreach (var v in values) UInt16(v);
        return this;
    }

    public byte[] ToArray() => _bytes.ToArray();
}

/// <summary>Big-endian reader; throws <see cref="ModbusFormatException"/> on short or over-long data.</summary>
internal ref struct PduReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos;

    public readonly int Remaining => _data.Length - _pos;
    public readonly int Position => _pos;

    public byte Byte()
    {
        Require(1);
        return _data[_pos++];
    }

    public ushort UInt16()
    {
        Require(2);
        var v = (ushort)((_data[_pos] << 8) | _data[_pos + 1]);
        _pos += 2;
        return v;
    }

    public ReadOnlySpan<byte> Bytes(int count)
    {
        Require(count);
        var s = _data.Slice(_pos, count);
        _pos += count;
        return s;
    }

    public ushort[] Registers(int count)
    {
        var result = new ushort[count];
        for (var i = 0; i < count; i++) result[i] = UInt16();
        return result;
    }

    public readonly void End()
    {
        if (_pos != _data.Length)
            throw new ModbusFormatException($"PDU has {_data.Length - _pos} unexpected trailing byte(s).");
    }

    private readonly void Require(int count)
    {
        if (_data.Length - _pos < count)
            throw new ModbusFormatException($"PDU too short: needed {count} more byte(s) at offset {_pos}, have {_data.Length - _pos}.");
    }
}

/// <summary>Coil/discrete-input bit packing: first bit in the LSB of the first byte [MB-AP] §6.1.</summary>
public static class BitPacking
{
    public static int ByteCount(int bitCount) => (bitCount + 7) / 8;

    public static byte[] Pack(ReadOnlySpan<bool> bits)
    {
        var bytes = new byte[ByteCount(bits.Length)];
        for (var i = 0; i < bits.Length; i++)
            if (bits[i]) bytes[i / 8] |= (byte)(1 << (i % 8));
        return bytes;
    }

    public static bool[] Unpack(ReadOnlySpan<byte> bytes, int bitCount)
    {
        if (bitCount > bytes.Length * 8)
            throw new ArgumentOutOfRangeException(nameof(bitCount), "More bits requested than the bytes hold.");
        var bits = new bool[bitCount];
        for (var i = 0; i < bitCount; i++)
            bits[i] = (bytes[i / 8] & (1 << (i % 8))) != 0;
        return bits;
    }
}
