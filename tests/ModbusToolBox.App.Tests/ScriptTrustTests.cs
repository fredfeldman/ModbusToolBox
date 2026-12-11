using System.IO;
using System.Runtime.CompilerServices;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine.Emulation;

namespace ModbusToolBox.App.Tests;

internal static class ScriptingSetup
{
    [ModuleInitializer]
    internal static void Register() => Scripting.CSharpDeviceScripts.Register();
}

/// <summary>The Emulation and Simulator tabs ask before a profile's C# script first runs.</summary>
public sealed class ScriptTrustTests : IDisposable
{
    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("mbtb-app-script-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Profile(string name)
    {
        File.WriteAllText(Path.Combine(_dir, name + ".csx"), """Set("Speed", 42); OnUpdate(() => SetHr(1, Hr(1) + 1));""");
        var path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, $$"""
            { "schemaVersion": 2, "name": "Scripted", "script": "{{name}}.csx",
              "points": [ { "name": "Speed", "address": 0 }, { "name": "Count", "address": 1 } ] }
            """);
        return path;
    }

    [Fact]
    public async Task Emulation_asks_once_and_runs_the_script_when_allowed()
    {
        var path = Profile("emulation");
        var asked = new List<string>();
        var vm = new EmulationViewModel(new ImmediateDispatcher()) { ProfilePath = path, Units = "1-2" };
        vm.Link.Host = "127.0.0.1";
        vm.Link.Port = 0;

        vm.AllowScript = p => { asked.Add(p); return false; };
        await vm.StartAsync();
        Assert.False(vm.IsRunning);
        Assert.Contains("wasn't allowed to run", vm.Status);

        vm.AllowScript = p => { asked.Add(p); return true; };
        await vm.StartAsync();
        try
        {
            Assert.True(vm.IsRunning, vm.Status);
            Assert.Equal([Path.Combine(_dir, "emulation.csx"), Path.Combine(_dir, "emulation.csx")], asked);
            Assert.Equal(2, vm.Devices.Count);
            Assert.Equal("42", vm.Devices[0].Points.Single(p => p.Name == "Speed").Value);
        }
        finally
        {
            await vm.StopAsync();
        }

        // Allowed for the rest of the session: no second question.
        await vm.StartAsync();
        await vm.StopAsync();
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task Simulator_without_a_question_never_runs_scripts()
    {
        var sim = new SimulatorViewModel(new ImmediateDispatcher()) { ProfilePath = Profile("simulator") };
        sim.Link.Host = "127.0.0.1";
        sim.Link.Port = 0;
        await sim.StartAsync();
        Assert.False(sim.IsRunning);
        Assert.Contains("wasn't allowed to run", sim.Status);

        sim.AllowScript = _ => true;
        await sim.StartAsync();
        try
        {
            Assert.True(sim.IsRunning, sim.Status);
            Assert.NotNull(sim.Simulator!.Devices[1].Runtime!.Script);
        }
        finally
        {
            await sim.StopAsync();
        }
        Assert.False(DeviceScripts.TrustAll);
    }
}
