using System.Diagnostics;
using System.Globalization;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Testing;

/// <summary>One request the soak test repeats.</summary>
public sealed record SoakRequest(byte Unit, ModbusRequest Request)
{
    /// <summary>
    /// Parses <c>table:address[:count]</c>, e.g. <c>holding:0:10</c>, <c>input:100</c>, <c>coils:0:16</c>.
    /// Throws <see cref="FormatException"/>.
    /// </summary>
    public static SoakRequest Parse(string text, byte unit)
    {
        var parts = text.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3) throw new FormatException($"'{text}': use table:address[:count], e.g. holding:0:10.");
        DataTable table;
        try { table = TargetSpecConverter.ParseTable(parts[0]); }
        catch (System.Text.Json.JsonException ex) { throw new FormatException(ex.Message, ex); }
        var address = ParseNumber(parts[1], "address", 0, 65535);
        var count = parts.Length == 3 ? ParseNumber(parts[2], "count", 1, 2000) : 1;
        ModbusRequest r = table switch
        {
            DataTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, (ushort)address, (ushort)count),
            DataTable.DiscreteInputs => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, (ushort)address, (ushort)count),
            DataTable.InputRegisters => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, (ushort)address, (ushort)count),
            _ => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, (ushort)address, (ushort)count),
        };
        if (r.Validate() is { } problem) throw new FormatException($"'{text}': {problem.Message}");
        return new SoakRequest(unit, r);
    }

    private static int ParseNumber(string s, string what, int min, int max)
    {
        var ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            : int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        return ok && v >= min && v <= max ? v : throw new FormatException($"{what} '{s}' must be {min}–{max}.");
    }

    public override string ToString() => Request switch
    {
        ReadRegistersRequest r => $"unit {Unit} FC {(byte)r.Function:D2} {r.StartAddress}×{r.Quantity}",
        ReadBitsRequest b => $"unit {Unit} FC {(byte)b.Function:D2} {b.StartAddress}×{b.Quantity}",
        _ => $"unit {Unit} FC {(byte)Request.Function:D2}",
    };
}

public sealed record SoakOptions
{
    /// <summary>Requests sent in turn. Default: unit 1, holding registers 0–9.</summary>
    public IReadOnlyList<SoakRequest> Requests { get; init; } =
        [new SoakRequest(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 10))];

    /// <summary>Stop after this long. With neither this nor <see cref="Count"/>, runs until cancelled.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Stop after this many requests.</summary>
    public long? Count { get; init; }

    /// <summary>Pause between requests.</summary>
    public TimeSpan Interval { get; init; }

    /// <summary>Pass when at least this percentage of requests is answered (normally or with an exception).</summary>
    public double MinSuccessPercent { get; init; } = 99.9;

    /// <summary>Pass only when the 99th percentile reply time is at most this.</summary>
    public double? MaxP99Ms { get; init; }

    /// <summary>Fail on any exception response (by default exceptions count as answered).</summary>
    public bool FailOnExceptions { get; init; }

    /// <summary>How often the progress callback runs.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Baud rate, for the hints (serial links).</summary>
    public int? BaudRate { get; init; }

    /// <summary>Parses a soak duration: 90, 90s, 15m, 8h, 1h30m or hh:mm:ss. Throws <see cref="FormatException"/>.</summary>
    public static TimeSpan ParseDuration(string text)
    {
        var t = text.Trim();
        if (t.Contains(':') && TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var span) && span > TimeSpan.Zero) return span;
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+)s?)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (t.Length == 0 || !m.Success) throw new FormatException($"'{text}': use e.g. 90s, 15m, 8h, 1h30m or 01:30:00.");
        int G(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var result = new TimeSpan(G("h"), G("m"), G("s"));
        return result > TimeSpan.Zero ? result : throw new FormatException("The duration must be more than 0.");
    }
}

/// <summary>
/// Long-running soak test (PLAN.md §3.8): polls for hours and reports success rate, latency
/// min/avg/max/percentiles and error counts by type, with plain-language hints at the end.
/// Cancelling ends the soak early; the report still covers what ran.
/// </summary>
public static class SoakTest
{
    public static async Task<TestReport> RunAsync(ModbusMaster master, SoakOptions options,
        Action<LinkStatisticsSnapshot>? progress = null, LinkStatistics? statistics = null, CancellationToken ct = default)
    {
        if (options.Requests.Count == 0) throw new ArgumentException("A soak test needs at least one request.", nameof(options));
        var stats = statistics ?? new LinkStatistics();
        stats.Reset();
        var started = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        var lastProgress = TimeSpan.Zero;
        long n = 0;
        var stoppedEarly = false;
        using (stats.Attach(master))
        {
            try
            {
                while ((options.Duration is null || clock.Elapsed < options.Duration) && (options.Count is null || n < options.Count))
                {
                    var r = options.Requests[(int)(n % options.Requests.Count)];
                    await master.ExecuteAsync(r.Unit, r.Request, ct).ConfigureAwait(false);
                    n++;
                    if (progress is not null && clock.Elapsed - lastProgress >= options.ProgressInterval)
                    {
                        lastProgress = clock.Elapsed;
                        progress(stats.Snapshot());
                    }
                    if (options.Interval > TimeSpan.Zero) await Task.Delay(options.Interval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                stoppedEarly = true;
            }
        }
        var s = stats.Snapshot();
        return BuildReport(master, options, s, started, clock.Elapsed, stoppedEarly);
    }

    /// <summary>h:mm:ss with every hour counted, so a run of more than a day isn't shown modulo 24 h.</summary>
    public static string FormatDuration(TimeSpan d) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}");

    public static TestReport BuildReport(ModbusMaster master, SoakOptions options, LinkStatisticsSnapshot s,
        DateTimeOffset started, TimeSpan duration, bool stoppedEarly)
    {
        static string F(double? v, string unit = " ms") => v is { } x ? x.ToString("0.00", CultureInfo.InvariantCulture) + unit : "–";
        var cases = new List<TestCaseResult>();
        var rate = s.SuccessRate;
        cases.Add(new TestCaseResult
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"Success rate ≥ {options.MinSuccessPercent:0.###}%"),
            Group = "Criteria",
            Status = s.Expected > 0 && rate >= options.MinSuccessPercent ? TestStatus.Passed : TestStatus.Failed,
            Message = s.Expected == 0 ? "No requests were sent." : string.Create(CultureInfo.InvariantCulture, $"{rate:0.####}% of {s.Expected} requests answered"),
        });
        if (options.MaxP99Ms is { } p99)
            cases.Add(new TestCaseResult
            {
                Name = string.Create(CultureInfo.InvariantCulture, $"99th percentile reply ≤ {p99:0.#} ms"),
                Group = "Criteria",
                Status = s.P99Ms is { } v && v <= p99 ? TestStatus.Passed : TestStatus.Failed,
                Message = $"p99 {F(s.P99Ms)}",
            });
        if (options.FailOnExceptions)
            cases.Add(new TestCaseResult
            {
                Name = "No exception responses",
                Group = "Criteria",
                Status = s.ExceptionCount == 0 ? TestStatus.Passed : TestStatus.Failed,
                Message = s.ExceptionCount == 0 ? "None" : string.Join(", ", s.Exceptions.Select(e => $"{(byte)e.Key:X2} {e.Key} ×{e.Value}")),
            });

        var link = LinkContext.For(master, options.BaudRate);
        var notes = new List<string>
        {
            $"Requests: {string.Join("; ", options.Requests)}" + (options.Interval > TimeSpan.Zero ? $", {options.Interval.TotalMilliseconds:0} ms apart" : ", back to back") + ".",
        };
        if (stoppedEarly) notes.Add($"Stopped by the user after {FormatDuration(duration)}.");
        notes.AddRange(FaultHints.Analyse(s, link).Select(h => h.ToString()));

        var total = Math.Max(1, s.Expected);
        var histTotal = Math.Max(1, s.Histogram.Sum(b => b.Count));
        return new TestReport
        {
            Name = "Soak test",
            Kind = "soak",
            Target = $"{master.Transport.Description}, {master.Framing} framing",
            Started = started,
            Duration = duration,
            Cases = cases,
            Notes = notes,
            Sections =
            [
                new ReportSection("Statistics", ["Metric", "Value"],
                [
                    ["Requests", s.Requests.ToString(CultureInfo.InvariantCulture)],
                    ["Answered normally", s.Successes.ToString(CultureInfo.InvariantCulture)],
                    ["Exception replies", s.ExceptionCount.ToString(CultureInfo.InvariantCulture)],
                    ["Success rate", string.Create(CultureInfo.InvariantCulture, $"{rate:0.####}%")],
                    ["Retries", s.Retries.ToString(CultureInfo.InvariantCulture)],
                    ["Reply time min / avg / max", $"{F(s.MinMs, "")} / {F(s.AverageMs, "")} / {F(s.MaxMs)}"],
                    ["Reply time p50 / p95 / p99", $"{F(s.P50Ms, "")} / {F(s.P95Ms, "")} / {F(s.P99Ms)}"],
                    ["Requests per second", string.Create(CultureInfo.InvariantCulture, $"{(duration.TotalSeconds > 0 ? s.Requests / duration.TotalSeconds : 0):0.0}")],
                ]),
                new ReportSection("Errors by type", ["Type", "Count", "% of requests"],
                    [.. s.ErrorCounts().Where(e => e.Count > 0).Select(e => (IReadOnlyList<string>)
                        [e.Name, e.Count.ToString(CultureInfo.InvariantCulture), (100.0 * e.Count / total).ToString("0.###", CultureInfo.InvariantCulture)])]),
                new ReportSection("Reply time histogram", ["Range", "Replies", "%"],
                    [.. s.Histogram.Where(b => b.Count > 0).Select(b => (IReadOnlyList<string>)
                        [b.Label, b.Count.ToString(CultureInfo.InvariantCulture), (100.0 * b.Count / histTotal).ToString("0.##", CultureInfo.InvariantCulture)])]),
            ],
        };
    }
}
