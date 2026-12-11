using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests.Emulation;

/// <summary>The C# script hook of device profiles: trust, compiling, and every handler, with a hand-driven clock.</summary>
public sealed class ScriptTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mbtb-script-").FullName;
    private long _nowUs;

    public void Dispose() => Directory.Delete(_dir, true);

    private const string ProfileJson = """
        {
          "schemaVersion": 2,
          "name": "Scripted drive",
          "script": "drive.csx",
          "blocks": [ { "table": "holdingRegisters", "start": 10, "count": 1, "name": "Requests" } ],
          "points": [
            { "name": "Speed", "address": 0, "value": 7 },
            { "name": "Command", "address": 1 },
            { "name": "Ticks", "address": 2 },
            { "name": "Starts", "address": 3, "nonVolatile": true },
            { "name": "Locked", "address": 5 }
          ]
        }
        """;

    private const string DriveScript = """
        var starts = 0;
        Set("Speed", 50);
        OnWrite("Command", v =>
        {
            if (v == 1) Set("Speed", 1500);
            if (v == 2) PowerCycle();
            if (v == 3) throw new InvalidOperationException("bad command");
        });
        Every(1000, () => Set("Ticks", Get("Ticks") + 1));
        OnUpdate(() => SetHr(10, Hr(10) + 1));
        OnPowerCycle(() => { starts++; Set("Starts", starts); Log($"started {starts} time(s)"); });
        OnRequest(r => r.Function switch
        {
            0x41 => ScriptReply.Pdu(0x41, (byte)r.Data.Length),
            0x42 => ScriptReply.Exception(ExceptionCode.ServerDeviceBusy),
            0x43 => ScriptReply.None,
            0x44 => throw new InvalidOperationException("boom"),
            _ => r.Table == DataTable.HoldingRegisters && r.IsWrite && r.Address == 5 ? ScriptReply.Exception(3) : null,
        });
        """;

    private string WriteProfile(string script, string name = "drive")
    {
        File.WriteAllText(Path.Combine(_dir, name + ".csx"), script);
        var path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, ProfileJson.Replace("drive.csx", name + ".csx"));
        return path;
    }

    private SimulatedDevice Device(string profilePath, bool trust = true)
    {
        var profile = DeviceProfile.Load(profilePath);
        if (trust) DeviceScripts.Trust(DeviceScripts.PathOf(profile)!);
        return new SimulatedDevice(1, profile, () => _nowUs);
    }

    private static ushort Holding(SimulatedDevice d, ushort address)
    {
        var r = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, address, 1);
        return Assert.IsType<ReadRegistersResponse>(ModbusPdu.DecodeResponse(d.Process(r.ToPdu()).ResponsePdu!, r)).Values[0];
    }

    private static DeviceReply Write(SimulatedDevice d, ushort address, ushort value) =>
        d.Process(new WriteSingleRegisterRequest(address, value).ToPdu());

    [Fact]
    public void Script_handlers_set_points_answer_requests_and_survive_their_own_errors()
    {
        var d = Device(WriteProfile(DriveScript));
        Assert.NotNull(d.Runtime!.Script);

        // Top-level code runs after the start values are set.
        Assert.Equal(50, Holding(d, 0));

        // OnUpdate runs once per request.
        var first = Holding(d, 10);
        Assert.Equal(first + 1, Holding(d, 10));

        // Every catches up with the clock.
        _nowUs += 3_500_000;
        Assert.Equal(3, Holding(d, 2));

        // OnWrite sees the new value.
        Assert.False(Write(d, 1, 1).IsException);
        Assert.Equal(1500, Holding(d, 0));

        // OnRequest answers vendor codes, exceptions, silence; a handler that throws gives 04 and a note.
        Assert.Equal(new byte[] { 0x41, 3 }, d.Process(new byte[] { 0x41, 1, 2, 3 }).ResponsePdu);
        Assert.Equal(new byte[] { 0xC2, 0x06 }, d.Process(new byte[] { 0x42 }).ResponsePdu);
        var silent = d.Process(new byte[] { 0x43 });
        Assert.Null(silent.ResponsePdu);
        Assert.Contains("no reply", silent.Note);
        var failed = d.Process(new byte[] { 0x44 });
        Assert.Equal(new byte[] { 0xC4, 0x04 }, failed.ResponsePdu);
        Assert.Contains("Script error in OnRequest: InvalidOperationException: boom", failed.Note);
        Assert.Equal(new byte[] { 0x86, 0x03 }, Write(d, 5, 9).ResponsePdu);

        // An OnWrite error is noted; the write itself still succeeds.
        var bad = Write(d, 1, 3);
        Assert.False(bad.IsException);
        Assert.Contains("Script error in OnWrite(Command)", bad.Note);

        // Power cycle: volatile points reset, the script's handler runs, script variables live on.
        Assert.Contains("started 1 time(s)", Write(d, 1, 2).Note);
        Assert.Equal(7, Holding(d, 0)); // the profile's start value; the script's top-level Set ran only once
        Assert.Equal(1, Holding(d, 3));
        d.PowerCycle();
        Assert.Equal(2, Holding(d, 3));
    }

    [Fact]
    public void A_script_only_runs_once_trusted()
    {
        var path = WriteProfile(DriveScript, "untrusted");
        var ex = Assert.Throws<DeviceScriptException>(() => Device(path, trust: false));
        Assert.True(ex.NotTrusted);
        Assert.Equal(Path.Combine(_dir, "untrusted.csx"), ex.Path);
        Assert.Contains("--allow-scripts", ex.Message);

        DeviceScripts.Trust(ex.Path);
        Assert.Equal(50, Holding(Device(path, trust: false), 0));
    }

    [Fact]
    public void Compile_and_start_errors_say_where()
    {
        var broken = Assert.Throws<DeviceScriptException>(() => Device(WriteProfile("Set(\"Speed\", );\n", "broken")));
        Assert.False(broken.NotTrusted);
        Assert.Contains("doesn't compile", broken.Message);
        Assert.Contains("line 1", broken.Message);

        var failing = Assert.Throws<DeviceScriptException>(() => Device(WriteProfile("Set(\"Missing\", 1);", "failing")));
        Assert.Contains("failed while starting", failing.Message);
        Assert.Contains("No point 'Missing'", failing.Message);

        // A profile that isn't from a file can't resolve a relative script path.
        var inline = DeviceProfile.FromJson(ProfileJson);
        Assert.Throws<DeviceScriptException>(() => DeviceScripts.PathOf(inline));
        Assert.Contains("Script ' ' isn't a file path.", Assert.Throws<FormatException>(() => DeviceProfile.FromJson(ProfileJson.Replace("drive.csx", " "))).Message);
    }

    [Fact]
    public void Compiled_scripts_are_shared_until_the_file_changes()
    {
        var path = WriteProfile("Set(\"Speed\", 11);", "shared");
        Assert.Equal(11, Holding(Device(path), 0));
        Assert.Equal(11, Holding(Device(path), 0));
        File.WriteAllText(Path.Combine(_dir, "shared.csx"), "Set(\"Speed\", 22); // changed");
        Assert.Equal(22, Holding(Device(path), 0));
    }

    [Fact]
    public void The_scripted_pump_example_works()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir)!;
        var d = Device(Path.Combine(dir, "examples", "scripted-pump", "pump.json"));

        Assert.Equal(new byte[] { 0x41, 4, 0, 0, 0, 0 }, d.Process(new byte[] { 0x41 }).ResponsePdu);
        Assert.Equal(new byte[] { 0x86, 0x02 }, Write(d, 20, 1000).ResponsePdu); // locked

        Assert.False(Write(d, 11, 0x55AA).IsException);
        _nowUs += 1_000_000;
        Assert.Contains("Settings unlocked.", Write(d, 11, 0xAA55).Note);
        Assert.False(Write(d, 20, 1000).IsException);
        Assert.Equal(1000, Holding(d, 20));

        Assert.False(d.Process(new WriteSingleCoilRequest(0, 0xFF00).ToPdu()).IsException);
        _nowUs += 72_000_000;
        Assert.Equal(new byte[] { 0x41, 4, 0, 0, 0, 2 }, d.Process(new byte[] { 0x41 }).ResponsePdu);

        d.PowerCycle();
        Assert.Equal(1, Holding(d, 10));
        Assert.Equal(1000, Holding(d, 20)); // non-volatile
    }

    [Fact]
    public async Task Cli_needs_allow_scripts_and_profile_check_compiles()
    {
        var path = WriteProfile(DriveScript, "cli");
        var output = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["profile", "check", path], output));
        Assert.Contains("compiles; it runs only with --allow-scripts", output.ToString());

        output = new StringWriter();
        Assert.NotEqual(0, await CliApp.RunAsync(["emulate", "--tcp", "127.0.0.1:0", "-P", path, "--duration", "0.2", "-q"], output));
        Assert.Contains("--allow-scripts", output.ToString());

        output = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["emulate", "--tcp", "127.0.0.1:0", "-P", path, "--duration", "0.2", "-q", "--allow-scripts"], output));
        Assert.Contains($"script {Path.Combine(_dir, "cli.csx")}", output.ToString());

        // The flag doesn't outlive the command.
        Assert.False(DeviceScripts.TrustAll);

        var broken = WriteProfile("Set(", "cli-broken");
        output = new StringWriter();
        Assert.NotEqual(0, await CliApp.RunAsync(["profile", "check", broken], output));
        Assert.Contains("doesn't compile", output.ToString());
    }
}
