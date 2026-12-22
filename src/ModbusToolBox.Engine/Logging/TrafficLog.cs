using System.Globalization;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Logging;

/// <summary>
/// Writes everything a master sends and receives to a <see cref="RollingLog"/>, one JSON object per line in the
/// same shape as the monitor's .jsonl export: a Request line, then a Response line (with the reply time) or an
/// Event line saying why there was none.
/// </summary>
public sealed class MasterTrafficLog : IDisposable
{
    private readonly RollingLog _log;
    private readonly ModbusMaster _master;
    private readonly string _link;
    private long _sequence;

    public MasterTrafficLog(ModbusMaster master, RollingLog log, string? link = null)
    {
        _master = master;
        _log = log;
        _link = link ?? master.Transport.Description;
        master.Completed += OnCompleted;
    }

    public RollingLog Log => _log;

    private void OnCompleted(ModbusTransaction t)
    {
        foreach (var line in MasterTrafficRecords.From(t, _master.Framing.ToString(), _link, () => Interlocked.Increment(ref _sequence)))
            _log.WriteLine(MonitorExport.ToJsonLine(line));
    }

    public void Dispose() => _master.Completed -= OnCompleted;
}

/// <summary>
/// The records of one master transaction in the monitor's .jsonl shape: a Request, then a Response (with the reply
/// time) or an Event saying why there was none. Used by <see cref="MasterTrafficLog"/> and the API's event stream.
/// </summary>
public static class MasterTrafficRecords
{
    public static List<Dictionary<string, object?>> From(ModbusTransaction t, string format, string link, Func<long> nextSeq)
    {
        var lines = new List<Dictionary<string, object?>>(2);
        var request = nextSeq();
        var requestPdu = t.Request.ToPdu();
        lines.Add(Fields(link, request, t.SentUs, "Frame", format, "Request", t.UnitId, requestPdu[0], t.TransactionId,
            FrameSummary.DescribeRequest(t.Request), t.RequestAdu, attempts: t.Attempts > 1 ? t.Attempts : null));

        if (t.Response is { } response && t.ResponseAdu is { } rx)
        {
            var pdu = response.ToPdu();
            var issues = t.Outcome == TransactionOutcome.InvalidResponse && t.Error is { } e ? new[] { e } : null;
            lines.Add(Fields(link, nextSeq(), t.ReceivedUs ?? t.SentUs, "Frame", format, "Response",
                t.UnitId, pdu[0], t.TransactionId, FrameSummary.DescribeResponse(pdu, requestPdu), rx,
                replyMs: t.RoundTrip?.TotalMilliseconds, paired: request, issues: issues));
        }
        else if (t.Outcome != TransactionOutcome.NoResponseExpected)
        {
            lines.Add(Fields(link, nextSeq(), t.ReceivedUs ?? MonotonicClock.NowUs, "Event", null, null,
                t.UnitId, null, t.TransactionId, $"{t.Outcome}: {t.Error ?? "no reply"}", t.ResponseAdu ?? [], paired: request));
        }
        return lines;
    }

    private static Dictionary<string, object?> Fields(string link, long seq, long monotonicUs, string kind, string? format, string? direction, byte unit, byte? function,
        ushort? tid, string summary, byte[] bytes, double? replyMs = null, long? paired = null, string[]? issues = null, int? attempts = null)
    {
        var us = CaptureClock.FromMonotonic(monotonicUs);
        return new()
        {
            ["seq"] = seq,
            ["time"] = DateTime.UnixEpoch.AddTicks(us * 10).ToString("O", CultureInfo.InvariantCulture),
            ["timestampUs"] = us,
            ["link"] = link,
            ["kind"] = kind,
            ["format"] = format,
            ["direction"] = direction,
            ["unit"] = unit,
            ["function"] = function,
            ["transactionId"] = tid,
            ["summary"] = summary,
            ["replyMs"] = replyMs,
            ["pairedWith"] = paired,
            ["attempts"] = attempts,
            ["issues"] = issues,
            ["bytes"] = Convert.ToHexString(bytes),
        };
    }
}

/// <summary>
/// Writes a bus monitor's records to a <see cref="RollingLog"/> in the monitor's .jsonl format. A record is held
/// back for a short while (the reply timeout plus a second) so the line carries what the monitor learns later:
/// its reply time, its pair and issues such as "no reply". Disposing writes whatever is still held.
/// </summary>
public sealed class MonitorTrafficLog : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<(MonitorRecord Record, long Due)> _held = new();
    private readonly BusMonitor _monitor;
    private readonly RollingLog _log;
    private readonly long _holdMs;
    private readonly Timer _timer;
    private bool _disposed;

    public MonitorTrafficLog(BusMonitor monitor, RollingLog log, TimeSpan? hold = null)
    {
        _monitor = monitor;
        _log = log;
        _holdMs = (long)(hold ?? monitor.Options.ReplyTimeout + TimeSpan.FromSeconds(1)).TotalMilliseconds;
        monitor.RecordAdded += OnRecord;
        _timer = new Timer(_ => Flush(false), null, 250, 250);
    }

    public RollingLog Log => _log;

    private void OnRecord(MonitorRecord r)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _held.Enqueue((r, Environment.TickCount64 + _holdMs));
        }
    }

    /// <summary>Writes held records that are due, or all of them.</summary>
    public void Flush(bool all)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            while (_held.TryPeek(out var h) && (all || h.Due <= now))
            {
                _held.Dequeue();
                _log.WriteLine(MonitorExport.ToJsonLine(h.Record));
            }
        }
    }

    public void Dispose()
    {
        _monitor.RecordAdded -= OnRecord;
        _timer.Dispose();
        Flush(true);
        lock (_gate) _disposed = true;
    }
}
