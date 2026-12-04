using System.IO;
using System.Net;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.App.Tests;

/// <summary>Tabs notice work that stops on its own, and stop their own work before a project is opened.</summary>
public sealed class StopTrackingTests
{
    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Work_that_ends_by_itself_is_reported_but_a_stop_isnt()
    {
        var ui = new ImmediateDispatcher();
        string? reported = null;
        var unplugged = new TaskCompletionSource();
        EndpointWatch.OnStoppedByItself(unplugged.Task, () => false, ui, r => { reported = r; return Task.CompletedTask; });
        unplugged.SetException(new IOException("The port 'COM5' does not exist."));
        await WaitFor(() => reported is not null);
        Assert.Contains("COM5", reported);

        var stoppedOnPurpose = false;
        var called = false;
        var stopped = new TaskCompletionSource();
        EndpointWatch.OnStoppedByItself(stopped.Task, () => stoppedOnPurpose, ui, _ => { called = true; return Task.CompletedTask; });
        stoppedOnPurpose = true;
        stopped.SetResult();
        await Task.Delay(100);
        Assert.False(called);
    }

    [Fact]
    public async Task Opening_a_project_stops_a_running_discovery()
    {
        // A scan of every address against a simulator with no devices: each one waits for its timeout.
        var sim = new ModbusSimulator();
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var main = new MainViewModel(new ImmediateDispatcher());
        main.Discovery.Link.Host = "127.0.0.1";
        main.Discovery.Link.Port = ep.Port;
        main.Discovery.TimeoutMs = 300;
        var scan = main.Discovery.StartAsync();
        await WaitFor(() => main.Discovery.IsRunning);

        await main.NewProjectAsync();
        Assert.False(main.Discovery.IsRunning);
        Assert.True(scan.IsCompleted);
        Assert.Equal("Stopped.", main.Discovery.Status);
    }
}
