namespace ModbusToolBox.Protocol.Tests;

internal static class Hex
{
    /// <summary>Parses "01 0013 0013" style hex (spaces ignored).</summary>
    public static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    public static string Of(byte[] bytes) => Convert.ToHexString(bytes);
}
