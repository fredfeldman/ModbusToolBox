using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Cli;

namespace ModbusToolBox.Engine.Tests.Discovery;

public class DiscoveryCliTests
{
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

    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }

    private static async Task<(Task<int> Run, CancellationTokenSource Stop, SyncWriter Output)> Start(params string[] args)
    {
        var output = new SyncWriter();
        var stop = new CancellationTokenSource();
        var run = CliApp.RunAsync(args, output, stop.Token);
        await WaitFor(() => output.ToString().Contains("Listening") || output.ToString().Contains("Press Ctrl+C") || run.IsCompleted);
        Assert.False(run.IsCompleted, output.ToString());
        return (run, stop, output);
    }

    [Fact]
    public async Task Scan_probe_and_gateway_against_the_simulator()
    {
        var simPort = FreePort();
        var (sim, stopSim, _) = await Start("simulate", "--tcp", $"127.0.0.1:{simPort}", "-u", "2,5", "-q");
        try
        {
            var (exit, scan) = await Run("scan", "--tcp", $"127.0.0.1:{simPort}", "--units", "1-6", "--timeout", "80");
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains("Found 2: 2, 5.", scan);
            Assert.DoesNotContain("Absent", scan);

            (exit, var probe) = await Run("probe", "--tcp", $"127.0.0.1:{simPort}", "-u", "2", "--range", "0-999", "--stride", "250");
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains("Device identification", probe);
            Assert.Contains("HoldingRegisters: 0–999 (1000)", probe);
            Assert.Contains("06 WriteSingleRegister", probe);
            Assert.Contains("NotTried", probe);

            // Gateway in front of the simulator: unit 5 routed, unit 9 not.
            var gwPort = FreePort();
            var (gw, stopGw, gwOut) = await Start("gateway", "--listen", $"127.0.0.1:{gwPort}", "--route", $"2-5=127.0.0.1:{simPort}", "--timeout", "200");
            (exit, scan) = await Run("scan", "--tcp", $"127.0.0.1:{gwPort}", "--units", "2-5,9", "--all", "--timeout", "1000");
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains("Found 2: 2, 5.", scan);
            Assert.Contains("GatewayNoResponse", scan); // 3 and 4: routed, but nothing answers
            Assert.Contains("GatewayNoPath", scan);     // 9: no route
            await stopGw.CancelAsync();
            Assert.Equal(ExitCodes.Ok, await gw);
            Assert.Contains("Gateway TCP", gwOut.ToString());
            Assert.Contains("exception 0A", gwOut.ToString());
        }
        finally
        {
            await stopSim.CancelAsync();
            await sim;
        }
    }

    [Fact]
    public async Task Sweep_finds_the_simulator_port()
    {
        var simPort = FreePort();
        var (sim, stopSim, _) = await Start("simulate", "--tcp", $"127.0.0.1:{simPort}", "-q");
        try
        {
            var (exit, output) = await Run("sweep", "127.0.0.1", "--port", simPort.ToString(System.Globalization.CultureInfo.InvariantCulture), "--port", FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains($"127.0.0.1:{simPort}  Modbus/TCP", output);
            Assert.Contains("1 open, 1 confirmed", output);
        }
        finally
        {
            await stopSim.CancelAsync();
            await sim;
        }
    }

    [Theory]
    [InlineData("scan", "--units", "1-3")]
    [InlineData("scan", "--tcp", "127.0.0.1", "--units", "300")]
    [InlineData("detect")]
    [InlineData("detect", "--serial", "COM99", "--units", "0")]
    [InlineData("detect", "--serial", "COM99", "--bauds", "fast")]
    [InlineData("sweep", "10.0.0.0/8")]
    [InlineData("probe", "--tcp", "127.0.0.1", "--range", "500")]
    [InlineData("probe", "--tcp", "127.0.0.1", "--range", "9-1")]
    [InlineData("gateway")]
    [InlineData("gateway", "--route", "1-5")]
    [InlineData("gateway", "--route", "1,3=COM3")]
    public async Task Usage_errors(params string[] args)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error", output, StringComparison.OrdinalIgnoreCase);
    }
}
