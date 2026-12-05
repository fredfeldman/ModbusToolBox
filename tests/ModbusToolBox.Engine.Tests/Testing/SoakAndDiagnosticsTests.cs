using System.Net;
using System.Xml.Linq;
using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests.Testing;

public sealed class SoakAndDiagnosticsTests
{
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(150) };
    private static readonly ReadRegistersRequest Read = new(FunctionCode.ReadHoldingRegisters, 0, 4);

    [Fact]
    public async Task Soak_passes_a_healthy_link_with_statistics_and_histogram()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        var snapshots = new List<LinkStatisticsSnapshot>();
        var report = await SoakTest.RunAsync(rig.Master, new SoakOptions
        {
            Requests = [SoakRequest.Parse("holding:0:10", 1), SoakRequest.Parse("coils:0:16", 1)],
            Count = 200,
            MaxP99Ms = 100,
            FailOnExceptions = true,
            ProgressInterval = TimeSpan.Zero,
        }, snapshots.Add);

        Assert.True(report.Success, string.Join("\n", report.Cases.Select(c => c.ToString()).Concat(report.Notes)));
        Assert.Equal(3, report.Cases.Count);
        Assert.Equal(200, snapshots.Count);
        var last = snapshots[^1];
        Assert.Equal((200L, 200L, 0L), (last.Requests, last.Successes, last.Timeouts));
        Assert.Equal(100, last.SuccessRate);
        Assert.Equal(200, last.Histogram.Sum(b => b.Count));
        Assert.True(last.MinMs <= last.P50Ms && last.P50Ms <= last.P99Ms && last.P99Ms <= last.MaxMs);
        Assert.Equal(26, last.Values.Count); // 10 registers + 16 coils
        Assert.Contains(report.Sections, s => s.Title == "Reply time histogram");
        Assert.Contains(report.Notes, n => n.Contains("Link healthy"));
        Assert.Contains(report.Notes, n => n.StartsWith("Requests: unit 1 FC 03 0×10; unit 1 FC 01 0×16"));
    }

    [Fact]
    public async Task Soak_fails_on_lost_replies_and_explains()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        rig.Sim.Faults.Add(FaultRule.Parse("drop,every=5"));
        rig.Sim.Faults.Add(FaultRule.Parse("exception=6,every=7"));
        var report = await SoakTest.RunAsync(rig.Master, new SoakOptions { Count = 70 });

        var rate = Assert.Single(report.Cases);
        Assert.Equal(TestStatus.Failed, rate.Status);
        Assert.StartsWith("80% of 70 requests answered", rate.Message);
        var errors = report.Sections.Single(s => s.Title == "Errors by type");
        Assert.Contains(errors.Rows, r => r[0] == "Timeouts" && r[1] == "14");
        Assert.Contains(errors.Rows, r => r[0] == "Exception 06 ServerDeviceBusy" && r[1] == "8");
        Assert.Contains(report.Notes, n => n.Contains("Intermittent timeouts (20%)"));
        Assert.Contains(report.Notes, n => n.Contains("The device is busy"));
        Assert.Contains("<failure", report.ToJUnitXml());
    }

    [Fact]
    public async Task Cancelling_a_soak_still_reports()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        using var cts = new CancellationTokenSource(400);
        var report = await SoakTest.RunAsync(rig.Master, new SoakOptions { Interval = TimeSpan.FromMilliseconds(20) }, ct: cts.Token);
        Assert.True(report.Success);
        Assert.Contains(report.Notes, n => n.StartsWith("Stopped by the user"));
    }

    [Theory]
    [InlineData(5, "00:00:05")]
    [InlineData(2 * 3600 + 10 * 60, "02:10:00")]
    [InlineData(50 * 3600 + 10 * 60 + 7, "50:10:07")] // a weekend soak: hours aren't counted modulo 24
    public void Soak_durations_count_every_hour(int seconds, string expected) =>
        Assert.Equal(expected, SoakTest.FormatDuration(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData("holding:0:10", FunctionCode.ReadHoldingRegisters, 0, 10)]
    [InlineData("input:0x10", FunctionCode.ReadInputRegisters, 16, 1)]
    [InlineData("discrete:5:2000", FunctionCode.ReadDiscreteInputs, 5, 2000)]
    public void Soak_request_parsing(string text, FunctionCode fc, int start, int count)
    {
        var r = SoakRequest.Parse(text, 3);
        Assert.Equal(3, r.Unit);
        Assert.Equal(fc, r.Request.Function);
        var (s, q) = r.Request switch { ReadRegistersRequest x => (x.StartAddress, x.Quantity), ReadBitsRequest b => (b.StartAddress, b.Quantity), _ => default };
        Assert.Equal((start, count), (s, q));
    }

    [Theory]
    [InlineData("holding")]
    [InlineData("holding:x")]
    [InlineData("holding:0:126")]
    [InlineData("hold:0")]
    public void Bad_soak_requests(string text) => Assert.Throws<FormatException>(() => SoakRequest.Parse(text, 1));

    // ---------------- statistics and hints ----------------

    private static async Task<(LinkStatisticsSnapshot Stats, IReadOnlyList<FaultHint> Hints)> Poll(
        Link link, FramingMode framing, string? fault, byte unit = 1, int n = 20, MasterOptions? options = null)
    {
        await using var rig = await SimulatorIntegrationTests.Start(link, framing, options ?? Fast);
        if (fault is not null) rig.Sim.Faults.Add(FaultRule.Parse(fault));
        var stats = new LinkStatistics();
        using (stats.Attach(rig.Master))
            for (var i = 0; i < n; i++) await rig.Master.ExecuteAsync(unit, Read);
        var s = stats.Snapshot();
        return (s, FaultHints.Analyse(s, LinkContext.For(rig.Master, 115200)));
    }

    [Fact]
    public async Task Crc_errors_on_serial_point_at_wiring()
    {
        var (s, hints) = await Poll(Link.Serial, FramingMode.Rtu, "crc,every=4");
        Assert.Equal(5, s.ChecksumErrors);
        Assert.Equal(5, s.Timeouts);
        var h = Assert.Single(hints, x => x.Title.StartsWith("CRC/LRC errors on 25%"));
        Assert.Equal(HintSeverity.Warning, h.Severity);
        Assert.Contains("termination", h.Advice);
        Assert.Contains("lower baud rate than 115200", h.Advice);
    }

    [Fact]
    public async Task Total_silence_on_serial_points_at_settings_and_polarity()
    {
        var (s, hints) = await Poll(Link.Serial, FramingMode.Rtu, null, unit: 9, n: 10);
        Assert.Equal(10, s.Timeouts);
        Assert.Equal(0, s.SuccessRate);
        Assert.Contains(hints, h => h.Severity == HintSeverity.Problem && h.Advice.Contains("A/B"));
    }

    [Fact]
    public async Task Silence_on_tcp_points_at_the_unit_id()
    {
        var (_, hints) = await Poll(Link.Tcp, FramingMode.Tcp, null, unit: 9, n: 10);
        Assert.Contains(hints, h => h.Title.StartsWith("Connected, but nothing") && h.Advice.Contains("Unit ID"));
    }

    [Fact]
    public async Task Exceptions_retries_and_slow_replies()
    {
        var (s, hints) = await Poll(Link.Tcp, FramingMode.Tcp, "exception=2", n: 10);
        Assert.Equal(10, s.Exceptions[ExceptionCode.IllegalDataAddress]);
        Assert.Contains(hints, h => h.Severity == HintSeverity.Problem && h.Advice.Contains("40001"));

        (s, hints) = await Poll(Link.Tcp, FramingMode.Tcp, "delay=200,every=2", n: 10, options: Fast with { Retries = 1 });
        Assert.True(s.Retries >= 4, s.ToString());
        Assert.Contains(hints, h => h.Title.StartsWith("Retries hide"));

        (s, hints) = await Poll(Link.Tcp, FramingMode.Tcp, "delay=120", n: 10, options: Fast with { ResponseTimeout = TimeSpan.FromMilliseconds(150) });
        Assert.Equal(10, s.Successes);
        Assert.DoesNotContain(hints, h => h.Severity != HintSeverity.Info);

        (s, hints) = await Poll(Link.Tcp, FramingMode.Tcp, "delay=200,every=3", n: 12);
        Assert.Contains(hints, h => h.Title.Contains("Timeouts") && h.Title.Contains("close to the 150 ms timeout") || h.Title.StartsWith("Intermittent timeouts"));
    }

    [Fact]
    public void Too_few_requests_give_no_hints()
    {
        var s = new LinkStatisticsSnapshot { Requests = 3, Timeouts = 3 };
        Assert.Empty(FaultHints.Analyse(s, new LinkContext(true)));
    }

    // ---------------- CLI ----------------

    private static async Task<(int Exit, string Output)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-test-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Cli_runs_a_sequence_and_writes_junit_and_html()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1, ProfileLibrary.Get("generic-vfd"));
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var dir = TempDir();
        try
        {
            var xml = Path.Combine(dir, "out", "seq.xml");
            var html = Path.Combine(dir, "seq.html");
            var (exit, text) = await Cli("test", "run", SequenceTests.RepoFile("sequences", "generic-vfd-start-stop.json"),
                "--tcp", $"127.0.0.1:{ep.Port}", "--report", xml, "--report", html);
            Assert.True(exit == ExitCodes.Ok, text);
            Assert.Contains("Generic VFD start/stop: 16 request step(s), profile generic-vfd.", text);
            Assert.Contains("PASS  7. Drive reaches Running", text);
            Assert.Contains("16 passed, 0 failed, 0 errors, 0 skipped", text);
            Assert.Contains("note: Ran at 25 Hz.", text);
            var suite = XDocument.Load(xml).Root!.Element("testsuite")!;
            Assert.Equal("16", (string)suite.Attribute("tests")!);
            Assert.Equal("0", (string)suite.Attribute("failures")!);
            Assert.Contains("Generic VFD start/stop", File.ReadAllText(html));

            // A failing expectation gives exit code 4 and a JUnit failure.
            var bad = Path.Combine(dir, "bad.json");
            File.WriteAllText(bad, """
                { "name": "Bad", "profile": "generic-vfd", "timeoutMs": 300, "steps": [
                  { "read": "StatusWord", "expect": { "value": 0 }, "waitMs": 4000 },
                  { "read": "RampTime", "expect": { "value": 99 } } ] }
                """);
            (exit, text) = await Cli("test", "run", bad, "--tcp", $"127.0.0.1:{ep.Port}", "-r", xml, "--quiet");
            Assert.Equal(ExitCodes.TestsFailed, exit);
            Assert.DoesNotContain("PASS", text);
            Assert.Contains("FAIL  2. Read RampTime → 99: value 0.5 s ≠ 99 s", text); // the first run set it; it's non-volatile
            Assert.Contains("TX ", text);
            Assert.Equal("1", (string)XDocument.Load(xml).Root!.Element("testsuite")!.Attribute("failures")!);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Cli_compliance_and_soak()
    {
        var sim = new ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var tcp = $"127.0.0.1:{ep.Port}";

        var (exit, text) = await Cli("test", "compliance", "--tcp", tcp, "--samples", "3", "--timeout", "300");
        Assert.True(exit == ExitCodes.Ok, text);
        Assert.Contains("PASS  Unassigned function code 0x37 → exception 01: Exception 01 IllegalFunction", text);
        Assert.Contains("SKIP  Write checks", text);
        Assert.Contains("0 failed, 0 errors", text);

        sim.Faults.Add(FaultRule.Parse("tid,fc=3,every=3"));
        (exit, text) = await Cli("test", "compliance", "--tcp", tcp, "--samples", "3", "--timeout", "200", "--quiet");
        Assert.Equal(ExitCodes.TestsFailed, exit);
        Assert.Contains("FAIL ", text);
        sim.Faults.Clear();

        (exit, text) = await Cli("test", "soak", "--tcp", tcp, "--read", "holding:0:5", "--read", "input:0:2", "-n", "50", "--progress", "0", "--max-p99", "200");
        Assert.True(exit == ExitCodes.Ok, text);
        Assert.Contains("Soak test on TCP", text);
        Assert.Contains("Success rate", text);
        Assert.Contains("PASS  Success rate ≥ 99.9%: 100% of 50 requests answered", text);
        Assert.Contains("PASS  99th percentile reply ≤ 200 ms", text);

        (exit, text) = await Cli("test", "soak", "--tcp", tcp, "-n", "12", "--progress", "0", "--unit", "7", "--timeout", "50");
        Assert.Equal(ExitCodes.TestsFailed, exit);
        Assert.Contains("Connected, but nothing ever answers", text);
    }

    [Theory]
    [InlineData("test run missing.json --tcp 127.0.0.1", "not found")]
    [InlineData("test soak --tcp 127.0.0.1 --duration 5x", "--duration '5x'")]
    [InlineData("test soak --tcp 127.0.0.1 --read holding:0:200", "--read")]
    [InlineData("test compliance --tcp 127.0.0.1 --report out.txt", ".xml (JUnit) or .html")]
    [InlineData("test soak --tcp 127.0.0.1 --min-success 120", "0–100")]
    public async Task Cli_usage_errors(string args, string expected)
    {
        var (exit, text) = await Cli(args.Split(' '));
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(expected, text);
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("90s", 90)]
    [InlineData("15m", 900)]
    [InlineData("1h30m", 5400)]
    [InlineData("02:00:00", 7200)]
    public void Durations(string text, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), TestCommand.ParseDuration(text));

    [Fact]
    public async Task Cli_checks_a_sequence_and_prints_the_schema()
    {
        var (exit, text) = await Cli("test", "run", SequenceTests.RepoFile("sequences", "generic-vfd-start-stop.json"), "--check");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("16 request step(s)", text);
        (exit, text) = await Cli("test", "schema");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Modbus Tool Box test sequence", text);
    }
}
