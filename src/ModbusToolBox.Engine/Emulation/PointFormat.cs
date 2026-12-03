using System.Globalization;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>How a point's engineering value is shown: enum label, number with unit, named bits.</summary>
public static class PointFormat
{
    /// <summary>"Running (1)" for an enum value, else the number with its unit, e.g. "230.5 V".</summary>
    public static string Show(PointDefinition p, double v)
    {
        if (double.IsNaN(v)) return "invalid";
        if (p.Enum?.TryGetValue(v.ToString(CultureInfo.InvariantCulture), out var label) == true) return $"{label} ({v.ToString(CultureInfo.InvariantCulture)})";
        var text = Number(v);
        return p.Unit is { Length: > 0 } u ? $"{text} {u}" : text;
    }

    /// <summary><see cref="Show"/> plus the names of the bits that are set, e.g. "9 [Overtemperature, Fault]".</summary>
    public static string Describe(PointDefinition p, double v)
    {
        var text = Show(p, v);
        if (p.Bits is not { Count: > 0 } bits || double.IsNaN(v) || v < 0 || v != Math.Floor(v) || v > ulong.MaxValue) return text;
        var raw = (ulong)((v - p.Offset) / (p.Scale == 0 ? 1 : p.Scale));
        var set = bits.Where(b => b.Value is >= 0 and < 64 && (raw >> b.Value & 1) == 1).OrderBy(b => b.Value).Select(b => b.Key).ToList();
        return set.Count == 0 ? text : $"{text} [{string.Join(", ", set)}]";
    }

    public static string Number(double v) =>
        v.ToString(Math.Abs(v) >= 1e6 || v == Math.Round(v) ? "R" : "0.######", CultureInfo.InvariantCulture);
}
