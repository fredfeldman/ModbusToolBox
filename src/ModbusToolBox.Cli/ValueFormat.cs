using System.Globalization;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Cli;

internal enum ValueFormat { U16, S16, Hex, Bin, U32, S32, F32, U64, S64, F64, Bcd, Ascii }

internal static class ValueFormats
{
    public static readonly string[] Names = ["u16", "s16", "hex", "bin", "u32", "s32", "f32", "u64", "s64", "f64", "bcd", "ascii"];
    public static readonly string[] WordOrderNames = ["abcd", "cdab", "badc", "dcba"];

    public static ValueFormat Parse(string name) => Enum.Parse<ValueFormat>(name, ignoreCase: true);

    public static WordOrder ParseWordOrder(string name) => name.ToLowerInvariant() switch
    {
        "cdab" => WordOrder.WordSwap,
        "badc" => WordOrder.ByteSwap,
        "dcba" => WordOrder.LittleEndian,
        _ => WordOrder.BigEndian,
    };

    /// <summary>Registers per value. ASCII is handled separately (count = registers).</summary>
    public static int Width(ValueFormat f) => f switch
    {
        ValueFormat.U32 or ValueFormat.S32 or ValueFormat.F32 => 2,
        ValueFormat.U64 or ValueFormat.S64 or ValueFormat.F64 => 4,
        _ => 1,
    };

    public static string Format(ReadOnlySpan<ushort> regs, ValueFormat f, WordOrder order)
    {
        var c = CultureInfo.InvariantCulture;
        return f switch
        {
            ValueFormat.U16 => regs[0].ToString(c),
            ValueFormat.S16 => RegisterConverter.ToInt16(regs[0]).ToString(c),
            ValueFormat.Hex => $"0x{regs[0]:X4}",
            ValueFormat.Bin => Convert.ToString(regs[0], 2).PadLeft(16, '0').Insert(8, " "),
            ValueFormat.U32 => RegisterConverter.ToUInt32(regs, order).ToString(c),
            ValueFormat.S32 => RegisterConverter.ToInt32(regs, order).ToString(c),
            ValueFormat.F32 => RegisterConverter.ToSingle(regs, order).ToString("G9", c),
            ValueFormat.U64 => RegisterConverter.ToUInt64(regs, order).ToString(c),
            ValueFormat.S64 => RegisterConverter.ToInt64(regs, order).ToString(c),
            ValueFormat.F64 => RegisterConverter.ToDouble(regs, order).ToString("G17", c),
            ValueFormat.Bcd => FormatBcd(regs[0]),
            _ => '"' + RegisterConverter.ToAsciiString(regs) + '"',
        };
    }

    /// <summary>Encodes one command-line value into registers.</summary>
    public static ushort[] Encode(string text, ValueFormat f, WordOrder order)
    {
        var c = CultureInfo.InvariantCulture;
        try
        {
            return f switch
            {
                ValueFormat.U16 or ValueFormat.Hex or ValueFormat.Bin => [Numbers.ParseUShort(text, "value")],
                ValueFormat.S16 => [RegisterConverter.FromInt16(checked((short)Numbers.Parse(text, "value")))],
                ValueFormat.U32 => RegisterConverter.FromUInt32(checked((uint)Numbers.Parse(text, "value")), order),
                ValueFormat.S32 => RegisterConverter.FromInt32(checked((int)Numbers.Parse(text, "value")), order),
                ValueFormat.F32 => RegisterConverter.FromSingle(float.Parse(text, c), order),
                ValueFormat.U64 => RegisterConverter.FromUInt64(ulong.Parse(text, c), order),
                ValueFormat.S64 => RegisterConverter.FromInt64(long.Parse(text, c), order),
                ValueFormat.F64 => RegisterConverter.FromDouble(double.Parse(text, c), order),
                ValueFormat.Bcd => [RegisterConverter.ToBcd((int)Numbers.Parse(text, "value"))],
                _ => RegisterConverter.FromAsciiString(text, (text.Length + 1) / 2),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw new UsageException($"Value '{text}' doesn't fit format {f.ToString().ToLowerInvariant()}.");
        }
    }

    public static bool ParseCoil(string text) => text.Trim().ToLowerInvariant() switch
    {
        "1" or "on" or "true" => true,
        "0" or "off" or "false" => false,
        _ => throw new UsageException($"Coil value '{text}' must be 1/0, on/off or true/false."),
    };

    private static string FormatBcd(ushort reg)
    {
        try { return RegisterConverter.FromBcd(reg).ToString(CultureInfo.InvariantCulture); }
        catch (FormatException) { return $"invalid BCD 0x{reg:X4}"; }
    }
}
