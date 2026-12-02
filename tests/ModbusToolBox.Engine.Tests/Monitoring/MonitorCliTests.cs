using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Cli;

namespace ModbusToolBox.Engine.Tests.Monitoring;

public sealed class MonitorCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mbtb-cli-{Guid.NewGuid():N}");

    public MonitorCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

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

    [Fact]
    public async Task Proxy_saves_a_capture_that_monitor_reads_back()
    {
        var simPort = FreePort();
        var proxyPort = FreePort();
        var pcap = Path.Combine(_dir, "proxy.pcapng");
        var csv = Path.Combine(_dir, "proxy.csv");
        using var stopSim = new CancellationTokenSource();
        var simOut = new SyncWriter();
        var sim = CliApp.RunAsync(["simulate", "--tcp", $"127.0.0.1:{simPort}", "-q"], simOut, stopSim.Token);
        await WaitFor(() => simOut.ToString().Contains("Listening"));

        var proxyOut = new SyncWriter();
        using var stopProxy = new CancellationTokenSource();
        var proxy = CliApp.RunAsync(["proxy", "--listen", $"127.0.0.1:{proxyPort}", "--to", $"127.0.0.1:{simPort}",
            "--fault", "exception=2,fc=6", "-o", pcap, "-o", csv], proxyOut, stopProxy.Token);
        await WaitFor(() => proxyOut.ToString().Contains("Press Ctrl+C"));

        var (exit, _) = await Run("read", "--tcp", $"127.0.0.1:{proxyPort}", "-a", "0", "-c", "2");
        Assert.Equal(ExitCodes.Ok, exit);
        (exit, _) = await Run("write", "--tcp", $"127.0.0.1:{proxyPort}", "-a", "5", "9");
        Assert.Equal(ExitCodes.ExceptionResponse, exit);

        await WaitFor(() => proxyOut.ToString().Contains("Exception 02"));
        await stopProxy.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await proxy);
        await stopSim.CancelAsync();
        await sim;

        var log = proxyOut.ToString();
        Assert.Contains("Fault: exception=2,fc=6", log);
        Assert.Contains("Fault injected", log);
        Assert.Contains("4 frames: 2 requests, 2 replies (1 exceptions)", log);
        Assert.Contains($"to {pcap} (PCAPNG)", log);
        Assert.Contains($"to {csv} (CSV)", log);

        (exit, var read) = await Run("monitor", "--read", pcap, "--problems");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Exception 02", read);
        Assert.DoesNotContain("FC03 ReadHoldingRegisters 0 +2\r\n", read); // --problems hides the clean exchange
        (exit, read) = await Run("monitor", "-r", pcap, "-o", Path.Combine(_dir, "again.jsonl"));
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("FC03 ReadHoldingRegisters 0 +2", read);
        Assert.True(File.Exists(Path.Combine(_dir, "again.jsonl")));
    }

    [Theory]
    [InlineData("monitor")]
    [InlineData("monitor", "--read", "no-such-file.pcapng")]
    [InlineData("monitor", "--read", "x.pcap", "--port", "0")]
    [InlineData("proxy", "--listen", "1502")]
    [InlineData("proxy", "--to", "127.0.0.1")]
    [InlineData("proxy", "--listen", "0", "--to", "127.0.0.1", "--fault", "explode")]
    [InlineData("proxy", "--listen-serial", "COM99", "--listen-framing", "tcp", "--to", "127.0.0.1")]
    public async Task Usage_errors(params string[] args)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error:", output);
    }

    [Fact]
    public async Task Monitor_rejects_a_file_that_is_not_a_capture()
    {
        var path = Path.Combine(_dir, "not.pcap");
        await File.WriteAllTextAsync(path, "hello");
        var (exit, output) = await Run("monitor", "--read", path);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("Not a pcap", output);
    }
}
