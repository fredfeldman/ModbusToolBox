namespace ModbusToolBox.Framing;

/// <summary>
/// CRC-16 for RTU frames [MB-SL] (CRC generation): polynomial 0xA001 (reflected 0x8005),
/// initial value 0xFFFF, no final XOR. Sent low byte first.
/// </summary>
public static class Crc16
{
    private static readonly ushort[] Table = BuildTable();

    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
            crc = (ushort)((crc >> 8) ^ Table[(crc ^ b) & 0xFF]);
        return crc;
    }

    /// <summary>True when the last two bytes are the CRC of the rest (low byte first).</summary>
    public static bool IsValid(ReadOnlySpan<byte> frameWithCrc)
    {
        if (frameWithCrc.Length < 3) return false;
        var crc = Compute(frameWithCrc[..^2]);
        return frameWithCrc[^2] == (byte)crc && frameWithCrc[^1] == (byte)(crc >> 8);
    }

    private static ushort[] BuildTable()
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)i;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
            table[i] = crc;
        }
        return table;
    }
}

/// <summary>
/// LRC for ASCII frames [MB-SL] (LRC generation): two's complement of the 8-bit sum of the
/// address and PDU bytes (before hex encoding).
/// </summary>
public static class Lrc
{
    public static byte Compute(ReadOnlySpan<byte> data)
    {
        byte sum = 0;
        foreach (var b in data) sum = unchecked((byte)(sum + b));
        return unchecked((byte)-sum);
    }
}
