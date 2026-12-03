using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Monitoring;

/// <summary>
/// Saves monitor results as PCAPNG (for Wireshark), CSV (for spreadsheets) or JSON lines (the tool's own log).
/// </summary>
public static class MonitorExport
{
    /// <summary>Port Wireshark's Modbus dissectors use to tell requests (to 502) from replies (from 502).</summary>
    public const int ModbusPort = 502;

    /// <summary>Stand-in port for the master side of serial frames in exported PDUs.</summary>
    public const int MasterPort = 50000;

    /// <summary>
    /// Writes a PCAPNG file that Wireshark decodes without plugins or settings:
    /// <list type="bullet">
    /// <item>Captured TCP/UDP packets exactly as captured (Wireshark's Modbus/TCP dissector decodes port 502).</item>
    /// <item>Serial frames as Wireshark exported PDUs sent to its Modbus RTU dissector (<c>mbrtu</c>), with ports
    /// marking direction. ASCII frames go as their RTU equivalent (CRC computed); the original characters are in the
    /// packet comment.</item>
    /// <item>Proxied Modbus/TCP frames as exported PDUs for the Modbus/TCP dissector (<c>mbtcp</c>), with the real
    /// addresses. The server port is written as 502 so Wireshark recognises it; the real one is in the comment.</item>
    /// <item>Framing errors as raw data with the explanation in the comment.</item>
    /// </list>
    /// Issues the monitor found are added as packet comments.
    /// </summary>
    public static void WritePcapng(Stream stream, IEnumerable<MonitorRecord> records, IEnumerable<CapturedPacket>? packets = null, bool leaveOpen = false)
    {
        using var writer = new PcapngWriter(stream, leaveOpen: leaveOpen);
        var items = new List<(long Ts, int Order, CapturedPacket Packet)>();
        var order = 0;
        var hinted = new HashSet<int>();
        foreach (var p in packets ?? [])
            items.Add((p.TimestampUs, order++, WithPortHint(p, hinted)));
        foreach (var r in records)
            if (!r.FromCapturedPacket && ToPacket(r) is { } p)
                items.Add((r.TimestampUs, order++, p));
        foreach (var (_, _, packet) in items.OrderBy(i => i.Ts).ThenBy(i => i.Order))
            writer.Write(packet);
    }

    public static void WritePcapng(string path, IEnumerable<MonitorRecord> records, IEnumerable<CapturedPacket>? packets = null)
    {
        using var stream = File.Create(path);
        WritePcapng(stream, records, packets);
    }

    private const string InterfaceName = "Modbus Tool Box";

    /// <summary>
    /// Captured packets stay byte-for-byte, but Wireshark only treats port 502 as Modbus/TCP. For the first packet on
    /// any other server port, a comment says which preference to set.
    /// </summary>
    private static CapturedPacket WithPortHint(CapturedPacket p, HashSet<int> hinted)
    {
        if (PacketDecoder.Decode(p.LinkType, p.Data) is not { IsTcp: true } s) return p;
        if (s.Source.Port == ModbusPort || s.Destination.Port == ModbusPort) return p;
        var server = Math.Min(s.Source.Port, s.Destination.Port); // the client side is normally an ephemeral (high) port
        if (!hinted.Add(server)) return p;
        var hint = $"Modbus/TCP on port {server}: in Wireshark set Preferences › Protocols › Modbus/TCP › Modbus/TCP port to {server} " +
                   $"(tshark: -o mbtcp.tcp.port:{server}).";
        return p with { Comment = p.Comment is null ? hint : $"{p.Comment} {hint}" };
    }

    private static CapturedPacket? ToPacket(MonitorRecord r)
    {
        var comment = new StringBuilder();
        byte[] data;
        switch (r.Kind)
        {
            case MonitorRecordKind.Frame when r.Frame is { } f && f.Format == FrameFormat.Tcp:
            {
                var toServer = r.Direction != FrameDirection.Response;
                var src = r.Source;
                var dst = r.Destination;
                var serverPort = (toServer ? dst : src)?.Port;
                if (serverPort is not null && serverPort != ModbusPort)
                    comment.Append(CultureInfo.InvariantCulture, $"Server port {serverPort} written as {ModbusPort} so Wireshark's Modbus/TCP dissector decodes it. ");
                var srcPort = toServer ? src?.Port ?? MasterPort : ModbusPort;
                var dstPort = toServer ? ModbusPort : dst?.Port ?? MasterPort;
                data = ExportedPdu.Build("mbtcp", f.Raw, src?.Address ?? IPAddress.Loopback, dst?.Address ?? IPAddress.Loopback,
                    srcPort, dstPort, ExportedPdu.PortTypeTcp);
                break;
            }
            case MonitorRecordKind.Frame when r.Frame is { } f:
            {
                var rtu = f.Format == FrameFormat.Ascii ? RtuAdu.Encode(f.UnitId, f.Pdu) : f.Raw;
                if (f.Format == FrameFormat.Ascii)
                    comment.Append("ASCII ").Append(Encoding.ASCII.GetString(f.Raw).Replace("\r", "\\r").Replace("\n", "\\n"))
                           .Append(" (exported as its RTU equivalent with a computed CRC). ");
                (int? sp, int? dp) = r.Direction switch
                {
                    FrameDirection.Request => (MasterPort, ModbusPort),
                    FrameDirection.Response => (ModbusPort, MasterPort),
                    _ => ((int?)null, (int?)null),
                };
                data = ExportedPdu.Build("mbrtu", rtu, null, null, sp, dp, ExportedPdu.PortTypeUdp);
                break;
            }
            case MonitorRecordKind.FramingError:
                comment.Append(r.Summary).Append(' ');
                data = ExportedPdu.Build("data", r.Bytes, null, null, null, null, 0);
                break;
            default:
                return null; // connection events aren't packets
        }
        if (r.PairedSequence is { } pair) comment.Append(CultureInfo.InvariantCulture, $"Pairs with #{pair}. ");
        if (r.ReplyTimeMs is { } ms) comment.Append(CultureInfo.InvariantCulture, $"Reply after {ms:0.###} ms. ");
        foreach (var issue in r.Issues) comment.Append("Issue: ").Append(issue).Append(' ');
        return new CapturedPacket(LinkTypes.WiresharkUpperPdu, r.TimestampUs, data)
        {
            Comment = comment.Length > 0 ? $"#{r.Sequence} {r.Link}: {comment.ToString().TrimEnd()}" : null,
            InterfaceName = InterfaceName,
        };
    }

    public static readonly string[] CsvColumns =
        ["Sequence", "Time", "Link", "Kind", "Direction", "Unit", "Function", "TransactionId", "Summary", "ReplyMs", "PairedWith", "GapUs", "Issues", "Bytes"];

    public static void WriteCsv(TextWriter w, IEnumerable<MonitorRecord> records)
    {
        w.WriteLine(string.Join(',', CsvColumns));
        foreach (var r in records)
        {
            string[] cells =
            [
                r.Sequence.ToString(CultureInfo.InvariantCulture),
                r.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
                r.Link,
                r.Kind.ToString(),
                r.Kind == MonitorRecordKind.Frame ? r.Direction.ToString() : "",
                r.UnitId?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.FunctionCode?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.TransactionId?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.Summary,
                r.ReplyTimeMs?.ToString("0.###", CultureInfo.InvariantCulture) ?? "",
                r.PairedSequence?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.GapBeforeUs?.ToString(CultureInfo.InvariantCulture) ?? "",
                string.Join(" | ", r.Issues),
                r.BytesHex,
            ];
            w.WriteLine(string.Join(',', cells.Select(Csv)));
        }
    }

    private static string Csv(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // Keeps arrows and '+' readable in the log; it's a file, not HTML.
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The tool's own log: one JSON object per record.</summary>
    public static void WriteJsonLines(TextWriter w, IEnumerable<MonitorRecord> records)
    {
        foreach (var r in records) w.WriteLine(ToJsonLine(r));
    }

    /// <summary>One record as a line of the tool's log (also used by the rolling traffic log).</summary>
    public static string ToJsonLine(MonitorRecord r) => ToJsonLine(new Dictionary<string, object?>
            {
                ["seq"] = r.Sequence,
                ["time"] = r.Time.ToString("O", CultureInfo.InvariantCulture),
                ["timestampUs"] = r.TimestampUs,
                ["link"] = r.Link,
                ["kind"] = r.Kind.ToString(),
                ["format"] = r.Kind == MonitorRecordKind.Event ? null : r.Format.ToString(),
                ["direction"] = r.Kind == MonitorRecordKind.Frame ? r.Direction.ToString() : null,
                ["unit"] = r.UnitId,
                ["function"] = r.FunctionCode,
                ["transactionId"] = r.TransactionId,
                ["error"] = r.ErrorKind?.ToString(),
                ["summary"] = r.Summary,
                ["replyMs"] = r.ReplyTimeMs,
                ["pairedWith"] = r.PairedSequence,
                ["gapUs"] = r.GapBeforeUs,
                ["source"] = r.Source?.ToString(),
                ["destination"] = r.Destination?.ToString(),
                ["issues"] = r.Issues,
                ["bytes"] = Convert.ToHexString(r.Bytes),
            });

    /// <summary>A log line from named fields; null fields are left out.</summary>
    public static string ToJsonLine(IEnumerable<KeyValuePair<string, object?>> fields) =>
        JsonSerializer.Serialize(fields.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value), JsonOptions);

    /// <summary>Picks the format from the file extension: .pcapng/.pcap, .csv, or anything else as JSON lines.</summary>
    public static string Save(string path, IReadOnlyList<MonitorRecord> records, IEnumerable<CapturedPacket>? packets = null)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".pcapng" or ".pcap":
                WritePcapng(path, records, packets);
                return "PCAPNG";
            case ".csv":
                // With a BOM, Excel reads the file as UTF-8 (otherwise arrows and µ come out garbled).
                using (var w = new StreamWriter(path, false, new UTF8Encoding(true))) WriteCsv(w, records);
                return "CSV";
            default:
                using (var w = new StreamWriter(path, false, new UTF8Encoding(false))) WriteJsonLines(w, records);
                return "JSON lines";
        }
    }
}
