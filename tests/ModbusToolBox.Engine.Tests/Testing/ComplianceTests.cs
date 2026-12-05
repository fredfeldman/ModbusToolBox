using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;

namespace ModbusToolBox.Engine.Tests.Testing;

/// <summary>M8 exit criterion: the compliance check passes our simulator and catches every injected fault.</summary>
public sealed class ComplianceTests
{
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(400) };
    private static readonly ComplianceOptions Quick = new() { TimingSamples = 5, SilenceWindow = TimeSpan.FromMilliseconds(150), AllowWrites = true };

    [Theory]
    [InlineData(Link.Tcp, FramingMode.Tcp)]
    [InlineData(Link.Tcp, FramingMode.Rtu)]
    [InlineData(Link.Udp, FramingMode.Tcp)]
    [InlineData(Link.Serial, FramingMode.Rtu)]
    [InlineData(Link.Serial, FramingMode.Ascii)]
    public async Task Simulator_passes_with_no_failures(Link link, FramingMode framing)
    {
        await using var rig = await SimulatorIntegrationTests.Start(link, framing, Fast);
        var seen = new List<TestCaseResult>();
        var report = await ComplianceCheck.RunAsync(rig.Master, Quick, seen.Add);

        Assert.True(report.Success, string.Join("\n", report.Cases));
        Assert.Equal(0, report.Failed);
        Assert.Equal(report.Cases.Count, seen.Count);
        Assert.True(report.Passed >= 10, string.Join("\n", report.Cases));
        Assert.Contains(report.Cases, c => c.Name.Contains("exception 01") && c.Status == TestStatus.Passed);
        if (framing == FramingMode.Tcp)
            Assert.Contains(report.Cases, c => c.Name.Contains("transaction ID") && c.Status == TestStatus.Passed);
        else
            Assert.Contains(report.Cases, c => c.Name.StartsWith("Silent on a bad") && c.Status == TestStatus.Passed);
        Assert.Contains(report.Notes, n => n.StartsWith("Reply time"));
    }

    [Fact]
    public async Task Unmapped_address_and_read_only_mode_with_a_library_profile()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast, 7);
        rig.Sim.RemoveDevice(7);
        rig.Sim.AddDevice(7, ProfileLibrary.Get("generic-plc-io"));
        var report = await ComplianceCheck.RunAsync(rig.Master, Quick with { Unit = 7, Address = 1, UnmappedAddress = 500, AllowWrites = false });
        Assert.True(report.Success, string.Join("\n", report.Cases));
        Assert.Contains(report.Cases, c => c.Name.StartsWith("Unmapped address 500") && c.Status == TestStatus.Passed);
        Assert.Contains(report.Cases, c => c.Group == "Writes" && c.Status == TestStatus.Skipped);

        // With writes allowed, it only writes back what it read.
        var before = await rig.Master.ReadHoldingRegistersAsync(7, 1, 1);
        report = await ComplianceCheck.RunAsync(rig.Master, Quick with { Unit = 7, Address = 1, UnmappedAddress = 500 });
        Assert.True(report.Success, string.Join("\n", report.Cases));
        Assert.Equal(4, report.Cases.Count(c => c.Group == "Writes" && c.Status == TestStatus.Passed));
        Assert.Equal(before, await rig.Master.ReadHoldingRegistersAsync(7, 1, 1));

        // The PLC's map is short, so 125 registers run off its end: skipped, not failed.
        Assert.Contains(report.Cases, c => c.Name.Contains("maximum quantity") && c.Status == TestStatus.Skipped);
    }

    [Fact]
    public async Task Writes_nothing_when_the_value_to_write_back_cant_be_read()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp, Fast);
        rig.Sim.Devices[1].Data.Set(DataTable.HoldingRegisters, 0, 1234);
        // The read just before the write checks gets exception 04: the old code then wrote 0 back.
        var report = await ComplianceCheck.RunAsync(rig.Master, Quick, r =>
        {
            if (r.Name.StartsWith("Unmapped address")) rig.Sim.Faults.Add(FaultRule.Parse("exception=4,times=1"));
        });

        var writes = Assert.Single(report.Cases, c => c.Group == "Writes");
        Assert.Equal(TestStatus.Skipped, writes.Status);
        Assert.Contains("nothing was written", writes.Message);
        Assert.Equal(1234, rig.Sim.Devices[1].Data.Get(DataTable.HoldingRegisters, 0));
    }

    [Theory]
    [InlineData(Link.Tcp, FramingMode.Tcp, "exception=4")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "drop")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "twice")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "wrong-unit")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "byte-count")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "truncate")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "mbap-length")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "tid")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "close")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "delay=150")]
    [InlineData(Link.Tcp, FramingMode.Tcp, "exception=2,fc=55")]
    [InlineData(Link.Serial, FramingMode.Rtu, "crc")]
    [InlineData(Link.Serial, FramingMode.Rtu, "gap=30")]
    [InlineData(Link.Serial, FramingMode.Rtu, "wrong-unit")]
    [InlineData(Link.Serial, FramingMode.Rtu, "twice")]
    [InlineData(Link.Serial, FramingMode.Ascii, "lrc")]
    [InlineData(Link.Serial, FramingMode.Ascii, "truncate")]
    public async Task Every_injected_fault_is_caught(Link link, FramingMode framing, string fault)
    {
        await using var rig = await SimulatorIntegrationTests.Start(link, framing, Fast);
        rig.Sim.Faults.Add(FaultRule.Parse(fault));
        var report = await ComplianceCheck.RunAsync(rig.Master, Quick with { MaxReplyTime = TimeSpan.FromMilliseconds(100) });
        Assert.False(report.Success, $"{fault} not caught:\n{string.Join("\n", report.Cases)}");
        Assert.True(report.Failed + report.Errors > 0);
    }
}
