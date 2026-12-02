using System.Globalization;

namespace ModbusToolBox.Protocol.Data;

/// <summary>How register contents are shown or entered. Shared by the CLI and the app.</summary>
public enum ValueFormat { U16, S16, Hex, Bin, U32, S32, F32, U64, S64, F64, Bcd, Ascii }

/// <summary>One way of reading a set of registers (value converter, [MB-AP] §4.2 + vendor word orders).</summary>
public sealed record ValueInterpretation(ValueFormat Format, WordOrder? Order, string Value)
{
    public string FormatName => ValueFormats.Name(Format);
    public string OrderName => Order is { } o ? ValueFormats.WordOrderName(o) : "";
}

public static class ValueFormats
{
    public static readonly string[] Names = ["u16", "s16", "hex", "bin", "u32", "s32", "f32", "u64", "s64", "f64", "bcd", "ascii"];
    public static readonly string[] WordOrderNames = ["abcd", "cdab", "badc", "dcba"];

    public static ValueFormat Parse(string name) => Enum.Parse<ValueFormat>(name, ignoreCase: true);
    public static string Name(ValueFormat f) => f.ToString().ToLowerInvariant();

    public static WordOrder ParseWordOrder(string name) => name.ToLowerInvariant() switch
    {
        "cdab" => WordOrder.WordSwap,
        "badc" => WordOrder.ByteSwap,
        "dcba" => WordOrder.LittleEndian,
        _ => WordOrder.BigEndian,
    };

    public static string WordOrderName(WordOrder o) => WordOrderNames[(int)o];

    /// <summary>Registers per value. ASCII uses as many registers as it is given.</summary>
    public static int Width(ValueFormat f) => f switch
    {
        ValueFormat.U32 or ValueFormat.S32 or ValueFormat.F32 => 2,
        ValueFormat.U64 or ValueFormat.S64 or ValueFormat.F64 => 4,
        _ => 1,
    };

    public static bool UsesWordOrder(ValueFormat f) => Width(f) > 1;

    public static string Format(ReadOnlySpan<ushort> regs, ValueFormat f, WordOrder order = WordOrder.BigEndian)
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

    /// <summary>Encodes one typed value into registers. Throws <see cref="FormatException"/> when it doesn't fit.</summary>
    public static ushort[] Encode(string text, ValueFormat f, WordOrder order = WordOrder.BigEndian)
    {
        var c = CultureInfo.InvariantCulture;
        text = text.Trim();
        try
        {
            return f switch
            {
                ValueFormat.U16 or ValueFormat.Hex => [checked((ushort)ParseInteger(text))],
                ValueFormat.Bin => [Convert.ToUInt16(text.Replace(" ", "").Replace("_", "").Replace("0b", ""), 2)],
                ValueFormat.S16 => [RegisterConverter.FromInt16(checked((short)ParseInteger(text)))],
                ValueFormat.U32 => RegisterConverter.FromUInt32(checked((uint)ParseInteger(text)), order),
                ValueFormat.S32 => RegisterConverter.FromInt32(checked((int)ParseInteger(text)), order),
                ValueFormat.F32 => RegisterConverter.FromSingle(float.Parse(text, c), order),
                ValueFormat.U64 => RegisterConverter.FromUInt64(ulong.Parse(text, c), order),
                ValueFormat.S64 => RegisterConverter.FromInt64(long.Parse(text, c), order),
                ValueFormat.F64 => RegisterConverter.FromDouble(double.Parse(text, c), order),
                ValueFormat.Bcd => [RegisterConverter.ToBcd(checked((int)ParseInteger(text)))],
                _ => RegisterConverter.FromAsciiString(text.Trim('"'), (text.Trim('"').Length + 1) / 2),
            };
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException or ArgumentException)
        {
            throw new FormatException($"Value '{text}' doesn't fit format {Name(f)}.", ex);
        }
    }

    /// <summary>Decimal (with sign) or 0x-prefixed hex. Underscores are ignored.</summary>
    public static long ParseInteger(string text)
    {
        var t = text.Trim().Replace("_", "");
        var ok = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(t[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            : long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
        return ok ? v : throw new FormatException($"'{text}' is not a number.");
    }

    /// <summary>
    /// Every reading of the registers at once: each 16-bit format of the first register, each 32/64-bit
    /// format in all four word orders when there are enough registers, and the ASCII text of all of them.
    /// </summary>
    public static IReadOnlyList<ValueInterpretation> Interpret(ReadOnlySpan<ushort> regs)
    {
        var list = new List<ValueInterpretation>();
        if (regs.IsEmpty) return list;
        foreach (var f in Enum.GetValues<ValueFormat>())
        {
            if (f == ValueFormat.Ascii)
            {
                list.Add(new(f, null, Format(regs, f)));
                continue;
            }
            var width = Width(f);
            if (regs.Length < width) continue;
            if (width == 1)
            {
                list.Add(new(f, null, Format(regs[..1], f)));
                continue;
            }
            foreach (var order in Enum.GetValues<WordOrder>())
                list.Add(new(f, order, Format(regs[..width], f, order)));
        }
        return list;
    }

    /// <summary>Parses register text such as "0x1234 5678", "1234,5678" or "12 34 56 78" (hex bytes when every token is 2 digits).</summary>
    public static ushort[] ParseRegisters(string text)
    {
        var tokens = text.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return [];
        if (tokens.Length % 2 == 0 && tokens.All(t => t.Length == 2 && t.All(Uri.IsHexDigit)))
            return [.. tokens.Chunk(2).Select(p => (ushort)((Convert.ToByte(p[0], 16) << 8) | Convert.ToByte(p[1], 16)))];
        return [.. tokens.Select(t =>
        {
            var hex = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t;
            if (hex.Length == 4 && hex.All(Uri.IsHexDigit))
                return Convert.ToUInt16(hex, 16);
            throw new FormatException($"'{t}' is not a 4-digit hex register.");
        })];
    }

    private static string FormatBcd(ushort reg)
    {
        try { return RegisterConverter.FromBcd(reg).ToString(CultureInfo.InvariantCulture); }
        catch (FormatException) { return $"invalid BCD 0x{reg:X4}"; }
    }
}
