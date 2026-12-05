using System.Xml.Linq;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;

namespace ModbusToolBox.Engine.Tests.Testing;

public sealed class SequenceTests
{
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(400) };

    internal static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir)!;
        return Path.Combine([dir, .. parts]);
    }

    private static async Task<SimulatorIntegrationTests.Rig> Vfd()
    {
        var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast, 9);
        rig.Sim.RemoveDevice(9);
        rig.Sim.AddDevice(1, ProfileLibrary.Get("generic-vfd"));
        return rig;
    }

    [Fact]
    public async Task Shipped_vfd_sequence_passes_against_the_emulated_drive()
    {
        var seq = TestSequence.Load(RepoFile("sequences", "generic-vfd-start-stop.json"));
        await using var rig = await Vfd();
        var seen = new List<TestCaseResult>();
        var report = await TestSequenceRunner.RunAsync(seq, rig.Master, progress: seen.Add);

        Assert.True(report.Success, string.Join("\n", report.Cases));
        Assert.Equal(16, report.Cases.Count); // 15 request steps, the repeat counting 3
        Assert.Equal(report.Cases, seen);
        Assert.Contains(report.Cases, c => c.Name.StartsWith("1. Drive leaves Initialising") && c.Message.Contains("tries"));
        Assert.Contains(report.Cases, c => c.Name.StartsWith("[i=3] ") && c.Message.Contains(" V"));
        Assert.Contains(report.Cases, c => c.Name.Contains("Write SpeedSetpoint = speed") && c.Status == TestStatus.Passed);
        Assert.Contains("Ran at 25 Hz.", report.Notes);
        Assert.Contains(report.Cases, c => c.Details.Any(d => d.StartsWith("TX ")));
    }

    [Fact]
    public async Task Failures_are_reported_with_what_was_seen()
    {
        var seq = TestSequence.FromJson("""
            {
              "name": "Generic device checks",
              "variables": { "x": 7 },
              "steps": [
                { "write": { "table": "holding", "address": 5 }, "value": "x * 3" },
                { "read": { "table": "holding", "address": 5 }, "expect": { "value": 22 } },
                { "read": { "table": "holding", "address": 5 }, "expect": { "value": 22, "tolerance": 1 } },
                { "read": { "table": "holding", "address": 5 }, "expect": { "exception": 2 } },
                { "read": { "table": "holding", "address": 5 }, "expect": { "max": 20 } },
                { "write": { "table": "holding", "address": 20, "type": "f32", "order": "cdab" }, "value": 1.5 },
                { "read": { "table": "holding", "address": 20, "type": "f32", "order": "cdab" }, "expect": { "value": 1.5 }, "save": "f" },
                { "set": { "y": "f * 2" } },
                { "write": { "table": "holding", "address": 30, "type": "ascii", "count": 3 }, "text": "AB-{y}" },
                { "read": { "table": "holding", "address": 30, "type": "ascii", "count": 3 }, "expect": { "text": "AB-3" } },
                { "write": { "table": "coils", "address": 3 }, "value": 1 },
                { "read": { "table": "coils", "address": 0, "count": 4 }, "expect": { "registers": [0, 0, 0, 1] } },
                { "read": { "table": "holding", "address": 5 }, "unit": 9, "expect": { "noReply": true } },
                { "read": { "table": "holding", "address": 5 }, "expect": { "value": "nope" } },
                { "write": { "table": "holding", "address": 40 }, "registers": [1, 2], "expect": { "exception": 3 } }
              ]
            }
            """);
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        var report = await TestSequenceRunner.RunAsync(seq, rig.Master);
        var c = report.Cases;
        Assert.Equal(14, c.Count);
        Assert.Equal(TestStatus.Passed, c[0].Status);
        Assert.Equal(TestStatus.Failed, c[1].Status);
        Assert.Equal("value 21 ≠ 22", c[1].Message);
        Assert.Equal(TestStatus.Passed, c[2].Status);
        Assert.Equal(TestStatus.Failed, c[3].Status);
        Assert.StartsWith("Expected exception 02 IllegalDataAddress, got a normal reply", c[3].Message);
        Assert.Equal("value 21 above maximum 20", c[4].Message);
        Assert.All(c.Skip(5).Take(7), r => Assert.Equal(TestStatus.Passed, r.Status));
        Assert.Contains("\"AB-3\"", c[8].Message);
        Assert.Equal(TestStatus.Passed, c[11].Status); // unit 9 doesn't exist: silence expected
        Assert.Equal(TestStatus.Error, c[12].Status);
        Assert.Contains("Unknown variable 'nope'", c[12].Message);
        Assert.Equal(TestStatus.Failed, c[13].Status); // FC 16 of two registers is fine on the generic device
        Assert.False(report.Success);
        Assert.Equal((9, 4, 1), (report.Passed, report.Failed, report.Errors));
    }

    [Fact]
    public async Task Stop_on_failure_and_unit_override()
    {
        var seq = TestSequence.FromJson("""
            { "unit": 4, "stopOnFailure": true, "steps": [
              { "read": { "table": "holding", "address": 0 } },
              { "read": { "table": "holding", "address": 0 }, "expect": { "value": 1 } },
              { "read": { "table": "holding", "address": 0 } } ] }
            """);
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast, 2);
        var report = await TestSequenceRunner.RunAsync(seq, rig.Master, unit: 2);
        Assert.Equal([TestStatus.Passed, TestStatus.Failed], report.Cases.Select(r => r.Status));
        Assert.Contains(report.Notes, n => n.Contains("stopOnFailure"));
        Assert.EndsWith("unit 2", report.Target);
    }

    [Fact]
    public async Task A_nested_repeat_gives_the_outer_loop_its_i_back()
    {
        var seq = TestSequence.FromJson("""
            { "steps": [
              { "repeat": 2, "steps": [
                { "repeat": 3, "steps": [ { "set": { "x": "i" } } ] },
                { "log": "outer {i}" },
                { "write": { "table": "holding", "address": 5 }, "value": "i" } ] },
              { "log": "after {i}" } ] }
            """);
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        var report = await TestSequenceRunner.RunAsync(seq, rig.Master);
        Assert.Equal(["[i=1] outer 1", "[i=2] outer 2", "after {i}"], report.Notes);
        Assert.Equal(2, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 5));
    }

    [Fact]
    public async Task Cancel_marks_the_report()
    {
        var seq = TestSequence.FromJson("""{ "steps": [ { "read": { "table": "holding", "address": 0 } }, { "delayMs": 5000 }, { "read": { "table": "holding", "address": 0 } } ] }""");
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        using var cts = new CancellationTokenSource(300);
        var report = await TestSequenceRunner.RunAsync(seq, rig.Master, ct: cts.Token);
        Assert.True(report.Cancelled);
        Assert.Single(report.Cases);
        Assert.False(report.Success);
        Assert.Contains("cancelled", report.ToJUnitXml());
    }

    [Theory]
    [InlineData("""{ "steps": [] }""", "no steps")]
    [InlineData("""{ "steps": [ { "read": "Speed" } ] }""", "needs a profile")]
    [InlineData("""{ "profile": "generic-vfd", "steps": [ { "read": "Nope" } ] }""", "no point 'Nope'")]
    [InlineData("""{ "profile": "generic-vfd", "steps": [ { "write": "StatusWord" } ] }""", "exactly one of value")]
    [InlineData("""{ "steps": [ { "read": { "table": "input", "address": 1 }, "delayMs": 3 } ] }""", "exactly one of read")]
    [InlineData("""{ "steps": [ { "write": { "table": "input", "address": 1 }, "value": 1 } ] }""", "can't be written")]
    [InlineData("""{ "steps": [ { "raw": "0G" } ] }""", "isn't hex")]
    [InlineData("""{ "steps": [ { "repeat": 2 } ] }""", "repeat needs steps")]
    [InlineData("""{ "steps": [ { "set": { "a": "1 +" } } ] }""", "formula '1 +'")]
    [InlineData("""{ "steps": [ { "read": { "table": "holdings", "address": 1 } } ] }""", "Unknown table")]
    [InlineData("""{ "steps": [ { "reed": "x" } ] }""", "reed")]
    [InlineData("""{ "profile": "missing-profile", "steps": [ { "delayMs": 1 } ] }""", "not found")]
    [InlineData("""{ "steps": [ { "set": { "a": "0x1FFFFFFFFFFFFFFFF" } } ] }""", "bad hex number")]
    [InlineData("""{ "steps": [ { "set": { "a": "0x + 1" } } ] }""", "bad hex number")]
    public void Bad_sequences_are_rejected_with_a_reason(string json, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => TestSequence.FromJson(json));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Json_round_trip_keeps_targets()
    {
        var seq = TestSequence.Load(RepoFile("sequences", "generic-vfd-start-stop.json"));
        var again = TestSequence.FromJson(seq.ToJson());
        Assert.Equal(seq.Steps.Count, again.Steps.Count);
        Assert.Equal("StatusWord", again.Steps[0].Read!.Point);
        Assert.Equal((DataTable.InputRegisters, (ushort)0), (again.Steps[10].Read!.Table, again.Steps[10].Read!.Address));
        Assert.Equal(3, again.Steps[9].Repeat);
    }

    [Fact]
    public void JUnit_and_html_reports()
    {
        var report = new TestReport
        {
            Name = "Demo <suite>",
            Kind = "sequence",
            Target = "TCP 127.0.0.1:502",
            Duration = TimeSpan.FromSeconds(1.25),
            Cases =
            [
                new TestCaseResult { Name = "ok", Status = TestStatus.Passed, Message = "Read 5", Duration = TimeSpan.FromMilliseconds(12) },
                new TestCaseResult { Name = "bad & worse", Status = TestStatus.Failed, Message = "value 1 ≠ 2", Group = "Exceptions", SpecRef = "[MB-AP] §7", Details = ["TX 00 01"] },
                new TestCaseResult { Name = "err", Status = TestStatus.Error, Message = "Link error" },
                new TestCaseResult { Name = "skip", Status = TestStatus.Skipped, Message = "n/a" },
            ],
            Sections = [new ReportSection("Statistics", ["Metric", "Value"], [["Requests", "10"]])],
            Notes = ["A note"],
        };
        var xml = XDocument.Parse(report.ToJUnitXml());
        var suite = xml.Root!.Element("testsuite")!;
        Assert.Equal(("4", "1", "1", "1"), ((string)suite.Attribute("tests")!, (string)suite.Attribute("failures")!, (string)suite.Attribute("errors")!, (string)suite.Attribute("skipped")!));
        Assert.Equal("1.250", (string)suite.Attribute("time")!);
        var failed = suite.Elements("testcase").Single(t => (string)t.Attribute("name")! == "bad & worse");
        Assert.Equal("mbtb.sequence.Exceptions", (string)failed.Attribute("classname")!);
        Assert.Equal("value 1 ≠ 2 [MB-AP] §7", (string)failed.Element("failure")!.Attribute("message")!);
        Assert.Contains("Statistics: Metric Requests, Value 10", (string)suite.Element("system-out")!);

        var html = report.ToHtml();
        Assert.Contains("Demo &lt;suite&gt;", html);
        Assert.Contains("bad &amp; worse", html);
        Assert.DoesNotContain("<script", html);

        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-report-{Guid.NewGuid():N}");
        try
        {
            report.Save(Path.Combine(dir, "r.xml"));
            report.Save(Path.Combine(dir, "sub", "r.html"));
            Assert.True(File.Exists(Path.Combine(dir, "sub", "r.html")));
            Assert.Throws<ArgumentException>(() => report.Save(Path.Combine(dir, "r.txt")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Checked_in_sequence_schema_matches_the_classes()
    {
        static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();
        Assert.Equal(Normalize(File.ReadAllText(RepoFile("schemas", "test-sequence.schema.json"))), Normalize(ProfileSchema.TestSequence()));
    }
}
