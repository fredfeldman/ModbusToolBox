using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.ViewModels;

public enum DiscoveryMode { Scan, Detect, Sweep, Probe }

/// <summary>One line of discovery results. <see cref="Unit"/> is set for devices that can be probed next.</summary>
public sealed record DiscoveryRow(string Text, bool Found, bool Problem = false, byte? Unit = null);

/// <summary>
/// The discovery tab (PLAN.md §3.6): find addresses on a link, a serial device's settings, Modbus/TCP devices on a
/// subnet, and what one device supports. Reads only.
/// </summary>
public sealed partial class DiscoveryViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private CancellationTokenSource? _cts;

    public DiscoveryViewModel(IUiDispatcher ui)
    {
        _ui = ui;
        Link.Host = "127.0.0.1";
    }

    public static IReadOnlyList<Choice<DiscoveryMode>> Modes { get; } =
    [
        new("Scan addresses on a link", DiscoveryMode.Scan),
        new("Detect serial settings", DiscoveryMode.Detect),
        new("Sweep a subnet for Modbus/TCP", DiscoveryMode.Sweep),
        new("Probe one device", DiscoveryMode.Probe),
    ];

    public static IReadOnlyList<Choice<string>> DetectFramings { get; } = [new("RTU and ASCII", "both"), new("RTU", "rtu"), new("ASCII", "ascii")];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsScan), nameof(IsDetect), nameof(IsSweep), nameof(IsProbe), nameof(UsesLink))]
    private DiscoveryMode _mode = DiscoveryMode.Scan;

    public bool IsScan => Mode == DiscoveryMode.Scan;
    public bool IsDetect => Mode == DiscoveryMode.Detect;
    public bool IsSweep => Mode == DiscoveryMode.Sweep;
    public bool IsProbe => Mode == DiscoveryMode.Probe;
    public bool UsesLink => Mode is DiscoveryMode.Scan or DiscoveryMode.Probe;

    public LinkSettingsViewModel Link { get; } = new();

    [ObservableProperty] private int _timeoutMs = 300;
    [ObservableProperty] private string _units = "1-247";
    [ObservableProperty] private bool _thorough;
    [ObservableProperty] private string? _detectPort;
    [ObservableProperty] private string _detectUnits = "1";
    [ObservableProperty] private string _detectBauds = string.Join(", ", SerialAutoDetect.CommonBaudRates);
    [ObservableProperty] private string _detectFraming = "both";
    [ObservableProperty] private int _turnaroundMs = 150;
    [ObservableProperty] private string _sweepTargets = "192.168.1.0/24";
    [ObservableProperty] private string _sweepPorts = "502, 802";
    [ObservableProperty] private int _probeUnit = 1;
    [ObservableProperty] private string _probeRange = "0-65535";
    [ObservableProperty] private int _probeStride = 100;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))] private bool _isRunning;
    [ObservableProperty] private string _status = "Ready. Discovery only reads; it never writes to a device.";
    [ObservableProperty] private string _report = "";
    [ObservableProperty] private DiscoveryRow? _selectedRow;
    [ObservableProperty] private double _progress;

    public bool IsIdle => !IsRunning;
    public ObservableCollection<DiscoveryRow> Results { get; } = [];

    partial void OnModeChanged(DiscoveryMode value)
    {
        if (value == DiscoveryMode.Detect && Link.PortNames.Count == 0) Link.RefreshPorts();
        if (value == DiscoveryMode.Detect) DetectPort ??= Link.PortNames.FirstOrDefault();
    }

    /// <summary>Probe the device on the selected result row.</summary>
    [RelayCommand]
    public async Task ProbeSelectedAsync()
    {
        if (SelectedRow?.Unit is not { } unit || IsRunning) return;
        ProbeUnit = unit;
        Mode = DiscoveryMode.Probe;
        await StartAsync();
    }

    [RelayCommand]
    public void Stop() => _cts?.Cancel();

    /// <summary>Cancels a running discovery and waits until it has let go of its port or connection.</summary>
    public async Task StopAsync()
    {
        _cts?.Cancel();
        await _running;
    }

    private Task _running = Task.CompletedTask;

    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning) return;
        var done = new TaskCompletionSource();
        _running = done.Task;
        try
        {
            await RunAsync();
        }
        finally
        {
            done.TrySetResult();
        }
    }

    private async Task RunAsync()
    {
        Results.Clear();
        Report = "";
        Progress = 0;
        IsRunning = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            switch (Mode)
            {
                case DiscoveryMode.Scan: await ScanAsync(ct); break;
                case DiscoveryMode.Detect: await DetectAsync(ct); break;
                case DiscoveryMode.Sweep: await SweepAsync(ct); break;
                case DiscoveryMode.Probe: await ProbeAsync(ct); break;
            }
        }
        catch (OperationCanceledException)
        {
            Status = "Stopped.";
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Security.Authentication.AuthenticationException or FormatException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or System.Net.Sockets.SocketException)
        {
            Status = $"Failed: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private ModbusMaster CreateMaster()
    {
        var transport = Link.CreateTransport();
        var settings = Link.IsSerial ? Link.ToSerialSettings() : null;
        return new ModbusMaster(transport, Link.Framing, new MasterOptions
        {
            ResponseTimeout = TimeSpan.FromMilliseconds(Math.Max(1, TimeoutMs)),
            SerialTiming = settings is null ? null : SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter),
        });
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        var units = UnitScanner.ParseUnits(Units);
        await using var master = CreateMaster();
        Status = $"Scanning {units.Count} address(es) on {Link.Describe()}…";
        var done = 0;
        var report = await Task.Run(() => UnitScanner.ScanAsync(master, units, Thorough ? UnitScanner.ThoroughProbes : null, r => _ui.Post(() =>
        {
            Progress = 100.0 * ++done / units.Count;
            if (r.Status != UnitScanStatus.Absent)
                Results.Add(new DiscoveryRow(r.ToString(), r.Found, !r.Found, r.Found ? r.Unit : null));
        }), ct), ct);
        var found = report.Found.Select(f => f.Unit.ToString(CultureInfo.InvariantCulture)).ToList();
        Report = string.Join(Environment.NewLine, report.Notes);
        Status = found.Count == 0 ? "No device found." : $"Found {found.Count}: {string.Join(", ", found)}. Select one and press Probe to see what it supports.";
    }

    private async Task DetectAsync(CancellationToken ct)
    {
        var port = DetectPort ?? throw new InvalidOperationException("Choose a serial port.");
        var units = UnitScanner.ParseUnits(DetectUnits);
        var bauds = DetectBauds.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(b =>
            int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= 50 ? v : throw new FormatException($"'{b}' isn't a baud rate.")).ToList();
        var candidates = SerialAutoDetect.Candidates(bauds, rtu: DetectFraming != "ascii", ascii: DetectFraming != "rtu");
        Status = $"Trying {candidates.Count} setting(s) on {port}…";
        var done = 0;
        var total = candidates.Count * units.Count;
        var result = await Task.Run(() => SerialAutoDetect.DetectAsync(c => new SerialTransport(c.ToSettings(port)), units, candidates,
            TimeSpan.FromMilliseconds(Math.Max(1, TurnaroundMs)), progress: a => _ui.Post(() =>
            {
                Progress = 100.0 * ++done / total;
                if (a.Result.Status != UnitScanStatus.Absent)
                    Results.Add(new DiscoveryRow($"{a.Candidate,-20} unit {a.Result.Unit}: {a.Result.Status}  {a.Result.Detail}", a.Result.Found, !a.Result.Found));
            }), ct: ct), ct);
        Report = string.Join(Environment.NewLine, result.Notes);
        if (result.Found)
        {
            var c = result.Settings!;
            Status = $"Found: unit {result.Unit} answers at {c}.";
            // Ready for the master tab and a scan.
            Link.Kind = LinkKind.Serial;
            Link.PortName = port;
            Link.BaudRate = c.BaudRate;
            Link.Framing = c.Framing;
            Link.Parity = c.Parity;
            Link.DataBits = c.DataBits;
            Link.StopBits = c.StopBits == System.IO.Ports.StopBits.Two ? 2 : 1;
        }
        else
        {
            Status = "No setting got a valid reply.";
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        var addresses = NetworkSweep.ParseTargets(SweepTargets);
        var ports = SweepPorts.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(p =>
            int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is > 0 and <= 65535 ? v : throw new FormatException($"Port '{p}': use 1–65535.")).ToList();
        Status = $"Sweeping {addresses.Count} address(es) × port {string.Join(", ", ports)}…";
        var results = await Task.Run(() => NetworkSweep.SweepAsync(addresses, new SweepOptions { Ports = ports },
            found: r => _ui.Post(() => Results.Add(new DiscoveryRow(r.ToString(), r.IsModbus == true, r.IsModbus == false))),
            progress: (done, total) => _ui.Post(() => Progress = 100.0 * done / total), ct: ct), ct);
        Status = $"{results.Count} open, {results.Count(r => r.IsModbus == true)} confirmed Modbus/TCP.";
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        var dash = ProbeRange.IndexOf('-', 1);
        if (dash < 0 || !ushort.TryParse(ProbeRange[..dash].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var first)
                     || !ushort.TryParse(ProbeRange[(dash + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var last) || last < first)
            throw new FormatException("Range: use FIRST-LAST within 0–65535, e.g. 0-9999.");
        if (ProbeUnit is < 0 or > 255) throw new FormatException("Unit must be 0–255.");
        await using var master = CreateMaster();
        var probe = new DeviceProbe(master, new ProbeOptions { RangeStart = first, RangeEnd = last, Stride = Math.Max(1, ProbeStride) });
        probe.Progress += m => _ui.Post(() => Status = $"Probing unit {ProbeUnit}: {m}");
        var report = await Task.Run(() => probe.ProbeAsync((byte)ProbeUnit, ct), ct);
        foreach (var f in report.Functions)
            Results.Add(new DiscoveryRow(f.ToString(), f.Support == FunctionSupport.Supported, f.Support is FunctionSupport.NoReply or FunctionSupport.Unclear));
        Report = report.Describe();
        Status = $"Unit {ProbeUnit}: {report.Functions.Count(f => f.Support == FunctionSupport.Supported)} function code(s) supported, " +
                 $"{report.Tables.Sum(t => t.Ranges.Count)} readable range(s); {report.Requests} request(s).";
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
