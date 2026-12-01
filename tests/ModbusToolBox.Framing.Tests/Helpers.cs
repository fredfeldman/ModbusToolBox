namespace ModbusToolBox.Framing.Tests;

internal static class Hex
{
    public static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
    public static string Of(byte[] bytes) => Convert.ToHexString(bytes);
}

internal static class ParserExtensions
{
    /// <summary>Feeds one byte at a time, then flushes; returns every event.</summary>
    public static List<FramingEvent> FeedBytewise(this IFrameParser parser, byte[] data)
    {
        var events = new List<FramingEvent>();
        for (var i = 0; i < data.Length; i++)
            events.AddRange(parser.Feed(data.AsSpan(i, 1), i));
        events.AddRange(parser.Flush(data.Length));
        return events;
    }

    public static List<FramingEvent> FeedAll(this IFrameParser parser, byte[] data)
    {
        var events = new List<FramingEvent>(parser.Feed(data, 0));
        events.AddRange(parser.Flush(0));
        return events;
    }

    public static List<ModbusFrame> Frames(this IEnumerable<FramingEvent> events) =>
        events.OfType<FrameReceived>().Select(e => e.Frame).ToList();

    public static List<FramingError> Errors(this IEnumerable<FramingEvent> events) =>
        events.OfType<FramingError>().ToList();
}
