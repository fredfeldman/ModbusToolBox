using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>
/// One recorded request and what the device did: replied (<see cref="ResponsePdu"/>), sent garbage
/// (<see cref="RawResponse"/>, e.g. a frame with a bad CRC), or stayed silent (both null).
/// </summary>
public sealed record ReplayExchange(byte UnitId, byte[] RequestPdu, byte[]? ResponsePdu, byte[]? RawResponse, double DelayMs)
{
    public bool NoReply => ResponsePdu is null && RawResponse is null;

    public override string ToString() =>
        $"unit {UnitId} {FrameSummary.DescribeRequest(RequestPdu)} → " +
        (ResponsePdu is not null ? FrameSummary.DescribeResponse(ResponsePdu, RequestPdu)
            : RawResponse is not null ? $"garbled reply ({RawResponse.Length} bytes)" : "no reply") +
        $" after {DelayMs:0.#} ms";
}

/// <summary>What a replayed device does with a request the recording doesn't have.</summary>
public enum ReplayUnmatched
{
    /// <summary>No reply, as if the device wasn't there.</summary>
    NoReply,
    /// <summary>Let the device's profile answer it.</summary>
    Profile,
}

/// <summary>
/// Plays the device side of a recorded conversation (PLAN.md §3.3): each request is matched to the next
/// recorded exchange with the same request PDU, and gets the recorded reply, garbled frame or silence,
/// after the recorded reply time. Matching walks forward through the recording and wraps around, so
/// a master that polls in the same order replays the field sequence exactly. Thread-safe.
/// </summary>
public sealed class ReplayScript
{
    private readonly object _gate = new();
    private readonly List<ReplayExchange> _exchanges;
    private int _cursor;

    public ReplayScript(IEnumerable<ReplayExchange> exchanges)
    {
        _exchanges = [.. exchanges];
    }

    public IReadOnlyList<ReplayExchange> Exchanges => _exchanges;

    /// <summary>Wait the recorded reply time before answering (on by default).</summary>
    public bool KeepTiming { get; init; } = true;

    public ReplayUnmatched Unmatched { get; init; } = ReplayUnmatched.NoReply;

    public int Played { get; private set; }
    public int Misses { get; private set; }

    /// <summary>Where the next search starts, 0-based.</summary>
    public int Position
    {
        get { lock (_gate) return _cursor; }
    }

    public void Rewind()
    {
        lock (_gate)
        {
            _cursor = 0;
            Played = Misses = 0;
        }
    }

    /// <summary>The recorded exchange for this request, or null when the recording has none.</summary>
    public ReplayExchange? Next(ReadOnlySpan<byte> requestPdu)
    {
        lock (_gate)
        {
            for (var i = 0; i < _exchanges.Count; i++)
            {
                var index = (_cursor + i) % _exchanges.Count;
                if (!_exchanges[index].RequestPdu.AsSpan().SequenceEqual(requestPdu)) continue;
                _cursor = (index + 1) % _exchanges.Count;
                Played++;
                return _exchanges[index];
            }
            Misses++;
            return null;
        }
    }

    /// <summary>Unit IDs that have requests in the records, most requests first.</summary>
    public static IReadOnlyList<byte> Units(IEnumerable<MonitorRecord> records) =>
        [.. records.Where(r => r.IsRequest && r.UnitId is > 0)
            .GroupBy(r => r.UnitId!.Value)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)];

    /// <summary>
    /// Builds a script from monitor records (live, or read from a capture file). Requests without a paired
    /// reply take the garbled bytes that followed them on the same link, if any, or become "no reply".
    /// </summary>
    public static ReplayScript FromRecords(IEnumerable<MonitorRecord> records, byte? unit = null,
        ReplayUnmatched unmatched = ReplayUnmatched.NoReply, bool keepTiming = true)
    {
        var list = records.OrderBy(r => r.Sequence).ToList();
        var bySequence = list.ToDictionary(r => r.Sequence);
        var exchanges = new List<ReplayExchange>();
        for (var i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (!r.IsRequest || r.Frame is not { } frame || frame.UnitId == ModbusLimits.BroadcastAddress && r.Format != FrameFormat.Tcp) continue;
            if (unit is { } u && frame.UnitId != u) continue;

            if (r.PairedSequence is { } seq && bySequence.TryGetValue(seq, out var reply) && reply.Frame is { } rf)
            {
                exchanges.Add(new(frame.UnitId, frame.Pdu, rf.Pdu, null, reply.ReplyTimeMs ?? 0));
                continue;
            }

            // Garbage right after the request on the same link, before the next request, is the device's reply.
            ReplayExchange? garbled = null;
            for (var j = i + 1; j < list.Count; j++)
            {
                var next = list[j];
                if (next.Link != r.Link) continue;
                if (next.IsRequest) break;
                if (next.Kind == MonitorRecordKind.FramingError && r.Format != FrameFormat.Tcp)
                {
                    garbled = new(frame.UnitId, frame.Pdu, null, next.Bytes, (next.TimestampUs - r.TimestampUs) / 1000.0);
                    break;
                }
            }
            exchanges.Add(garbled ?? new ReplayExchange(frame.UnitId, frame.Pdu, null, null, 0));
        }
        return new ReplayScript(exchanges) { Unmatched = unmatched, KeepTiming = keepTiming };
    }

    /// <summary>Reads a pcap/pcapng capture (e.g. saved from the proxy) and builds a script for one unit.</summary>
    public static ReplayScript FromCapture(string path, byte? unit = null, IReadOnlySet<int>? serverPorts = null,
        ReplayUnmatched unmatched = ReplayUnmatched.NoReply, bool keepTiming = true)
    {
        var monitor = new BusMonitor();
        PacketAnalyzer.AnalyzeFile(path, monitor, serverPorts);
        var records = monitor.Records;
        unit ??= Units(records).FirstOrDefault() is var first and > 0 ? first : null;
        return FromRecords(records, unit, unmatched, keepTiming);
    }
}
