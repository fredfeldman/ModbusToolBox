using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests;

public class PollerTests
{
    [Fact]
    public async Task Polls_each_group_on_its_interval()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp);
        rig.Sim.Devices[1].Data.WriteRegisters(DataTable.HoldingRegisters, 0, [11, 22]);
        rig.Sim.Devices[1].Data.WriteBits(DataTable.Coils, 0, [true]);
        await using var poller = new Poller(rig.Master);

        var fast = new PollGroup { Name = "fast", Start = 0, Count = 2, Interval = TimeSpan.FromMilliseconds(50) };
        var slow = new PollGroup { Name = "slow", Function = FunctionCode.ReadCoils, Count = 1, Interval = TimeSpan.FromMilliseconds(400) };
        var off = new PollGroup { Name = "off", Enabled = false };
        var results = new List<PollResult>();
        poller.Polled += r => { lock (results) results.Add(r); };
        poller.SetGroups([fast, slow, off]);
        poller.Start();
        await Task.Delay(700);
        await poller.StopAsync();

        lock (results)
        {
            var fastCount = results.Count(r => r.Group.Id == fast.Id);
            var slowCount = results.Count(r => r.Group.Id == slow.Id);
            Assert.InRange(fastCount, 6, 16);
            Assert.InRange(slowCount, 1, 3);
            Assert.DoesNotContain(results, r => r.Group.Id == off.Id);
            Assert.Equal(new ushort[] { 11, 22 }, results.First(r => r.Group.Id == fast.Id).Registers);
            Assert.Equal(new[] { true }, results.First(r => r.Group.Id == slow.Id).Bits);
        }
        var stats = poller.StatisticsFor(fast.Id);
        Assert.Equal(stats.Polls, stats.Successes);
        Assert.True(stats.AverageRoundTripMs > 0);
    }

    [Fact]
    public async Task A_throwing_completed_listener_doesnt_fail_the_transaction()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp);
        var failures = new List<Exception>();
        var seen = 0;
        rig.Master.Completed += _ => throw new InvalidOperationException("listener broke");
        rig.Master.Completed += _ => Interlocked.Increment(ref seen);
        rig.Master.HandlerFailed += ex => { lock (failures) failures.Add(ex); };

        await using var poller = new Poller(rig.Master);
        var result = await poller.PollOnceAsync(new PollGroup { Count = 1 });
        Assert.Equal(TransactionOutcome.Success, result.Transaction.Outcome);
        Assert.Equal(1, seen); // the next listener still ran
        Assert.Equal("listener broke", Assert.Single(failures).Message);
    }

    [Fact]
    public async Task Statistics_count_exceptions_and_timeouts()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp,
            new MasterOptions { ResponseTimeout = TimeSpan.FromMilliseconds(150) });
        await using var poller = new Poller(rig.Master);
        var group = new PollGroup { Count = 1 };
        poller.SetGroups([group]);

        rig.Sim.Faults.Add(FaultRule.Parse("exception=2,times=1"));
        rig.Sim.Faults.Add(FaultRule.Parse("drop,every=2,times=1"));
        await poller.PollOnceAsync(group); // exception
        await poller.PollOnceAsync(group); // dropped -> timeout
        var last = await poller.PollOnceAsync(group);

        Assert.Equal(new PollStatistics().Polls + 3, last.Statistics.Polls);
        Assert.Equal(1, last.Statistics.Exceptions);
        Assert.Equal(1, last.Statistics.Timeouts);
        Assert.Equal(1, last.Statistics.Successes);

        // Replacing groups keeps statistics for the same Id.
        poller.SetGroups([group with { Count = 2 }]);
        Assert.Equal(3, poller.StatisticsFor(group.Id).Polls);
    }

    [Fact]
    public async Task A_throwing_handler_doesnt_stop_polling()
    {
        await using var rig = await SimulatorIntegrationTests.Start(Link.Tcp, FramingMode.Tcp);
        await using var poller = new Poller(rig.Master);
        var good = 0;
        var failures = 0;
        poller.Polled += _ => throw new InvalidOperationException("broken view");
        poller.Polled += _ => Interlocked.Increment(ref good);
        poller.HandlerFailed += _ => Interlocked.Increment(ref failures);
        poller.HandlerFailed += _ => throw new InvalidOperationException("broken error log"); // doesn't stop polling either
        poller.SetGroups([new PollGroup { Count = 1, Interval = TimeSpan.FromMilliseconds(30) }]);
        poller.Start();
        await Task.Delay(300);
        Assert.True(poller.IsRunning);
        await poller.StopAsync();
        Assert.True(good >= 3, $"{good} polls reached the second handler");
        Assert.True(failures >= 3);
    }
}
