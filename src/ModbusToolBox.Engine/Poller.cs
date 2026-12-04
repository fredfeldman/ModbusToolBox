using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine;

/// <summary>A block of coils, inputs or registers read on a schedule (PLAN.md §3.1 poll groups).</summary>
public sealed record PollGroup
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Group";
    public byte UnitId { get; init; } = 1;

    /// <summary>FC 01, 02, 03 or 04.</summary>
    public FunctionCode Function { get; init; } = FunctionCode.ReadHoldingRegisters;
    public ushort Start { get; init; }
    public ushort Count { get; init; } = 10;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    public bool Enabled { get; init; } = true;

    public bool IsBits => Function is FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs;

    public ModbusRequest ToRequest() => IsBits
        ? new ReadBitsRequest(Function, Start, Count)
        : new ReadRegistersRequest(Function, Start, Count);
}

/// <summary>Running totals for one poll group.</summary>
public sealed record PollStatistics
{
    public long Polls { get; init; }
    public long Successes { get; init; }
    public long Exceptions { get; init; }
    public long Timeouts { get; init; }
    public long OtherErrors { get; init; }
    public TimeSpan? LastRoundTrip { get; init; }
    public double AverageRoundTripMs { get; init; }
    public TimeSpan? MaxRoundTrip { get; init; }

    internal PollStatistics Add(ModbusTransaction t)
    {
        var s = this with { Polls = Polls + 1 };
        s = t.Outcome switch
        {
            TransactionOutcome.Success => s with { Successes = Successes + 1 },
            TransactionOutcome.ExceptionResponse => s with { Exceptions = Exceptions + 1 },
            TransactionOutcome.Timeout => s with { Timeouts = Timeouts + 1 },
            _ => s with { OtherErrors = OtherErrors + 1 },
        };
        if (t.RoundTrip is { } rtt && t.Outcome is TransactionOutcome.Success or TransactionOutcome.ExceptionResponse)
        {
            var answered = s.Successes + s.Exceptions;
            s = s with
            {
                LastRoundTrip = rtt,
                AverageRoundTripMs = AverageRoundTripMs + (rtt.TotalMilliseconds - AverageRoundTripMs) / answered,
                MaxRoundTrip = MaxRoundTrip is { } m && m > rtt ? m : rtt,
            };
        }
        return s;
    }
}

/// <summary>Result of one poll: the transaction and, on success, the values read.</summary>
public sealed record PollResult(PollGroup Group, ModbusTransaction Transaction, PollStatistics Statistics)
{
    public ushort[]? Registers => (Transaction.Response as ReadRegistersResponse)?.Values;
    public bool[]? Bits => (Transaction.Response as ReadBitsResponse)?.Values;
}

/// <summary>
/// Polls a set of groups on one master, each on its own interval. Requests go out one at a time
/// (the master serializes them); a group that falls behind is polled again as soon as possible
/// rather than in a burst. Groups can be replaced while running.
/// </summary>
public sealed class Poller(ModbusMaster master) : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, (PollGroup Group, long DueUs, PollStatistics Stats)> _groups = [];
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ModbusMaster Master { get; } = master;
    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Raised after every poll, on a background thread.</summary>
    public event Action<PollResult>? Polled;

    /// <summary>Replaces the group list. Existing groups (same Id) keep their statistics and schedule.</summary>
    public void SetGroups(IEnumerable<PollGroup> groups)
    {
        lock (_lock)
        {
            var now = MonotonicClock.NowUs;
            var next = new Dictionary<Guid, (PollGroup, long, PollStatistics)>();
            foreach (var g in groups)
                next[g.Id] = _groups.TryGetValue(g.Id, out var old) ? (g, old.DueUs, old.Stats) : (g, now, new PollStatistics());
            _groups.Clear();
            foreach (var (id, v) in next) _groups[id] = v;
            _changed.TrySetResult();
        }
    }

    public IReadOnlyList<PollGroup> Groups
    {
        get { lock (_lock) return _groups.Values.Select(v => v.Group).ToArray(); }
    }

    public PollStatistics StatisticsFor(Guid id)
    {
        lock (_lock) return _groups.TryGetValue(id, out var v) ? v.Stats : new PollStatistics();
    }

    public void ResetStatistics()
    {
        lock (_lock)
            foreach (var id in _groups.Keys.ToArray())
                _groups[id] = _groups[id] with { Stats = new PollStatistics() };
    }

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(ct));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is not null) await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
    }

    /// <summary>Polls one group now, outside the schedule (also updates its statistics if it's in the list).</summary>
    public async Task<PollResult> PollOnceAsync(PollGroup group, CancellationToken ct = default)
    {
        var t = await Master.ExecuteAsync(group.UnitId, group.ToRequest(), ct).ConfigureAwait(false);
        PollStatistics stats;
        lock (_lock)
        {
            if (_groups.TryGetValue(group.Id, out var entry))
            {
                stats = entry.Stats.Add(t);
                _groups[group.Id] = entry with { Stats = stats };
            }
            else stats = new PollStatistics().Add(t);
        }
        var result = new PollResult(group, t, stats);
        RaisePolled(result);
        return result;
    }

    /// <summary>Raised when a <see cref="Polled"/> handler throws; polling carries on.</summary>
    public event Action<Exception>? HandlerFailed;

    private void RaisePolled(PollResult result)
    {
        if (Polled is null) return;
        foreach (var handler in Polled.GetInvocationList().Cast<Action<PollResult>>())
        {
            try { handler(result); }
            catch (Exception ex)
            {
                try { HandlerFailed?.Invoke(ex); } catch (Exception) { /* a failing error handler mustn't stop polling either */ }
            }
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            PollGroup? due = null;
            long waitUs;
            Task changed;
            lock (_lock)
            {
                changed = _changed.Task;
                var now = MonotonicClock.NowUs;
                var next = _groups.Values.Where(v => v.Group.Enabled).OrderBy(v => v.DueUs).FirstOrDefault();
                if (next.Group is null) waitUs = -1;
                else if (next.DueUs <= now) { due = next.Group; waitUs = 0; }
                else waitUs = next.DueUs - now;
            }

            if (due is null)
            {
                var delay = waitUs < 0 ? Task.Delay(Timeout.Infinite, ct) : Task.Delay(TimeSpan.FromMicroseconds(waitUs), ct);
                await Task.WhenAny(delay, changed).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_lock)
                    if (_changed.Task.IsCompleted) _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                continue;
            }

            await PollOnceAsync(due, ct).ConfigureAwait(false);
            lock (_lock)
            {
                if (_groups.TryGetValue(due.Id, out var entry))
                {
                    var now = MonotonicClock.NowUs;
                    var next = entry.DueUs + (long)entry.Group.Interval.TotalMicroseconds;
                    _groups[due.Id] = entry with { DueUs = Math.Max(next, now) };
                }
            }
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
