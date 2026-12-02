using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Cli;

/// <summary>Command-line wrappers around <see cref="Protocol.Data.ValueFormats"/> that report bad input as usage errors.</summary>
internal static class CliValues
{
    public static ushort[] Encode(string text, ValueFormat f, WordOrder order)
    {
        try
        {
            return ValueFormats.Encode(text, f, order);
        }
        catch (FormatException)
        {
            throw new UsageException($"Value '{text}' doesn't fit format {ValueFormats.Name(f)}.");
        }
    }

    public static bool ParseCoil(string text) => text.Trim().ToLowerInvariant() switch
    {
        "1" or "on" or "true" => true,
        "0" or "off" or "false" => false,
        _ => throw new UsageException($"Coil value '{text}' must be 1/0, on/off or true/false."),
    };
}
