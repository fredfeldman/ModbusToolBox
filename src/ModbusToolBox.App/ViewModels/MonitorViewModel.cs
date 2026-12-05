using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.App.ViewModels;

public enum MonitorMode { Serial, Capture, Proxy, Gateway, File }

/// <summary>One line in the monitor grid. Pairing and issues can change after the record is first shown.</summary>
public sealed class MonitorRow(MonitorRecord record) : ObservableObject
{
    public MonitorRecord Record { get; } = record;
    public long Sequence => Record.Sequence;
    public string Time => Record.Time.ToLocalTime().ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
    public string Direction => Record.DirectionText;
    public string Link => Record.Link;
    public string Unit => Record.UnitId?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string Function => Record.FunctionCode is { } fc ? $"{fc:X2}" : "";
    public string Summary => Record.Summary;
    public string Reply => Record.ReplyTimeMs is { } ms ? $"{ms:0.###} ms" : "";
    public string Pair => Record.PairedSequence is { } p ? $"#{p}" : "";
    public string Issues => string.Join("  ", Record.Issues);
    public bool HasProblem => Record.HasProblem;
    public bool IsEvent => Record.Kind == MonitorRecordKind.Event;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>
/// The monitor tab (PLAN.md §3.4): sniff a serial line, capture Modbus/TCP with Npcap, sit in the middle as a
/// proxy, or open a capture file. Shows paired requests and replies with problems highlighted, a field-by-field
/// breakdown of the selected frame, and exports to PCAPNG, CSV or JSON lines.
/// </summary>
public sealed partial class MonitorViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private readonly List<MonitorRow> _all = [];
    private readonly Dictionary<long, MonitorRow> _bySequence = [];
    private BusMonitor? _monitor;
    private PacketAnalyzer? _analyzer;
    private IReadOnlyList<CapturedPacket> _filePackets = [];
    private CancellationTokenSource? _cts;
    private Task? _run;
    private NpcapCapture? _capture;
    private SimulatorEndpoint? _proxyEndpoint;
    private Timer? _refresh;
    private Engine.Logging.RollingLog? _log;
    private Engine.Logging.MonitorTrafficLog? _logger;

    /// <summary>Rolling traffic log on disk for live sources (PLAN.md §3.10).</summary>
    public TrafficLogSettingsViewModel Log { get; } = new("monitor");

    public MonitorViewModel(IUiDispatcher ui)
    {
        _ui = ui;
        SerialLink.Kind = LinkKind.Serial;
        ProxyListen.Port = 1502;
        ProxyListen.Host = "0.0.0.0";
        ProxyTarget.Port = TcpTransport.DefaultPort;
    }

    public static IReadOnlyList<Choice<MonitorMode>> Modes { get; } =
    [
        new("Serial line (receive-only tap)", MonitorMode.Serial),
        new("Modbus/TCP capture (Npcap)", MonitorMode.Capture),
        new("Proxy (man in the middle)", MonitorMode.Proxy),
        new("Gateway (Modbus/TCP → serial)", MonitorMode.Gateway),
        new("Capture file", MonitorMode.File),
    ];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSerialMode), nameof(IsCaptureMode), nameof(IsProxyMode), nameof(IsGatewayMode), nameof(IsFileMode))]
    private MonitorMode _mode = MonitorMode.Proxy;

    public bool IsSerialMode => Mode == MonitorMode.Serial;
    public bool IsCaptureMode => Mode == MonitorMode.Capture;
    public bool IsProxyMode => Mode is MonitorMode.Proxy or MonitorMode.Gateway;
    public bool IsGatewayMode => Mode == MonitorMode.Gateway;
    public bool IsFileMode => Mode == MonitorMode.File;

    public LinkSettingsViewModel SerialLink { get; } = new();
    public LinkSettingsViewModel ProxyListen { get; } = new();
    public LinkSettingsViewModel ProxyTarget { get; } = new();

    [ObservableProperty] private bool _strictTiming;
    [ObservableProperty] private string _gatewayUnits = "1-247";
    [ObservableProperty] private string _serverPorts = "502";
    [ObservableProperty] private int _replyTimeoutMs = 1000;
    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private CaptureInterface? _selectedInterface;
    [ObservableProperty] private string _captureStatus = "";
    [ObservableProperty] private string _newFault = "exception=6,every=5";
    [ObservableProperty] private string _faultError = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStopped))] private bool _isRunning;
    [ObservableProperty] private string _status = "Stopped.";
    [ObservableProperty] private string _statistics = "";
    [ObservableProperty] private bool _problemsOnly;
    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private MonitorRow? _selectedRow;
    [ObservableProperty] private string _detail = "";

    /// <summary>The port the proxy listens on (useful when 0 asked for any free port).</summary>
    [ObservableProperty] private int? _listeningPort;

    public bool IsStopped => !IsRunning;
    public ObservableCollection<MonitorRow> Rows { get; } = [];
    public ObservableCollection<FrameField> Fields { get; } = [];
    public ObservableCollection<CaptureInterface> Interfaces { get; } = [];
    public ObservableCollection<FaultRule> Faults { get; } = [];
    public BusMonitor? Monitor => _monitor;

    /// <summary>Total records, including those hidden by the problems filter.</summary>
    public int RecordCount => _all.Count;

    /// <summary>Raised after rows are added, so the view can scroll to the newest.</summary>
    public event Action? RowsAppended;

    partial void OnModeChanged(MonitorMode value)
    {
        if (value == MonitorMode.Capture && Interfaces.Count == 0) RefreshInterfaces();
    }

    partial void OnProblemsOnlyChanged(bool value) => RebuildRows();

    partial void OnSelectedRowChanged(MonitorRow? value) => ShowDetail(value);

    [RelayCommand]
    public void RefreshInterfaces()
    {
        Interfaces.Clear();
        if (!NpcapCapture.IsAvailable(out var why))
        {
            CaptureStatus = why ?? "Npcap isn't available.";
            return;
        }
        try
        {
            foreach (var i in NpcapCapture.ListInterfaces()) Interfaces.Add(i);
            SelectedInterface = Interfaces.FirstOrDefault(i => i.IsLoopback) ?? Interfaces.FirstOrDefault();
            CaptureStatus = NpcapCapture.Version;
        }
        catch (InvalidOperationException ex)
        {
            CaptureStatus = ex.Message;
        }
    }

    [RelayCommand]
    public void AddFault()
    {
        try
        {
            var rule = FaultRule.Parse(NewFault);
            Faults.Add(rule);
            (_proxy?.Faults)?.Add(rule);
            FaultError = "";
        }
        catch (FormatException ex)
        {
            FaultError = ex.Message;
        }
    }

    [RelayCommand]
    public void RemoveFault(FaultRule? rule)
    {
        if (rule is null) return;
        Faults.Remove(rule);
        _proxy?.Faults.Remove(rule);
    }

    private ModbusProxy? _proxy;

    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning) return;
        try
        {
            ClearRows();
            var timeout = TimeSpan.FromMilliseconds(Math.Max(1, ReplyTimeoutMs));
            switch (Mode)
            {
                case MonitorMode.File:
                    await OpenFileAsync(FilePath ?? "");
                    return;

                case MonitorMode.Serial:
                {
                    var settings = SerialLink.ToSerialSettings();
                    var timing = SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter);
                    var monitor = Attach(new BusMonitor(new MonitorOptions
                    {
                        SerialFormat = SerialLink.Framing == FramingMode.Ascii ? FrameFormat.Ascii : FrameFormat.Rtu,
                        Timing = timing,
                        TimestampsReliable = StrictTiming,
                        ReplyTimeout = timeout,
                    }));
                    var link = new SerialTransport(settings);
                    await link.OpenAsync();
                    _cts = new CancellationTokenSource();
                    var token = _cts.Token;
                    _run = Task.Run(async () =>
                    {
                        await using (link) await monitor.RunSerialAsync(link, token);
                    });
                    Status = $"Listening on {settings} ({SerialLink.Framing}), receive only. t3.5 = {timing.T35Us:0} µs" +
                             (StrictTiming ? "; checking t1.5/t3.5." : "; frames split by content (USB adapters deliver bursts).");
                    break;
                }

                case MonitorMode.Capture:
                {
                    var itf = SelectedInterface ?? throw new InvalidOperationException("Choose an interface (Npcap must be installed).");
                    var ports = ParsePorts(ServerPorts);
                    var monitor = Attach(new BusMonitor(new MonitorOptions { ReplyTimeout = timeout }));
                    _analyzer = new PacketAnalyzer(monitor, ports);
                    var filter = string.Join(" or ", ports.Select(p => $"port {p}"));
                    _capture = NpcapCapture.Open(itf, filter);
                    _capture.Packet += _analyzer.Add;
                    _capture.Failed += msg => _ui.Post(() => Status = $"Capture failed: {msg}");
                    _capture.Start();
                    _cts = new CancellationTokenSource();
                    var token = _cts.Token;
                    _run = Task.Run(async () =>
                    {
                        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                        try { while (await tick.WaitForNextTickAsync(token)) monitor.CheckIdle(CaptureClock.NowUs); }
                        catch (OperationCanceledException) { }
                    });
                    Status = $"Capturing on {itf.Description} with filter '{filter}'.";
                    break;
                }

                case MonitorMode.Proxy or MonitorMode.Gateway:
                {
                    var monitor = Attach(new BusMonitor(new MonitorOptions { ReplyTimeout = timeout + TimeSpan.FromMilliseconds(500) }));
                    _proxy = new ModbusProxy(monitor) { ResponseTimeout = timeout };
                    foreach (var f in Faults) _proxy.Faults.Add(f);
                    var target = ProxyTarget.Kind switch
                    {
                        LinkKind.Tcp => Engine.Monitoring.ProxyTarget.Tcp(ProxyTarget.Host, ProxyTarget.Port, ProxyTarget.Framing),
                        LinkKind.Serial => Engine.Monitoring.ProxyTarget.Serial(ProxyTarget.ToSerialSettings(), ProxyTarget.Framing),
                        _ => throw new InvalidOperationException("The proxy forwards to a TCP device or a serial line, not UDP or TLS."),
                    };
                    if (Mode == MonitorMode.Gateway)
                    {
                        if (ProxyListen.Kind != LinkKind.Tcp) throw new InvalidOperationException("The gateway accepts Modbus/TCP masters: choose TCP on the master side.");
                        var units = UnitScanner.ParseUnits(GatewayUnits);
                        if (units[^1] - units[0] + 1 != units.Count) throw new FormatException("Gateway units: give one range, e.g. 1-247.");
                        _proxyEndpoint = _proxy.StartGateway(new IPEndPoint(ParseAddress(ProxyListen.Host), ProxyListen.Port),
                            [new GatewayRoute(units[0], units[^1], target)], ProxyListen.Framing);
                        ListeningPort = _proxyEndpoint.LocalEndPoint?.Port;
                        Status = $"{_proxyEndpoint.Description}. Other Unit IDs get exception 0A; silent devices 0B.";
                        break;
                    }
                    _proxyEndpoint = ProxyListen.Kind switch
                    {
                        LinkKind.Tcp => _proxy.StartTcp(new IPEndPoint(ParseAddress(ProxyListen.Host), ProxyListen.Port), target, ProxyListen.Framing),
                        LinkKind.Serial => await _proxy.StartSerialAsync(ProxyListen.ToSerialSettings(), ProxyListen.Framing, target),
                        _ => throw new InvalidOperationException("The proxy accepts masters over TCP or a serial line, not UDP or TLS."),
                    };
                    ListeningPort = _proxyEndpoint.LocalEndPoint?.Port;
                    Status = $"{_proxyEndpoint.Description}.";
                    break;
                }
            }
            IsRunning = true;
            _refresh = new Timer(_ => _ui.Post(UpdateStatistics), null, 500, 500);
            WatchForStop();
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException
                                       or InvalidOperationException or ArgumentException)
        {
            Status = $"Start failed: {ex.Message}";
            await StopCoreAsync();
            StopLog();
        }
    }

    /// <summary>A serial port that goes away, or a proxy that fails, stops the tab with the reason instead of showing it running.</summary>
    private void WatchForStop()
    {
        var endpoint = _proxyEndpoint;
        var run = _run;
        var cts = _cts;
        if (endpoint is not null) EndpointWatch.OnStoppedByItself(endpoint, _ui, StoppedAsync);
        else if (Mode == MonitorMode.Serial && run is not null && cts is not null)
            EndpointWatch.OnStoppedByItself(run, () => cts.IsCancellationRequested, _ui, StoppedAsync);

        async Task StoppedAsync(string reason)
        {
            if (!IsRunning || _proxyEndpoint != endpoint || _run != run) return;
            await StopAsync();
            Status = $"Stopped: {reason}. {_all.Count} record(s).";
        }
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        if (!IsRunning) return;
        await StopCoreAsync();
        _analyzer?.Finish();
        _monitor?.Flush(CaptureClock.NowUs);
        StopLog();
        UpdateStatistics();
        Status = $"Stopped. {_all.Count} record(s).";
    }

    private async Task StopCoreAsync()
    {
        _refresh?.Dispose();
        _refresh = null;
        if (_cts is not null) await _cts.CancelAsync();
        if (_capture is not null) await _capture.DisposeAsync();
        _capture = null;
        if (_proxyEndpoint is not null) await _proxyEndpoint.StopAsync();
        _proxyEndpoint = null;
        _proxy = null;
        if (_run is not null)
        {
            try { await _run; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { Status = ex.Message; }
        }
        _run = null;
        _cts?.Dispose();
        _cts = null;
        ListeningPort = null;
        IsRunning = false;
    }

    /// <summary>Reads a pcap/pcapng file (Wireshark, tcpdump, or saved by this tool) and shows what it holds.</summary>
    public async Task OpenFileAsync(string path)
    {
        FilePath = path;
        ClearRows();
        if (!File.Exists(path))
        {
            Status = $"File '{path}' not found.";
            return;
        }
        var monitor = new BusMonitor(new MonitorOptions { ReplyTimeout = TimeSpan.FromMilliseconds(Math.Max(1, ReplyTimeoutMs)) });
        try
        {
            var ports = ParsePorts(ServerPorts);
            Status = $"Reading {Path.GetFileName(path)}…";
            var analyzer = await Task.Run(() => PacketAnalyzer.AnalyzeFile(path, monitor, ports));
            _monitor = monitor;
            _analyzer = null; // an earlier live capture's packets don't belong to this file
            _filePackets = analyzer.KeptPackets;
            foreach (var r in monitor.Records) AddRow(r, notify: false);
            RowsAppended?.Invoke();
            UpdateStatistics();
            Status = $"{Path.GetFileName(path)}: {analyzer.Packets} packet(s), {analyzer.ModbusPackets} Modbus, {_all.Count} record(s).";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or FormatException)
        {
            Status = $"Can't read '{Path.GetFileName(path)}': {ex.Message}";
        }
        OnPropertyChanged(nameof(Monitor));
    }

    /// <summary>Saves what's shown (all records, not just the filtered ones). The extension picks the format.</summary>
    public string Save(string path)
    {
        if (_monitor is null) return Status = "Nothing to save.";
        try
        {
            var packets = _analyzer?.KeptPackets ?? _filePackets;
            var format = MonitorExport.Save(path, _monitor.Records, packets);
            return Status = $"Saved {_monitor.Records.Count} record(s) to {path} ({format}).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Status = $"Save failed: {ex.Message}";
        }
    }

    [RelayCommand]
    public void Clear()
    {
        _monitor?.Clear();
        _analyzer?.ClearKept(); // a later save holds only what was captured after the clear
        _analyzer = IsRunning ? _analyzer : null;
        _filePackets = [];
        ClearRows();
        UpdateStatistics();
    }

    private BusMonitor Attach(BusMonitor monitor)
    {
        _monitor = monitor;
        _analyzer = null;
        _filePackets = [];
        monitor.RecordAdded += r => _ui.Post(() => { if (ReferenceEquals(_monitor, monitor)) AddRow(r, notify: true); });
        monitor.RecordUpdated += r => _ui.Post(() => { if (ReferenceEquals(_monitor, monitor)) UpdateRow(r); });
        OnPropertyChanged(nameof(Monitor));
        StopLog();
        if (Mode != MonitorMode.File)
        {
            try
            {
                if (Log.Open() is { } log)
                {
                    _log = log;
                    _logger = new Engine.Logging.MonitorTrafficLog(monitor, log);
                }
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Status = $"Not logging: {ex.Message}";
            }
        }
        return monitor;
    }

    private void ClearRows()
    {
        _all.Clear();
        _bySequence.Clear();
        Rows.Clear();
        Fields.Clear();
        SelectedRow = null;
        Detail = "";
        OnPropertyChanged(nameof(RecordCount));
    }

    private const int MaxRows = 50_000;

    private void AddRow(MonitorRecord r, bool notify)
    {
        if (_bySequence.ContainsKey(r.Sequence)) return;
        var row = new MonitorRow(r);
        _all.Add(row);
        _bySequence[r.Sequence] = row;
        if (!ProblemsOnly || row.HasProblem) Rows.Add(row);
        if (_all.Count > MaxRows)
        {
            var old = _all[0];
            _all.RemoveAt(0);
            _bySequence.Remove(old.Sequence);
            Rows.Remove(old);
        }
        OnPropertyChanged(nameof(RecordCount));
        if (notify) RowsAppended?.Invoke();
    }

    private void UpdateRow(MonitorRecord r)
    {
        if (!_bySequence.TryGetValue(r.Sequence, out var row)) return;
        row.Refresh();
        if (ProblemsOnly && row.HasProblem && !Rows.Contains(row))
        {
            // Insert in sequence order: the row became a problem later (e.g. its reply never came).
            var index = 0;
            while (index < Rows.Count && Rows[index].Sequence < row.Sequence) index++;
            Rows.Insert(index, row);
        }
        if (ReferenceEquals(row, SelectedRow)) ShowDetail(row);
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        Rows.Clear();
        foreach (var row in _all)
            if (!ProblemsOnly || row.HasProblem) Rows.Add(row);
        SelectedRow = selected is not null && Rows.Contains(selected) ? selected : null;
    }

    private void UpdateStatistics()
    {
        Statistics = _monitor?.Statistics.ToString() ?? "";
    }

    private void ShowDetail(MonitorRow? row)
    {
        Fields.Clear();
        if (row is null)
        {
            Detail = "";
            return;
        }
        var r = row.Record;
        var lines = new List<string> { $"#{r.Sequence}  {r.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss.ffffff}  {r.Link}", r.Summary };
        if (r.Source is not null || r.Destination is not null) lines.Add($"{r.Source?.ToString() ?? "?"} → {r.Destination?.ToString() ?? "?"}");
        if (r.PairedSequence is { } p) lines.Add(r.IsRequest ? $"Answered by #{p}" : $"Reply to #{p}" + (r.ReplyTimeMs is { } ms ? $" after {ms:0.###} ms" : ""));
        if (r.GapBeforeUs is { } gap) lines.Add($"Silence before: {gap} µs");
        lines.AddRange(r.Issues.Select(i => "⚠ " + i));
        if (r.Bytes.Length > 0) lines.Add(r.BytesHex);
        Detail = string.Join(Environment.NewLine, lines);

        if (r.Kind == MonitorRecordKind.Event || r.Bytes.Length == 0) return;
        var d = FrameDissector.Dissect(r.Bytes, r.Format, r.Direction is FrameDirection.Request or FrameDirection.Response ? r.Direction : FrameDirection.Unknown);
        foreach (var f in d.Fields) Fields.Add(f);
    }

    internal static HashSet<int> ParsePorts(string text)
    {
        var set = new HashSet<int>();
        foreach (var part in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535)
                throw new FormatException($"Port '{part}': use 1–65535.");
            set.Add(p);
        }
        return set.Count > 0 ? set : [TcpTransport.DefaultPort];
    }

    private static IPAddress ParseAddress(string host) => host switch
    {
        "" or "*" => IPAddress.Any,
        "localhost" => IPAddress.Loopback,
        _ => IPAddress.TryParse(host, out var a) ? a : throw new FormatException($"'{host}' is not an IP address of this computer."),
    };

    public async ValueTask DisposeAsync()
    {
        await StopCoreAsync();
        StopLog();
    }

    private void StopLog()
    {
        _logger?.Dispose();
        _logger = null;
        if (_log is { } log)
        {
            log.Dispose();
            Log.Closed(log);
        }
        _log = null;
    }
}
