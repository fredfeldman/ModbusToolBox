using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.ViewModels;

public enum TestMode { Sequence, Compliance, Soak }

/// <summary>One line of the results grid.</summary>
public sealed record TestResultRow(TestCaseResult Result)
{
    public string Status => Result.Status switch { TestStatus.Passed => "PASS", TestStatus.Failed => "FAIL", TestStatus.Error => "ERROR", _ => "SKIP" };
    public bool IsProblem => Result.Status is TestStatus.Failed or TestStatus.Error;
    public bool IsSkipped => Result.Status == TestStatus.Skipped;
    public string Name => Result.Name;
    public string Group => Result.Group;
    public string Message => Result.Message;
    public string Spec => Result.SpecRef ?? "";
    public string Time => $"{Result.Duration.TotalMilliseconds:0} ms";
    public string Details => string.Join(Environment.NewLine, Result.Details);
}

/// <summary>
/// The Tests tab (PLAN.md §3.8): run a test sequence, the compliance check or a soak test against a
/// link, see each result as it comes, and save the report as JUnit XML or HTML.
/// </summary>
public sealed partial class TestsViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public TestsViewModel(IUiDispatcher ui) => _ui = ui;

    public LinkSettingsViewModel Link { get; } = new();

    [ObservableProperty] private int _timeoutMs = 1000;
    [ObservableProperty] private int _retries;
    [ObservableProperty] private string _unit = "1";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSequence), nameof(IsCompliance), nameof(IsSoak))]
    private TestMode _mode = TestMode.Compliance;

    public bool IsSequence { get => Mode == TestMode.Sequence; set { if (value) Mode = TestMode.Sequence; } }
    public bool IsCompliance { get => Mode == TestMode.Compliance; set { if (value) Mode = TestMode.Compliance; } }
    public bool IsSoak { get => Mode == TestMode.Soak; set { if (value) Mode = TestMode.Soak; } }

    // ---- sequence ----
    [ObservableProperty] private string _sequencePath = "";
    [ObservableProperty] private string _sequenceInfo = "Choose a test sequence file (.json). Examples are in the 'sequences' folder.";

    // ---- compliance ----
    [ObservableProperty] private int _address;
    [ObservableProperty] private bool _useInputRegisters;
    [ObservableProperty] private string _unmappedAddress = "";
    [ObservableProperty] private bool _allowWrites;
    [ObservableProperty] private int _samples = 20;
    [ObservableProperty] private string _maxReplyMs = "";

    // ---- soak ----
    [ObservableProperty] private string _soakReads = "holding:0:10";
    [ObservableProperty] private string _soakDuration = "10m";
    [ObservableProperty] private string _soakCount = "";
    [ObservableProperty] private int _soakIntervalMs;
    [ObservableProperty] private double _minSuccessPercent = 99.9;
    [ObservableProperty] private string _maxP99Ms = "";
    [ObservableProperty] private bool _failOnExceptions;
    [ObservableProperty] private string _soakProgress = "";

    // ---- results ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))] private bool _isRunning;
    [ObservableProperty] private string _status = "Ready.";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasReport))] private TestReport? _report;
    [ObservableProperty] private TestResultRow? _selectedResult;

    public bool IsIdle => !IsRunning;
    public bool HasReport => Report is not null;
    public ObservableCollection<TestResultRow> Results { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];

    /// <summary>Counters of the current or last run, for the dashboard.</summary>
    public LinkStatistics Statistics { get; } = new();
    public LinkContext? LinkContext { get; private set; }

    partial void OnSequencePathChanged(string value) => DescribeSequence();

    public void DescribeSequence()
    {
        if (string.IsNullOrWhiteSpace(SequencePath)) return;
        try
        {
            var seq = TestSequence.Load(SequencePath);
            SequenceInfo = $"{seq.Name}: {seq.Steps.Count} step(s){(seq.Profile is { } p ? $", profile {p}" : "")}, unit {seq.Unit}." +
                           (seq.Description is { } d ? " " + d : "");
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or JsonException)
        {
            SequenceInfo = ex.Message;
        }
    }

    [RelayCommand]
    public Task RunAsync()
    {
        if (IsRunning) return _run ?? Task.CompletedTask;
        Results.Clear();
        Notes.Clear();
        Report = null;
        Summary = "";
        SoakProgress = "";
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Status = $"Running the {Mode.ToString().ToLowerInvariant()}{(Mode == TestMode.Soak ? " test" : Mode == TestMode.Compliance ? " check" : "")} on {Link.Describe()}…";
        _run = RunCoreAsync(_cts.Token);
        return _run;
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        ModbusMaster? master = null;
        try
        {
            var unit = ParseUnit();
            TestSequence? sequence = null;
            if (Mode == TestMode.Sequence)
                sequence = TestSequence.Load(string.IsNullOrWhiteSpace(SequencePath) ? throw new FormatException("Choose a test sequence file.") : SequencePath);
            var soak = Mode == TestMode.Soak ? BuildSoakOptions(unit ?? 1) : null;
            var compliance = Mode == TestMode.Compliance ? BuildComplianceOptions(unit ?? 1) : null;

            var transport = Link.CreateTransport();
            master = new ModbusMaster(transport, Link.Framing, new MasterOptions
            {
                ResponseTimeout = TimeSpan.FromMilliseconds(Math.Max(10, sequence?.TimeoutMs ?? TimeoutMs)),
                Retries = Math.Max(0, Retries),
                SerialTiming = Link.Timing,
            });
            LinkContext = Engine.Testing.LinkContext.For(master, Link.IsSerial ? Link.BaudRate : null);
            void OnResult(TestCaseResult r) => _ui.Post(() => Results.Add(new TestResultRow(r)));

            TestReport report;
            switch (Mode)
            {
                case TestMode.Sequence:
                    Statistics.Reset();
                    using (Statistics.Attach(master))
                        report = await TestSequenceRunner.RunAsync(sequence!, master, unit, OnResult, ct);
                    break;
                case TestMode.Compliance:
                    Statistics.Reset();
                    using (Statistics.Attach(master))
                        report = await ComplianceCheck.RunAsync(master, compliance!, OnResult, ct);
                    break;
                default:
                    report = await SoakTest.RunAsync(master, soak!, s => _ui.Post(() => SoakProgress = $"{SoakTest.FormatDuration(s.Elapsed)}  {s}"), Statistics, ct);
                    _ui.Post(() =>
                    {
                        foreach (var c in report.Cases) Results.Add(new TestResultRow(c));
                        SoakProgress = Statistics.Snapshot().ToString();
                    });
                    break;
            }
            _ui.Post(() =>
            {
                Report = report;
                foreach (var n in report.Notes) Notes.Add(n);
                foreach (var s in report.Sections)
                    foreach (var row in s.Rows) Notes.Add($"{s.Title}: {string.Join("  ", row)}");
                Summary = report.Summary;
                Status = report.Success ? "Passed." : report.Cancelled ? "Stopped." : "Failed — see the results.";
            });
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Security.Authentication.AuthenticationException or FormatException or IOException or UnauthorizedAccessException or TimeoutException
                                       or System.Net.Sockets.SocketException or InvalidOperationException or ArgumentException or JsonException)
        {
            _ui.Post(() => Status = $"Couldn't run: {ex.Message}");
        }
        finally
        {
            if (master is not null) await master.DisposeAsync();
            _ui.Post(() => IsRunning = false);
        }
    }

    private byte? ParseUnit()
    {
        if (string.IsNullOrWhiteSpace(Unit)) return null;
        return byte.TryParse(Unit.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? u : throw new FormatException($"Unit '{Unit}' must be 0–255.");
    }

    private static ushort? ParseAddress(string text, string what) =>
        string.IsNullOrWhiteSpace(text) ? null
        : ushort.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a
        : throw new FormatException($"{what} '{text}' must be 0–65535.");

    private static double? ParseDouble(string text, string what) =>
        string.IsNullOrWhiteSpace(text) ? null
        : double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v
        : throw new FormatException($"{what} '{text}' must be a positive number.");

    public ComplianceOptions BuildComplianceOptions(byte unit) => new()
    {
        Unit = unit,
        Address = (ushort)Math.Clamp(Address, 0, 65535),
        Table = UseInputRegisters ? DataTable.InputRegisters : DataTable.HoldingRegisters,
        UnmappedAddress = ParseAddress(UnmappedAddress, "Unmapped address"),
        AllowWrites = AllowWrites,
        TimingSamples = Math.Max(1, Samples),
        MaxReplyTime = ParseDouble(MaxReplyMs, "Max reply") is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
    };

    public SoakOptions BuildSoakOptions(byte unit)
    {
        var reads = SoakReads.Split([';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (reads.Length == 0) throw new FormatException("Give at least one read, e.g. holding:0:10.");
        return new SoakOptions
        {
            Requests = [.. reads.Select(r => SoakRequest.Parse(r, unit))],
            Duration = string.IsNullOrWhiteSpace(SoakDuration) ? null : SoakOptions.ParseDuration(SoakDuration),
            Count = string.IsNullOrWhiteSpace(SoakCount) ? null
                : long.TryParse(SoakCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n
                : throw new FormatException($"Count '{SoakCount}' must be a positive whole number."),
            Interval = TimeSpan.FromMilliseconds(Math.Max(0, SoakIntervalMs)),
            MinSuccessPercent = Math.Clamp(MinSuccessPercent, 0, 100),
            MaxP99Ms = ParseDouble(MaxP99Ms, "Max p99"),
            FailOnExceptions = FailOnExceptions,
            ProgressInterval = TimeSpan.FromSeconds(1),
            BaudRate = Link.IsSerial ? Link.BaudRate : null,
        };
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_run is { } r) await r;
    }

    /// <summary>Saves the last report: .xml gives JUnit XML, .html a page for people.</summary>
    public bool SaveReport(string path)
    {
        if (Report is null) return false;
        try
        {
            Report.Save(path);
            Status = $"Report saved to {path}.";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = $"Save failed: {ex.Message}";
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts?.Dispose();
    }
}

/// <summary>One bar of a chart.</summary>
public sealed record BarItem(string Label, long Count, double Height, string Tip);

/// <summary>A labelled counter on the dashboard.</summary>
public sealed record CounterItem(string Name, string Value, bool IsProblem);

/// <summary>A hint, ready to show.</summary>
public sealed record HintItem(string Severity, string Title, string Advice, string Spec, bool IsProblem, bool IsWarning);

/// <summary>Recent values of one register, with a sparkline.</summary>
public sealed record ValueTrendItem(string Name, string Last, string Range, string Points);

/// <summary>
/// The diagnostics dashboard (PLAN.md §3.9): live counters, latency histogram and trend, register
/// value trends and plain-language hints, for the Master tab's link or the Tests tab's run.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    public const double ChartHeight = 120;
    public const double TrendWidth = 600;
    public const double SparkWidth = 160;
    public const double SparkHeight = 24;

    private readonly MasterViewModel _master;
    private readonly TestsViewModel _tests;
    private Timer? _timer;

    public DashboardViewModel(IUiDispatcher ui, MasterViewModel master, TestsViewModel tests, bool autoRefresh = true)
    {
        _master = master;
        _tests = tests;
        Refresh();
        if (autoRefresh) _timer = new Timer(_ => ui.Post(Refresh), null, 1000, 1000);
    }

    public static IReadOnlyList<string> Sources { get; } = ["Master tab", "Tests tab"];

    [ObservableProperty] private string _source = Sources[0];
    [ObservableProperty] private string _headline = "No traffic yet.";
    [ObservableProperty] private string _latency = "";
    [ObservableProperty] private string _trendLatencyPoints = "";
    [ObservableProperty] private string _trendErrorPoints = "";
    [ObservableProperty] private string _trendCaption = "";

    public ObservableCollection<CounterItem> Counters { get; } = [];
    public ObservableCollection<BarItem> Histogram { get; } = [];
    public ObservableCollection<HintItem> Hints { get; } = [];
    public ObservableCollection<ValueTrendItem> Values { get; } = [];

    private LinkStatistics Statistics => Source == Sources[1] ? _tests.Statistics : _master.Statistics;
    private LinkContext Context => (Source == Sources[1] ? _tests.LinkContext : _master.LinkContext) ?? new LinkContext(false);

    partial void OnSourceChanged(string value) => Refresh();

    [RelayCommand]
    public void Reset()
    {
        Statistics.Reset();
        Refresh();
    }

    public void Refresh()
    {
        var s = Statistics.Snapshot();
        Headline = s.Requests == 0
            ? $"No traffic yet on the {Source}. {(Source == Sources[0] ? "Connect and poll on the Master tab." : "Run a test on the Tests tab.")}"
            : string.Create(CultureInfo.InvariantCulture, $"{s.Requests} requests in {SoakTest.FormatDuration(s.Elapsed)},{s.SuccessRate:0.##}% answered");
        Latency = s.LatencyText;

        Replace(Counters,
        [
            new CounterItem("Requests", s.Requests.ToString(CultureInfo.InvariantCulture), false),
            new CounterItem("Replies", s.Replies.ToString(CultureInfo.InvariantCulture), false),
            new CounterItem("Normal replies", s.Successes.ToString(CultureInfo.InvariantCulture), false),
            new CounterItem("Retries", s.Retries.ToString(CultureInfo.InvariantCulture), s.Retries > 0),
            .. s.ErrorCounts().Select(e => new CounterItem(e.Name,
                e.Count == 0 ? "0" : string.Create(CultureInfo.InvariantCulture, $"{e.Count}  ({s.Percent(e.Count):0.##}%)"),
                e.Count > 0 && !e.Name.StartsWith("Exception", StringComparison.Ordinal))),
        ]);

        var max = Math.Max(1, s.Histogram.Max(b => b.Count));
        Replace(Histogram, [.. s.Histogram.Select(b => new BarItem(
            b.ToMs is { } to ? $"<{to:0.#}" : $"≥{b.FromMs:0}", b.Count, b.Count == 0 ? 0 : Math.Max(2, ChartHeight * b.Count / max),
            $"{b.Label}: {b.Count} replies"))]);

        // Trend: average reply time (line) and errors per second (red line) over the last minutes.
        var trend = s.Trend;
        if (trend.Count >= 2)
        {
            var first = trend[0].Second;
            var span = Math.Max(1, trend[^1].Second - first);
            var maxMs = Math.Max(1, trend.Max(t => t.AverageMs ?? 0));
            var maxErr = Math.Max(1, trend.Max(t => t.Errors));
            double X(TrendPoint t) => TrendWidth * (t.Second - first) / span;
            TrendLatencyPoints = string.Join(" ", trend.Where(t => t.AverageMs is not null)
                .Select(t => string.Create(CultureInfo.InvariantCulture, $"{X(t):0.#},{ChartHeight - ChartHeight * t.AverageMs!.Value / maxMs:0.#}")));
            TrendErrorPoints = string.Join(" ", trend
                .Select(t => string.Create(CultureInfo.InvariantCulture, $"{X(t):0.#},{ChartHeight - ChartHeight * t.Errors / maxErr:0.#}")));
            TrendCaption = string.Create(CultureInfo.InvariantCulture,
                $"Last {span + 1} s. Blue: average reply time per second (top = {maxMs:0.#} ms). Red: errors per second (top = {maxErr}).");
        }
        else
        {
            TrendLatencyPoints = TrendErrorPoints = "";
            TrendCaption = "The trend starts after two seconds of traffic.";
        }

        Replace(Hints, [.. FaultHints.Analyse(s, Context).Select(h => new HintItem(h.Severity.ToString(), h.Title, h.Advice, h.SpecRef ?? "",
            h.Severity == HintSeverity.Problem, h.Severity == HintSeverity.Warning))]);
        if (Hints.Count == 0 && s.Requests > 0)
            Hints.Add(new HintItem("Info", "Not enough traffic yet",
                $"Hints appear after {FaultHints.MinimumRequests} requests.", "", false, false));

        Replace(Values, [.. s.Values.Take(32).Select(v =>
        {
            var samples = v.Samples;
            var lo = samples.Min(x => x.Value);
            var hi = samples.Max(x => x.Value);
            var t0 = samples[0].Seconds;
            var dt = Math.Max(1e-6, samples[^1].Seconds - t0);
            var points = samples.Count < 2 ? "" : string.Join(" ", samples.Select(x => string.Create(CultureInfo.InvariantCulture,
                $"{SparkWidth * (x.Seconds - t0) / dt:0.#},{(hi == lo ? SparkHeight / 2 : SparkHeight - SparkHeight * (x.Value - lo) / (hi - lo)):0.#}")));
            return new ValueTrendItem(v.Name, samples[^1].Value.ToString(CultureInfo.InvariantCulture), lo == hi ? "steady" : $"{lo}…{hi}", points);
        })]);
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        // Update in place so the view doesn't flicker or lose its scroll position.
        for (var i = 0; i < items.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], items[i])) target[i] = items[i];
            }
            else target.Add(items[i]);
        }
        while (target.Count > items.Count) target.RemoveAt(target.Count - 1);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
