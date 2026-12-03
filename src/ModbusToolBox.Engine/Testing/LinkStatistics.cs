using System.Globalization;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Testing;

/// <summary>One bar of the latency histogram: replies with a round trip from <see cref="FromMs"/> up to (not including) <see cref="ToMs"/>.</summary>
public sealed record LatencyBucket(double FromMs, double? ToMs, long Count)
{
    public string Label => ToMs is { } to ? $"{FromMs:0.#}–{to:0.#} ms" : $"≥ {FromMs:0.#} ms";
}

/// <summary>One second of traffic, for the trend chart.</summary>
public sealed record TrendPoint(long Second, int Requests, int Errors, double? AverageMs);

/// <summary>Recent values of one register or bit, for the value trend.</summary>
public sealed record ValueTrend(byte Unit, FunctionCode Function, ushort Address, IReadOnlyList<(double Seconds, ushort Value)> Samples)
{
    public string Name => $"unit {Unit} {Table} {Address}";

    public string Table => Function switch
    {
        FunctionCode.ReadCoils => "coil",
        FunctionCode.ReadDiscreteInputs => "input bit",
        FunctionCode.ReadInputRegisters => "input reg",
        _ => "holding",
    };
}

/// <summary>A copy of the counters at one moment. Rates are percentages of requests.</summary>
public sealed record LinkStatisticsSnapshot
{
    public long Requests { get; init; }
    public long Replies { get; init; }
    public long Successes { get; init; }
    public long Timeouts { get; init; }
    public long InvalidReplies { get; init; }
    public long TransportErrors { get; init; }
    public long Broadcasts { get; init; }

    /// <summary>Exception replies by code [MB-AP] §7.</summary>
    public IReadOnlyDictionary<ExceptionCode, long> Exceptions { get; init; } = new Dictionary<ExceptionCode, long>();
    public long ExceptionCount => Exceptions.Values.Sum();

    /// <summary>Extra attempts made after a timeout or bad reply.</summary>
    public long Retries { get; init; }

    public long ChecksumErrors { get; init; }

    /// <summary>Other framing errors: noise, incomplete or over-long frames, bad MBAP length.</summary>
    public long FramingErrors { get; init; }

    /// <summary>Complete frames that weren't the reply being waited for (late replies, another master, wrong unit).</summary>
    public long UnexpectedFrames { get; init; }

    public double? MinMs { get; init; }
    public double? AverageMs { get; init; }
    public double? MaxMs { get; init; }
    public double? P50Ms { get; init; }
    public double? P95Ms { get; init; }
    public double? P99Ms { get; init; }

    public IReadOnlyList<LatencyBucket> Histogram { get; init; } = [];
    public IReadOnlyList<TrendPoint> Trend { get; init; } = [];
    public IReadOnlyList<ValueTrend> Values { get; init; } = [];
    public TimeSpan Elapsed { get; init; }

    /// <summary>Requests that expected a reply.</summary>
    public long Expected => Requests - Broadcasts;

    /// <summary>Requests answered normally or with an exception (the device understood them), as a percentage of those expecting a reply.</summary>
    public double SuccessRate => Expected == 0 ? 100 : 100.0 * (Successes + ExceptionCount) / Expected;

    public double Percent(long n) => Expected == 0 ? 0 : 100.0 * n / Expected;

    /// <summary>Errors of every kind, as the dashboard and soak report list them.</summary>
    public IEnumerable<(string Name, long Count)> ErrorCounts()
    {
        yield return ("Timeouts", Timeouts);
        yield return ("Invalid replies", InvalidReplies);
        yield return ("Link errors", TransportErrors);
        yield return ("CRC/LRC errors", ChecksumErrors);
        yield return ("Other framing errors", FramingErrors);
        yield return ("Unexpected frames", UnexpectedFrames);
        foreach (var (code, n) in Exceptions.OrderBy(e => e.Key))
            yield return ($"Exception {(byte)code:X2} {code}", n);
    }

    public string LatencyText => AverageMs is null
        ? "no replies yet"
        : string.Create(CultureInfo.InvariantCulture,
            $"min {MinMs:0.0} / avg {AverageMs:0.0} / max {MaxMs:0.0} ms, p50 {P50Ms:0.0} p95 {P95Ms:0.0} p99 {P99Ms:0.0} ms");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Requests} requests, {SuccessRate:0.###}% answered, {Timeouts} timeouts, {ExceptionCount} exceptions, {ChecksumErrors} CRC/LRC, {Retries} retries; {LatencyText}");
}

/// <summary>
/// Live counters for one link (PLAN.md §3.9): requests, replies, timeouts, checksum errors,
/// exceptions by code, retries, latency percentiles and histogram, per-second trend and recent
/// register values. Fed from <see cref="ModbusMaster.Completed"/>. Thread-safe.
/// </summary>
public sealed class LinkStatistics
{
    /// <summary>Histogram bar edges in ms; the last bar is open-ended.</summary>
    public static readonly double[] BucketEdgesMs = [0, 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000];

    private const int MaxSamples = 1_000_000;
    private const int TrendSeconds = 300;
    private const int ValueSamples = 300;
    private const int MaxValueTrends = 64;

    private readonly object _gate = new();
    private readonly Random _random = new(1);
    private readonly List<double> _latencies = [];
    private readonly long[] _buckets = new long[BucketEdgesMs.Length];
    private readonly Dictionary<ExceptionCode, long> _exceptions = [];
    private readonly Queue<TrendPoint> _trend = new();
    private readonly Dictionary<(byte, FunctionCode, ushort), Queue<(double, ushort)>> _values = [];
    private long _startUs;
    private long _seen;
    private double _sum, _min = double.MaxValue, _max;
    private long _requests, _replies, _successes, _timeouts, _invalid, _transport, _broadcasts, _retries, _checksum, _framing, _unexpected;
    private (long Second, int Requests, int Errors, double Sum, int Replies) _current = (-1, 0, 0, 0, 0);

    public LinkStatistics() => _startUs = MonotonicClock.NowUs;

    /// <summary>Subscribes to a master; dispose the result to stop.</summary>
    public IDisposable Attach(ModbusMaster master)
    {
        master.Completed += Record;
        return new Detach(() => master.Completed -= Record);
    }

    private sealed class Detach(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    public void Reset()
    {
        lock (_gate)
        {
            _latencies.Clear();
            Array.Clear(_buckets);
            _exceptions.Clear();
            _trend.Clear();
            _values.Clear();
            _startUs = MonotonicClock.NowUs;
            _seen = 0;
            _sum = 0; _min = double.MaxValue; _max = 0;
            _requests = _replies = _successes = _timeouts = _invalid = _transport = _broadcasts = _retries = _checksum = _framing = _unexpected = 0;
            _current = (-1, 0, 0, 0, 0);
        }
    }

    public void Record(ModbusTransaction t)
    {
        lock (_gate)
        {
            _requests++;
            _retries += Math.Max(0, t.Attempts - 1);
            var error = false;
            switch (t.Outcome)
            {
                case TransactionOutcome.Success: _successes++; _replies++; break;
                case TransactionOutcome.ExceptionResponse:
                    _replies++;
                    if (t.Response is ExceptionResponse e) _exceptions[e.Code] = _exceptions.GetValueOrDefault(e.Code) + 1;
                    break;
                case TransactionOutcome.Timeout: _timeouts++; error = true; break;
                case TransactionOutcome.InvalidResponse: _invalid++; _replies++; error = true; break;
                case TransactionOutcome.TransportError: _transport++; error = true; break;
                case TransactionOutcome.NoResponseExpected: _broadcasts++; break;
            }
            foreach (var ev in t.OtherEvents)
            {
                switch (ev)
                {
                    case FramingError { Kind: FramingErrorKind.CrcError or FramingErrorKind.LrcError }: _checksum++; break;
                    case FramingError: _framing++; break;
                    case FrameReceived: _unexpected++; break;
                }
            }

            double? ms = t.Outcome is TransactionOutcome.Success or TransactionOutcome.ExceptionResponse && t.RoundTrip is { } rt ? rt.TotalMilliseconds : null;
            if (ms is { } v)
            {
                _sum += v;
                _min = Math.Min(_min, v);
                _max = Math.Max(_max, v);
                _seen++;
                if (_latencies.Count < MaxSamples) _latencies.Add(v);
                else if (_random.NextInt64(_seen) is var j && j < MaxSamples) _latencies[(int)j] = v; // reservoir sample
                var b = Array.FindLastIndex(BucketEdgesMs, edge => v >= edge);
                _buckets[Math.Max(0, b)]++;
            }

            var second = (MonotonicClock.NowUs - _startUs) / 1_000_000;
            if (second != _current.Second)
            {
                FlushSecond();
                _current = (second, 0, 0, 0, 0);
            }
            _current.Requests++;
            if (error) _current.Errors++;
            if (ms is { } m) { _current.Sum += m; _current.Replies++; }

            if (t.Response is ReadRegistersResponse rr && t.Request is ReadRegistersRequest rq) AddValues(t.UnitId, rq.Function, rq.StartAddress, rr.Values);
            else if (t.Response is ReadBitsResponse br && t.Request is ReadBitsRequest bq)
                AddValues(t.UnitId, bq.Function, bq.StartAddress, br.Values.Take(bq.Quantity).Select(b => b ? (ushort)1 : (ushort)0).ToArray());
        }
    }

    private void FlushSecond()
    {
        if (_current.Second < 0) return;
        _trend.Enqueue(new TrendPoint(_current.Second, _current.Requests, _current.Errors, _current.Replies > 0 ? _current.Sum / _current.Replies : null));
        while (_trend.Count > TrendSeconds) _trend.Dequeue();
    }

    private void AddValues(byte unit, FunctionCode fc, ushort start, ushort[] values)
    {
        var seconds = (MonotonicClock.NowUs - _startUs) / 1e6;
        for (var i = 0; i < values.Length && start + i <= ushort.MaxValue; i++)
        {
            var key = (unit, fc, (ushort)(start + i));
            if (!_values.TryGetValue(key, out var q))
            {
                if (_values.Count >= MaxValueTrends) continue;
                _values[key] = q = new Queue<(double, ushort)>();
            }
            q.Enqueue((seconds, values[i]));
            while (q.Count > ValueSamples) q.Dequeue();
        }
    }

    public LinkStatisticsSnapshot Snapshot()
    {
        lock (_gate)
        {
            var sorted = _latencies.ToArray();
            Array.Sort(sorted);
            double? P(double q) => sorted.Length == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];
            var trend = _trend.ToList();
            if (_current.Second >= 0)
                trend.Add(new TrendPoint(_current.Second, _current.Requests, _current.Errors, _current.Replies > 0 ? _current.Sum / _current.Replies : null));
            return new LinkStatisticsSnapshot
            {
                Requests = _requests,
                Replies = _replies,
                Successes = _successes,
                Timeouts = _timeouts,
                InvalidReplies = _invalid,
                TransportErrors = _transport,
                Broadcasts = _broadcasts,
                Exceptions = new Dictionary<ExceptionCode, long>(_exceptions),
                Retries = _retries,
                ChecksumErrors = _checksum,
                FramingErrors = _framing,
                UnexpectedFrames = _unexpected,
                MinMs = _seen == 0 ? null : _min,
                MaxMs = _seen == 0 ? null : _max,
                AverageMs = _seen == 0 ? null : _sum / _seen,
                P50Ms = P(0.50),
                P95Ms = P(0.95),
                P99Ms = P(0.99),
                Histogram = [.. BucketEdgesMs.Select((edge, i) => new LatencyBucket(edge, i + 1 < BucketEdgesMs.Length ? BucketEdgesMs[i + 1] : null, _buckets[i]))],
                Trend = trend,
                Values = [.. _values.Select(kv => new ValueTrend(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value.ToArray()))
                    .OrderBy(v => v.Unit).ThenBy(v => v.Function).ThenBy(v => v.Address)],
                Elapsed = TimeSpan.FromMicroseconds(MonotonicClock.NowUs - _startUs),
            };
        }
    }
}
