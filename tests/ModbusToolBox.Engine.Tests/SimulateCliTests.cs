using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Engine.Tests;

public class SimulateCliTests
{
    /// <summary>StringWriter that can be written from the simulator's threads while the test reads it.</summary>
    private sealed class SyncWriter : StringWriter
    {
        public override void Write(char value) { lock (this) base.Write(value); }
        public override void Write(string? value) { lock (this) base.Write(value); }
        public override void WriteLine(string? value) { lock (this) base.WriteLine(value); }
        public override string ToString() { lock (this) return base.ToString(); }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Simulate_then_read_and_write_with_the_cli_master()
    {
        var port = FreePort();
        var simOut = new SyncWriter();
        using var stop = new CancellationTokenSource();
        var sim = CliApp.RunAsync(["simulate", "--tcp", $"127.0.0.1:{port}", "-u", "1-2", "--fault", "exception=6,unit=2"], simOut, stop.Token);
        await WaitFor(() => simOut.ToString().Contains("Listening"));

        var (exit, _) = await Run("write", "--tcp", $"127.0.0.1:{port}", "-a", "10", "123", "456");
        Assert.Equal(ExitCodes.Ok, exit);
        (exit, var read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-a", "10", "-c", "2");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"\s11\s+01C8\s+456", read);
        (exit, read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-u", "2");
        Assert.Equal(ExitCodes.ExceptionResponse, exit);
        Assert.Contains("ServerDeviceBusy", read);

        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await sim);
        var log = simOut.ToString();
        Assert.Contains("Simulating unit(s) 1, 2", log);
        Assert.Contains("Fault: exception=6,unit=2", log);
        Assert.Contains("WriteMultipleRegisters (0x10) @10+2 -> OK", log);
        Assert.Contains("exception 06 ServerDeviceBusy", log);
        Assert.Contains("Stopped after 3 request(s).", log);
    }

    [Fact]
    public async Task Simulate_with_value_sources()
    {
        var port = FreePort();
        var simOut = new SyncWriter();
        using var stop = new CancellationTokenSource();
        var sim = CliApp.RunAsync(["simulate", "--tcp", $"127.0.0.1:{port}", "-q", "--source", "hr:11=hr(10) * 2 + 1", "--source", "ir:0-1=counter,min=7,max=7"], simOut, stop.Token);
        await WaitFor(() => simOut.ToString().Contains("Listening"));

        var (exit, _) = await Run("write", "--tcp", $"127.0.0.1:{port}", "-a", "10", "100");
        Assert.Equal(ExitCodes.Ok, exit);
        (exit, var read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-a", "11");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"\s11\s+00C9\s+201", read);
        (exit, read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-t", "input", "-a", "0", "-c", "2");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"\s1\s+0007\s+7", read);

        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await sim);
        Assert.Contains("Source: hr:11=hr(10) * 2 + 1", simOut.ToString());
        Assert.Contains("Source: ir:0-1=counter,min=7,max=7,period=10000", simOut.ToString());
    }

    [Fact]
    public async Task Simulate_with_a_profile_and_duration()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mbtb-profile-{Guid.NewGuid():N}.json");
        try
        {
            var profile = new DeviceProfile
            {
                Name = "Test meter",
                Blocks = [new RegisterBlock { Table = DataTable.InputRegisters, Start = 30, Count = 2, Values = [7, 8] }],
            };
            profile.Save(path);
            var port = FreePort();
            var simOut = new SyncWriter();
            var sim = CliApp.RunAsync(["simulate", "--tcp", $"127.0.0.1:{port}", "-P", path, "--duration", "1.5", "-q"], simOut);
            await WaitFor(() => simOut.ToString().Contains("Listening"));

            var (exit, read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-t", "input", "-a", "30", "-c", "2");
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Matches(@"\s31\s+0008\s+8", read);
            (exit, _) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-a", "0");
            Assert.Equal(ExitCodes.ExceptionResponse, exit); // no holding registers in this profile

            Assert.Equal(ExitCodes.Ok, await sim);
            Assert.Contains("Test meter", simOut.ToString());
            Assert.DoesNotContain("->", simOut.ToString()); // quiet
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Profile_command_writes_the_generic_profile()
    {
        var (exit, json) = await Run("profile");
        Assert.Equal(ExitCodes.Ok, exit);
        var profile = DeviceProfile.FromJson(json);
        Assert.Equal(4, profile.Blocks.Count);
        Assert.Equal(10, profile.Files.Count);
    }

    [Theory]
    [InlineData("simulate")]
    [InlineData("simulate", "--tcp", "0", "--fault", "explode")]
    [InlineData("simulate", "--tcp", "0", "-u", "0")]
    [InlineData("simulate", "--tcp", "0", "--source", "hr:1=Speed * 2")]
    [InlineData("simulate", "--tcp", "0", "--source", "xx:1=sine")]
    [InlineData("simulate", "--tcp", "0", "-u", "5-2")]
    [InlineData("simulate", "--tcp", "0", "-P", "no-such-profile.json")]
    [InlineData("simulate", "--tcp", "not-an-ip:502")]
    public async Task Simulate_usage_errors(params string[] args)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error:", output);
    }

    [Theory]
    [InlineData(new[] { "1" }, new byte[] { 1 })]
    [InlineData(new[] { "3-5", "1" }, new byte[] { 1, 3, 4, 5 })]
    [InlineData(new[] { "2,0x10,2" }, new byte[] { 2, 16 })]
    public void Unit_lists(string[] texts, byte[] expected) =>
        Assert.Equal(expected, SimulateCommand.ParseUnits(texts));

    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }
}
