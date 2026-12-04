using System.Net;
using System.Text.Json;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>Rolling traffic log on disk with size and file-count limits (PLAN.md §3.10).</summary>
public sealed class TrafficLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mbtb-log-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Rolls_at_the_size_limit_and_keeps_only_the_newest_files()
    {
        var clock = new DateTime(2026, 12, 3, 10, 0, 0);
        var options = new RollingLogOptions { Folder = _dir, Prefix = "master", MaxFileBytes = 1024, MaxFiles = 3 };
        using (var log = new RollingLog(options, () => clock)) // the same time every call: names must still be unique
        {
            var line = new string('x', 98); // 100 bytes with CRLF
            for (var i = 0; i < 100; i++) log.WriteLine(line);
            Assert.Equal(100, log.LinesWritten);
            Assert.Equal(10, log.FilesStarted); // 10 lines per 1 KB file
            Assert.Equal(0, log.Errors);
        }
        var files = RollingLog.Files(options);
        Assert.Equal(3, files.Count);
        Assert.All(files, f => Assert.True(new FileInfo(f).Length <= 1024));
        Assert.Equal(["master-20261203-100000-007Z.jsonl", "master-20261203-100000-008Z.jsonl", "master-20261203-100000-009Z.jsonl"], files.Select(Path.GetFileName));

        // Another log's files in the same folder are left alone, and so are names from before UTC (no Z), which
        // would sort out of order in time zones ahead of UTC.
        string[] others = ["monitor-20200101-000000-000Z.jsonl", "master-notes.jsonl", "master-29991231-235959-999.jsonl"];
        foreach (var o in others) File.WriteAllText(Path.Combine(_dir, o), "x");
        using (var log = new RollingLog(options with { MaxFiles = 1 })) log.WriteLine("y");
        Assert.Single(RollingLog.Files(options));
        Assert.All(others, o => Assert.True(File.Exists(Path.Combine(_dir, o)), o));
    }

    [Fact]
    public void Files_are_named_in_utc_and_another_programs_open_file_isnt_pruned()
    {
        var options = new RollingLogOptions { Folder = _dir, Prefix = "master", MaxFiles = 1 };
        var before = DateTime.UtcNow.AddSeconds(-1).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        using (var log = new RollingLog(options))
        {
            log.WriteLine("x");
            var name = Path.GetFileName(log.CurrentFile)!;
            Assert.True(string.CompareOrdinal(name, $"master-{before}") > 0, name);
            Assert.EndsWith("Z.jsonl", name);
        }

        // Another program logging here with the same prefix still has its (older) file open.
        Directory.CreateDirectory(_dir);
        var theirs = Path.Combine(_dir, "master-20200101-000000-000Z.jsonl");
        using (var other = new FileStream(theirs, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            using (var log = new RollingLog(options)) log.WriteLine("y");
            Assert.True(File.Exists(theirs));
        }
        using (var log = new RollingLog(options)) log.WriteLine("z");
        Assert.False(File.Exists(theirs)); // closed now: pruned as the oldest

        // A viewer that only reads an old file doesn't keep it.
        var viewed = Path.Combine(_dir, "master-20200101-000000-001Z.jsonl");
        File.WriteAllText(viewed, "x");
        using (var viewer = new FileStream(viewed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            using (var log = new RollingLog(options)) log.WriteLine("v");
            Assert.False(File.Exists(viewed));
        }
    }

    [Fact]
    public void Bad_limits_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new RollingLog(new RollingLogOptions { Folder = _dir, MaxFileBytes = 10 }));
        Assert.Throws<ArgumentException>(() => new RollingLog(new RollingLogOptions { Folder = _dir, MaxFiles = 0 }));
    }

    private static List<JsonElement> Lines(string dir, string prefix) =>
        [.. RollingLog.Files(new RollingLogOptions { Folder = dir, Prefix = prefix })
            .SelectMany(File.ReadAllLines)
            .Select(l => JsonDocument.Parse(l).RootElement)];

    [Fact]
    public async Task Master_log_has_request_and_reply_lines_like_the_monitor_export()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(300) });
        using (var log = new RollingLog(new RollingLogOptions { Folder = _dir, Prefix = "master" }))
        using (new MasterTrafficLog(master, log, "plc"))
        {
            await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 2));
            await master.ExecuteAsync(9, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 2)); // nobody answers unit 9
        }
        var lines = Lines(_dir, "master");
        Assert.Equal(4, lines.Count);
        Assert.Equal(["Request", "Response"], lines.Take(2).Select(l => l.GetProperty("direction").GetString()));
        Assert.Equal("plc", lines[0].GetProperty("link").GetString());
        Assert.Equal("FC03 ReadHoldingRegisters 0 +2", lines[0].GetProperty("summary").GetString());
        Assert.Equal(1, lines[1].GetProperty("pairedWith").GetInt64());
        Assert.True(lines[1].GetProperty("replyMs").GetDouble() > 0);
        Assert.Equal("Event", lines[3].GetProperty("kind").GetString());
        Assert.StartsWith("Timeout", lines[3].GetProperty("summary").GetString());
        Assert.Equal(9, lines[3].GetProperty("unit").GetInt32());
    }

    [Fact]
    public void Monitor_log_holds_records_until_they_are_complete()
    {
        var monitor = new BusMonitor(new MonitorOptions { ReplyTimeout = TimeSpan.FromMilliseconds(100) });
        var log = new RollingLog(new RollingLogOptions { Folder = _dir, Prefix = "monitor" });
        var writer = new MonitorTrafficLog(monitor, log, hold: TimeSpan.FromHours(1));
        var request = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1).ToPdu();
        var t0 = CaptureClock.NowUs;
        monitor.AddFrame("COM1", "COM1", new ModbusFrame(FrameFormat.Rtu, 1, request, RtuAdu.Encode(1, request), t0), FrameDirection.Request, multiplexed: false);
        monitor.CheckIdle(t0 + 500_000); // the request is now unanswered
        Assert.Equal(0, log.LinesWritten); // held back

        writer.Dispose();
        log.Dispose();
        // The line carries the "no reply" issue the monitor added after the request was first seen.
        var line = Assert.Single(Lines(_dir, "monitor"));
        Assert.Equal("Request", line.GetProperty("direction").GetString());
        Assert.Contains("reply", line.GetProperty("issues")[0].GetString(), StringComparison.OrdinalIgnoreCase);
    }
}
