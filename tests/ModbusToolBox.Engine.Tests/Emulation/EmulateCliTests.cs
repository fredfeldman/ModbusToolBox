using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Engine.Tests.Emulation;

public class EmulateCliTests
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

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Emulate_a_library_profile_headless()
    {
        var port = FreePort();
        var simOut = new SyncWriter();
        using var stop = new CancellationTokenSource();
        var emu = CliApp.RunAsync(["emulate", "--tcp", $"127.0.0.1:{port}", "-P", "library:generic-vfd", "--duration", "10"], simOut, stop.Token);
        await WaitFor(() => simOut.ToString().Contains("unit 1"));
        await Task.Delay(2200); // past Initialising

        var (exit, read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-a", "10", "-c", "2");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Matches(@"\s10\s+0000\s+0", read); // Stopped

        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await emu);
        var log = simOut.ToString();
        Assert.Contains("Generic variable-frequency drive", log);
        Assert.Contains("quirk ExtraWriteDelay 30 ms", log);
        Assert.Contains("Stopped after 1 request(s).", log);
    }

    [Fact]
    public async Task Emulate_a_plant_file_with_status()
    {
        var dir = TempDir();
        try
        {
            var port = FreePort();
            var plant = Path.Combine(dir, "plant.json");
            File.WriteAllText(plant, $$"""
                { "name": "Two meters", "endpoints": [ { "tcp": "127.0.0.1:{{port}}", "devices": [
                    { "unit": 1, "name": "Main", "profile": "generic-3phase-meter" },
                    { "unit": 2, "profile": "generic-temperature-controller", "values": { "Setpoint": "75" } } ] } ] }
                """);
            var simOut = new SyncWriter();
            var emu = CliApp.RunAsync(["emulate", plant, "--duration", "2", "--status", "0.5", "-q"], simOut);
            await WaitFor(() => simOut.ToString().Contains("Plant: Two meters"));

            var (exit, read) = await Run("read", "--tcp", $"127.0.0.1:{port}", "-u", "2", "-a", "0");
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Matches(@"\s0\s+02EE\s+750", read);

            Assert.Equal(ExitCodes.Ok, await emu);
            var log = simOut.ToString();
            Assert.Contains("unit 1: Main", log);
            Assert.Contains("Setpoint", log);  // status lines
            Assert.Contains("---", log);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Profile_list_show_check_and_schema()
    {
        var (exit, list) = await Run("profile", "list");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("library:generic-vfd", list);
        Assert.Contains("library:sunspec-inverter", list);

        (exit, var json) = await Run("profile", "show", "library:generic-plc-io");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal("Generic PLC I/O module", DeviceProfile.FromJson(json).Name);

        var dir = TempDir();
        try
        {
            var bad = Path.Combine(dir, "bad.json");
            File.WriteAllText(bad, """{ "schemaVersion": 2, "points": [ { "name": "X", "address": 0, "source": { "kind": "formula", "formula": "Y" } } ] }""");
            (exit, var check) = await Run("profile", "check", "library:generic-vfd", bad);
            Assert.Equal(ExitCodes.Usage, exit);
            Assert.Contains("library:generic-vfd: OK", check);
            Assert.Contains("bad.json:", check);
            Assert.Contains("'Y'", check);

            var schema = Path.Combine(dir, "plant.schema.json");
            (exit, var wrote) = await Run("profile", "schema", "--plant", "-o", schema);
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains("Wrote", wrote);
            Assert.Contains("\"endpoints\"", File.ReadAllText(schema));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Sunspec_builds_a_profile()
    {
        var (exit, list) = await Run("sunspec", "--list");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("(length 66)", list);

        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "inv.json");
            (exit, _) = await Run("sunspec", "-m", "1", "-m", "103", "--set", "1.Mn=Acme", "--set", "103.W=1500", "--name", "Acme inverter", "-o", path);
            Assert.Equal(ExitCodes.Ok, exit);
            var p = DeviceProfile.Load(path);
            Assert.Equal("Acme inverter", p.Name);
            Assert.Contains(p.Points, x => x.Name == "M103.W");

            (exit, var err) = await Run("sunspec", "-m", "103", "--set", "103.Nope=1");
            Assert.Equal(ExitCodes.Usage, exit);
            Assert.Contains("Nope", err);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Learn_from_a_live_device_then_emulate_the_draft()
    {
        var dir = TempDir();
        try
        {
            var port = FreePort();
            var simOut = new SyncWriter();
            using var stop = new CancellationTokenSource();
            var sim = CliApp.RunAsync(["emulate", "--tcp", $"127.0.0.1:{port}", "-P", "generic-plc-io", "-q"], simOut, stop.Token);
            await WaitFor(() => simOut.ToString().Contains("unit 1"));

            var path = Path.Combine(dir, "learned.json");
            var (exit, output) = await Run("learn", "--tcp", $"127.0.0.1:{port}", "--range", "0-40", "--stride", "8", "--name", "IO", "-o", path);
            Assert.Equal(ExitCodes.Ok, exit);
            Assert.Contains("It's a draft", output);
            await stop.CancelAsync();
            await sim;

            var (checkExit, check) = await Run("profile", "check", path);
            Assert.Equal(ExitCodes.Ok, checkExit);
            Assert.Contains("draft", check);
            Assert.Contains("C_7", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("emulate")]
    [InlineData("emulate", "no-such-plant.json")]
    [InlineData("emulate", "--tcp", "0", "-P", "library:no-such-profile")]
    [InlineData("emulate", "--tcp", "0", "--replay", "no-such.pcapng")]
    [InlineData("profile", "show", "no-such-profile")]
    [InlineData("sunspec", "-m", "999")]
    [InlineData("learn", "-o", "x.json")]
    public async Task Usage_errors(params string[] args)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error", output, StringComparison.OrdinalIgnoreCase);
    }
}
