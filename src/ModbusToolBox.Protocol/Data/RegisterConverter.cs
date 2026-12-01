using System.Buffers.Binary;
using System.Text;

namespace ModbusToolBox.Protocol.Data;

/// <summary>
/// How a multi-register value is laid out. [MB-AP] §4.2 only fixes byte order inside one register
/// (big-endian); the order of registers for 32/64-bit values is vendor practice, so all four are offered.
/// Letters name bytes from most to least significant (A = MSB) in the order they appear on the wire.
/// </summary>
public enum WordOrder
{
    /// <summary>ABCD: high register first, high byte first.</summary>
    BigEndian,
    /// <summary>CDAB: low register first, high byte first (common "word swap").</summary>
    WordSwap,
    /// <summary>BADC: high register first, bytes swapped in each register.</summary>
    ByteSwap,
    /// <summary>DCBA: low register first, bytes swapped.</summary>
    LittleEndian,
}

/// <summary>Converts between registers and typed values.</summary>
public static class RegisterConverter
{
    // ---- 16-bit ----
    public static short ToInt16(ushort register) => unchecked((short)register);
    public static ushort FromInt16(short value) => unchecked((ushort)value);

    // ---- 32-bit ----
    public static uint ToUInt32(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        ToBigEndianBytes(Exactly(registers, 2), order, b);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    public static int ToInt32(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian) =>
        unchecked((int)ToUInt32(registers, order));

    /// <summary>IEEE 754 single precision.</summary>
    public static float ToSingle(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian) =>
        BitConverter.UInt32BitsToSingle(ToUInt32(registers, order));

    public static ushort[] FromUInt32(uint value, WordOrder order = WordOrder.BigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return FromBigEndianBytes(b, order);
    }

    public static ushort[] FromInt32(int value, WordOrder order = WordOrder.BigEndian) => FromUInt32(unchecked((uint)value), order);
    public static ushort[] FromSingle(float value, WordOrder order = WordOrder.BigEndian) => FromUInt32(BitConverter.SingleToUInt32Bits(value), order);

    // ---- 64-bit ----
    public static ulong ToUInt64(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        ToBigEndianBytes(Exactly(registers, 4), order, b);
        return BinaryPrimitives.ReadUInt64BigEndian(b);
    }

    public static long ToInt64(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian) =>
        unchecked((long)ToUInt64(registers, order));

    /// <summary>IEEE 754 double precision.</summary>
    public static double ToDouble(ReadOnlySpan<ushort> registers, WordOrder order = WordOrder.BigEndian) =>
        BitConverter.UInt64BitsToDouble(ToUInt64(registers, order));

    public static ushort[] FromUInt64(ulong value, WordOrder order = WordOrder.BigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, value);
        return FromBigEndianBytes(b, order);
    }

    public static ushort[] FromInt64(long value, WordOrder order = WordOrder.BigEndian) => FromUInt64(unchecked((ulong)value), order);
    public static ushort[] FromDouble(double value, WordOrder order = WordOrder.BigEndian) => FromUInt64(BitConverter.DoubleToUInt64Bits(value), order);

    // ---- Strings ----

    /// <summary>Two ASCII characters per register, high byte first unless <paramref name="swapBytes"/>. Stops at the first NUL.</summary>
    public static string ToAsciiString(ReadOnlySpan<ushort> registers, bool swapBytes = false)
    {
        var bytes = new byte[registers.Length * 2];
        for (var i = 0; i < registers.Length; i++)
        {
            var hi = (byte)(registers[i] >> 8);
            var lo = (byte)registers[i];
            bytes[2 * i] = swapBytes ? lo : hi;
            bytes[2 * i + 1] = swapBytes ? hi : lo;
        }
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }

    /// <summary>Packs text into <paramref name="registerCount"/> registers, padding with NUL; extra text is cut off.</summary>
    public static ushort[] FromAsciiString(string text, int registerCount, bool swapBytes = false)
    {
        var bytes = new byte[registerCount * 2];
        Encoding.ASCII.GetBytes(text.AsSpan(0, Math.Min(text.Length, bytes.Length)), bytes);
        var result = new ushort[registerCount];
        for (var i = 0; i < registerCount; i++)
        {
            var first = bytes[2 * i];
            var second = bytes[2 * i + 1];
            result[i] = swapBytes ? (ushort)((second << 8) | first) : (ushort)((first << 8) | second);
        }
        return result;
    }

    // ---- BCD ----

    /// <summary>Four packed BCD digits (0–9999). Throws if a nibble is above 9.</summary>
    public static int FromBcd(ushort register)
    {
        var value = 0;
        for (var shift = 12; shift >= 0; shift -= 4)
        {
            var digit = (register >> shift) & 0xF;
            if (digit > 9) throw new FormatException($"0x{register:X4} is not valid BCD.");
            value = value * 10 + digit;
        }
        return value;
    }

    public static ushort ToBcd(int value)
    {
        if (value is < 0 or > 9999) throw new ArgumentOutOfRangeException(nameof(value), "BCD register holds 0–9999.");
        var result = 0;
        for (var shift = 0; shift <= 12; shift += 4)
        {
            result |= (value % 10) << shift;
            value /= 10;
        }
        return (ushort)result;
    }

    // ---- Layout helpers ----

    /// <summary>Rearranges registers in <paramref name="order"/> into most-significant-first bytes.</summary>
    public static void ToBigEndianBytes(ReadOnlySpan<ushort> registers, WordOrder order, Span<byte> destination)
    {
        if (destination.Length != registers.Length * 2)
            throw new ArgumentException("Destination must be twice the register count.", nameof(destination));
        var reverseWords = order is WordOrder.WordSwap or WordOrder.LittleEndian;
        var swapBytes = order is WordOrder.ByteSwap or WordOrder.LittleEndian;
        var n = registers.Length;
        for (var i = 0; i < n; i++)
        {
            var reg = registers[reverseWords ? n - 1 - i : i];
            var hi = (byte)(reg >> 8);
            var lo = (byte)reg;
            destination[2 * i] = swapBytes ? lo : hi;
            destination[2 * i + 1] = swapBytes ? hi : lo;
        }
    }

    /// <summary>Inverse of <see cref="ToBigEndianBytes"/>.</summary>
    public static ushort[] FromBigEndianBytes(ReadOnlySpan<byte> bytes, WordOrder order)
    {
        if (bytes.Length % 2 != 0) throw new ArgumentException("Byte count must be even.", nameof(bytes));
        var reverseWords = order is WordOrder.WordSwap or WordOrder.LittleEndian;
        var swapBytes = order is WordOrder.ByteSwap or WordOrder.LittleEndian;
        var n = bytes.Length / 2;
        var result = new ushort[n];
        for (var i = 0; i < n; i++)
        {
            var hi = bytes[2 * i];
            var lo = bytes[2 * i + 1];
            var reg = swapBytes ? (ushort)((lo << 8) | hi) : (ushort)((hi << 8) | lo);
            result[reverseWords ? n - 1 - i : i] = reg;
        }
        return result;
    }

    private static ReadOnlySpan<ushort> Exactly(ReadOnlySpan<ushort> registers, int count) =>
        registers.Length == count
            ? registers
            : throw new ArgumentException($"Expected {count} registers, got {registers.Length}.", nameof(registers));
}
