using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Tests.Monitoring;

public sealed class ExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mbtb-export-{Guid.NewGuid():N}");

    public ExportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static readonly IPEndPoint Client = new(IPAddress.Parse("10.1.1.5"), 49200);
    private static readonly IPEndPoint Server = new(IPAddress.Parse("10.1.1.9"), 1502);
    private const long T0 = 1_700_000_000_000_000;

    private static byte[] Rtu(byte unit, string pdu) => RtuAdu.Encode(unit, Convert.FromHexString(pdu));
    private static byte[] Ascii(byte unit, string pdu) => AsciiAdu.Encode(unit, Convert.FromHexString(pdu));

    /// <summary>RTU and ASCII lines plus a Modbus/TCP connection on a non-standard port, all in one monitor.</summary>
    private static BusMonitor MixedSession()
    {
        var m = new BusMonitor();
        m.FeedSerialAs("COM1", FrameFormat.Rtu, Rtu(1, "0300000002"), T0 + 1_000);
        m.FeedSerialAs("COM1", FrameFormat.Rtu, Rtu(1, "030400010002"), T0 + 20_000);
        var bad = Rtu(2, "0300000001");
        bad[^1] ^= 0xFF;
        m.FeedSerialAs("COM1", FrameFormat.Rtu, bad, T0 + 40_000);
        m.FeedSerialAs("COM2", FrameFormat.Ascii, Ascii(7, "0600010005"), T0 + 60_000);
        m.FeedSerialAs("COM2", FrameFormat.Ascii, Ascii(7, "0600010005"), T0 + 80_000);
        var id = new TcpConnectionId(Client, Server);
        m.TcpOpened(id, T0 + 90_000, fromCapturedPacket: false);
        m.FeedTcp(id, true, TcpAdu.Encode(11, 1, Convert.FromHexString("0400000001")), T0 + 100_000, fromCapturedPacket: false);
        m.FeedTcp(id, false, TcpAdu.Encode(11, 1, Convert.FromHexString("84 02".Replace(" ", ""))), T0 + 104_500, fromCapturedPacket: false);
        m.Flush(T0 + 200_000);
        return m;
    }

    [Fact]
    public void Pcapng_export_reads_back_to_the_same_frames_and_pairs()
    {
        var original = MixedSession();
        var path = Path.Combine(_dir, "mixed.pcapng");
        Assert.Equal("PCAPNG", MonitorExport.Save(path, original.Records));

        var packets = CaptureFileReader.ReadAll(path);
        Assert.All(packets, p => Assert.Equal(LinkTypes.WiresharkUpperPdu, p.LinkType));
        Assert.Contains(packets, p => ExportedPdu.TryParse(p.Data)?.Dissector == "mbrtu");
        Assert.Contains(packets, p => ExportedPdu.TryParse(p.Data)?.Dissector == "mbtcp");
        Assert.Contains(packets, p => p.Comment?.Contains("Server port 1502 written as 502") == true);
        Assert.Contains(packets, p => p.Comment?.Contains("CrcError: CRC mismatch") == true);

        var reread = new BusMonitor();
        PacketAnalyzer.AnalyzeFile(path, reread);
        var a = original.Records.Where(r => r.Kind == MonitorRecordKind.Frame).OrderBy(r => r.TimestampUs).ToList();
        var b = reread.Records.Where(r => r.Kind == MonitorRecordKind.Frame).OrderBy(r => r.TimestampUs).ToList();
        Assert.Equal(a.Count, b.Count);
        for (var i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Format, b[i].Format);
            Assert.Equal(a[i].Bytes, b[i].Bytes); // ASCII comes back as ASCII, not the RTU it was carried in
            Assert.Equal(a[i].Direction, b[i].Direction);
            if (a[i].Format != FrameFormat.Tcp) Assert.Equal(a[i].Link, b[i].Link);
            Assert.Equal(a[i].TimestampUs, b[i].TimestampUs);
            Assert.Equal(a[i].PairedSequence is null, b[i].PairedSequence is null);
            Assert.Equal(a[i].ReplyTimeMs, b[i].ReplyTimeMs);
        }
        Assert.Equal(original.Statistics.FramingErrors, reread.Statistics.FramingErrors);
        Assert.Equal(4.5, b.Last().ReplyTimeMs);
    }

    [Fact]
    public void Raw_capture_is_written_back_with_a_port_hint()
    {
        var s = new TcpSession(Client, Server, T0);
        s.Handshake();
        s.ClientSends(TcpAdu.Encode(1, 1, Convert.FromHexString("0300000001")));
        s.ServerSends(TcpAdu.Encode(1, 1, Convert.FromHexString("03020005")));
        var monitor = new BusMonitor();
        var analyzer = new PacketAnalyzer(monitor, new HashSet<int> { 1502 });
        foreach (var p in s.Packets) analyzer.Add(p);
        analyzer.Finish();

        var path = Path.Combine(_dir, "raw.pcapng");
        MonitorExport.Save(path, monitor.Records, analyzer.KeptPackets);
        var back = CaptureFileReader.ReadAll(path);
        Assert.Equal(s.Packets.Count, back.Count);
        Assert.Equal(s.Packets.Select(p => p.Data), back.Select(p => p.Data));
        Assert.Contains("mbtcp.tcp.port:1502", back[0].Comment);
        Assert.Single(back, p => p.Comment?.Contains("tcp.port") == true);
    }

    [Fact]
    public void Csv_and_json_lines()
    {
        var m = MixedSession();
        var csvPath = Path.Combine(_dir, "log.csv");
        Assert.Equal("CSV", MonitorExport.Save(csvPath, m.Records));
        var csv = File.ReadAllText(csvPath, Encoding.UTF8);
        var lines = csv.TrimEnd().Split("\r\n");
        Assert.Equal(string.Join(",", MonitorExport.CsvColumns), lines[0].TrimStart('\uFEFF'));
        Assert.Equal(m.Records.Count + 1, lines.Length);
        Assert.Contains(lines, l => l.Contains("CrcError") || l.Contains("CRC mismatch"));
        Assert.Equal(0xEF, File.ReadAllBytes(csvPath)[0]); // BOM so Excel reads UTF-8

        var jsonPath = Path.Combine(_dir, "log.jsonl");
        MonitorExport.Save(jsonPath, m.Records);
        var records = File.ReadAllLines(jsonPath).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(m.Records.Count, records.Count);
        Assert.Contains("→", File.ReadAllText(jsonPath)); // not escaped as \u2192
        var reply = records.Single(r => r.GetProperty("seq").GetInt64() == 2);
        Assert.Equal(1, reply.GetProperty("pairedWith").GetInt64());
    }

    private const string TShark = @"C:\Program Files\Wireshark\tshark.exe";

    /// <summary>
    /// M5 exit criterion: files open in Wireshark. Runs only where Wireshark is installed, with an empty
    /// configuration folder so the user's own profile (disabled protocols, preferences) doesn't matter.
    /// </summary>
    [Fact]
    public async Task Wireshark_decodes_the_export()
    {
        if (!File.Exists(TShark)) return;
        var path = Path.Combine(_dir, "ws.pcapng");
        MonitorExport.Save(path, MixedSession().Records);

        var config = Path.Combine(_dir, "wsconfig");
        Directory.CreateDirectory(config);
        var psi = new ProcessStartInfo(TShark)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-r", path, "-T", "fields", "-e", "_ws.col.Protocol", "-e", "modbus.func_code", "-e", "modbus.reference_num" })
            psi.ArgumentList.Add(arg);
        psi.Environment["WIRESHARK_CONFIG_DIR"] = config;
        using var p = Process.Start(psi)!;
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);

        var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t')).ToList();
        Assert.True(rows.Count >= 7, output);
        Assert.Equal(["Modbus/TCP", "Modbus/TCP"], rows.Where(r => r[0] == "Modbus/TCP").Select(r => r[0]));
        Assert.Equal(4, rows.Count(r => r[0] == "Modbus RTU" && r[1].Length > 0));
        Assert.Contains(rows, r => r[1] == "4" && r[0] == "Modbus/TCP");
    }
}
