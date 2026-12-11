using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.App.ViewModels;

/// <summary>One address in the simulator's data view. Editing the value changes the simulated device.</summary>
public sealed partial class SimPointRow(SimulatedDevice device, DataTable table, ushort address) : ObservableObject
{
    private bool _updating;
    private string _value = "";

    public ushort Address { get; } = address;
    public bool Exists => device.Data.Exists(table, Address);

    [ObservableProperty] private string _hex = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _source = "";

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            OnPropertyChanged();
            if (_updating) return;
            try
            {
                var v = table is DataTable.Coils or DataTable.DiscreteInputs
                    ? value.Trim().ToLowerInvariant() is "1" or "on" or "true" ? (ushort)1 : (ushort)0
                    : ValueFormats.Encode(value, value.TrimStart().StartsWith('-') ? ValueFormat.S16 : ValueFormat.U16)[0];
                device.Data.Set(table, Address, v);
                Error = "";
                Refresh();
            }
            catch (FormatException ex)
            {
                Error = ex.Message;
            }
        }
    }

    public void Refresh()
    {
        var v = device.Data.Get(table, Address);
        Source = device.Data.GetSource(table, Address)?.ToString() ?? "";
        _updating = true;
        Hex = table is DataTable.Coils or DataTable.DiscreteInputs ? "" : $"{v:X4}";
        Value = v.ToString(CultureInfo.InvariantCulture);
        _updating = false;
    }
}

/// <summary>The simulator tab: start an endpoint, edit device data live, inject faults, watch requests.</summary>
public sealed partial class SimulatorViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private ModbusSimulator? _simulator;
    private readonly List<SimulatorEndpoint> _endpoints = [];
    private Timer? _refresh;

    public SimulatorViewModel(IUiDispatcher ui)
    {
        _ui = ui;
        Link.Port = 1502;
        Link.Host = "0.0.0.0";
    }

    public LinkSettingsViewModel Link { get; } = new() { IsServer = true };

    [ObservableProperty] private string _units = "1";
    [ObservableProperty] private string? _profilePath;
    [ObservableProperty] private UnknownUnitPolicy _unknownUnit = UnknownUnitPolicy.Ignore;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStopped))] private bool _isRunning;
    [ObservableProperty] private string _status = "Stopped.";
    [ObservableProperty] private string _newFault = "exception=6,every=3";
    [ObservableProperty] private string _faultError = "";
    [ObservableProperty] private string _newSource = "hr:0=sine,min=0,max=1000,period=10000";
    [ObservableProperty] private string _sourceError = "";
    [ObservableProperty] private bool _logActivity = true;
    [ObservableProperty] private byte? _selectedUnit;
    [ObservableProperty] private DataTable _table = DataTable.HoldingRegisters;
    [ObservableProperty] private int _viewStart;
    [ObservableProperty] private int _viewCount = 20;
    [ObservableProperty] private string _counters = "";

    /// <summary>The port actually listened on (useful when 0 asked for any free port).</summary>
    [ObservableProperty] private int? _listeningPort;

    public bool IsStopped => !IsRunning;

    /// <summary>Asks whether a profile's C# script (full path) may run; the window asks the person. Null: scripts never run.</summary>
    public Func<string, bool>? AllowScript { get; set; }
    public ObservableCollection<FaultRule> Faults { get; } = [];

    /// <summary>Addresses that follow a function or formula, on every simulated unit.</summary>
    public ObservableCollection<SourceRule> Sources { get; } = [];
    public ObservableCollection<byte> UnitIds { get; } = [];
    public ObservableCollection<SimPointRow> Points { get; } = [];
    public BoundedLog Activity { get; } = new(2000);
    public ModbusSimulator? Simulator => _simulator;

    partial void OnSelectedUnitChanged(byte? value) => RebuildPoints();
    partial void OnTableChanged(DataTable value) => RebuildPoints();
    partial void OnViewStartChanged(int value) => RebuildPoints();
    partial void OnViewCountChanged(int value) => RebuildPoints();

    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning) return;
        try
        {
            var units = ParseUnits(Units);
            var profile = string.IsNullOrWhiteSpace(ProfilePath) ? null : Engine.Emulation.ProfileLibrary.Resolve(ProfilePath.Trim());
            var sim = new ModbusSimulator { UnknownUnit = UnknownUnit, Roles = Link.IsTls ? Link.CreateRoles() : null };
            foreach (var u in units) ScriptTrust.Run(() => sim.AddDevice(u, profile), AllowScript);
            foreach (var f in Faults) sim.Faults.Add(f);
            foreach (var d in sim.Devices.Values)
                foreach (var s in Sources) s.ApplyTo(d.Data);
            sim.Activity += a => _ui.Post(() => { if (LogActivity) Activity.Append(Describe(a)); });

            SimulatorEndpoint endpoint = Link.Kind switch
            {
                LinkKind.Tcp => sim.StartTcp(new IPEndPoint(ParseAddress(Link.Host), Link.Port), Link.Framing),
                LinkKind.Udp => sim.StartUdp(new IPEndPoint(ParseAddress(Link.Host), Link.Port), Link.Framing),
                LinkKind.Tls => sim.StartTls(new IPEndPoint(ParseAddress(Link.Host), Link.Port), Link.CreateTlsServerOptions(), Link.Framing),
                _ => await sim.StartSerialAsync(Link.ToSerialSettings(), Link.Framing),
            };
            _endpoints.Add(endpoint);
            EndpointWatch.OnStoppedByItself(endpoint, _ui, async reason =>
            {
                if (!_endpoints.Contains(endpoint)) return;
                await StopAsync();
                Status = $"Stopped: {endpoint.Description}: {reason}.";
            });
            ListeningPort = endpoint.LocalEndPoint?.Port;
            _simulator = sim;
            UnitIds.Clear();
            foreach (var u in units) UnitIds.Add(u);
            SelectedUnit = units[0];
            IsRunning = true;
            Status = $"Running: {endpoint.Description}; unit(s) {string.Join(", ", units)}; {profile?.Name ?? "generic device"}.";
            _refresh = new Timer(_ => _ui.Post(RefreshPoints), null, 500, 500);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Security.Authentication.AuthenticationException or FormatException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException
                                       or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            Status = $"Start failed: {ex.Message}";
            foreach (var e in _endpoints) await e.StopAsync();
            _endpoints.Clear();
        }
        OnPropertyChanged(nameof(Simulator));
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        _refresh?.Dispose();
        _refresh = null;
        foreach (var e in _endpoints) await e.StopAsync();
        _endpoints.Clear();
        _simulator = null;
        IsRunning = false;
        ListeningPort = null;
        Status = "Stopped.";
        Points.Clear();
        OnPropertyChanged(nameof(Simulator));
    }

    [RelayCommand]
    public void AddFault()
    {
        try
        {
            var rule = FaultRule.Parse(NewFault);
            Faults.Add(rule);
            _simulator?.Faults.Add(rule);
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
        _simulator?.Faults.Remove(rule);
    }

    [RelayCommand]
    public void AddSource()
    {
        try
        {
            var rule = SourceRule.Parse(NewSource);
            Sources.Add(rule);
            if (_simulator is not null)
                foreach (var d in _simulator.Devices.Values) rule.ApplyTo(d.Data);
            SourceError = "";
            RefreshPoints();
        }
        catch (FormatException ex)
        {
            SourceError = ex.Message;
        }
    }

    [RelayCommand]
    public void RemoveSource(SourceRule? rule)
    {
        if (rule is null) return;
        Sources.Remove(rule);
        if (_simulator is not null)
            foreach (var d in _simulator.Devices.Values)
            {
                rule.RemoveFrom(d.Data, d.Profile);
                // A rule added earlier may cover some of the same addresses: it applies again.
                foreach (var other in Sources) other.ApplyTo(d.Data);
            }
        RefreshPoints();
    }

    [RelayCommand]
    public void ClearActivity() => Activity.Clear();

    public void RebuildPoints()
    {
        Points.Clear();
        if (_simulator is null || SelectedUnit is not { } unit || !_simulator.Devices.TryGetValue(unit, out var device)) return;
        var count = Math.Clamp(ViewCount, 1, 1000);
        for (var i = 0; i < count && ViewStart + i <= 0xFFFF; i++)
        {
            var row = new SimPointRow(device, Table, (ushort)(ViewStart + i));
            row.Refresh();
            Points.Add(row);
        }
        RefreshCounters(device);
    }

    public void RefreshPoints()
    {
        foreach (var p in Points) p.Refresh();
        if (_simulator is not null && SelectedUnit is { } unit && _simulator.Devices.TryGetValue(unit, out var device)) RefreshCounters(device);
    }

    private void RefreshCounters(SimulatedDevice d)
    {
        var c = d.Counters;
        Counters = $"Bus messages {c.BusMessages}, comm errors {c.BusCommunicationErrors}, exceptions {c.BusExceptionErrors}, " +
                   $"server messages {c.ServerMessages}, no response {c.ServerNoResponses}, busy {c.ServerBusy}; " +
                   $"event counter {d.EventCounter}{(d.ListenOnly ? "; LISTEN-ONLY" : "")}";
    }

    internal static byte[] ParseUnits(string text)
    {
        var set = new SortedSet<byte>();
        foreach (var part in text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = part.IndexOf('-', 1);
            var from = ValueFormats.ParseInteger(dash < 0 ? part : part[..dash]);
            var to = dash < 0 ? from : ValueFormats.ParseInteger(part[(dash + 1)..]);
            if (from < 1 || to > 255 || to < from) throw new FormatException($"Units '{part}': use 1–255 (0 is broadcast).");
            for (var u = from; u <= to; u++) set.Add((byte)u);
        }
        return set.Count > 0 ? [.. set] : throw new FormatException("Give at least one unit, e.g. 1 or 1-3.");
    }

    private static IPAddress ParseAddress(string host) => host switch
    {
        "" or "*" => IPAddress.Any,
        "localhost" => IPAddress.Loopback,
        _ => IPAddress.TryParse(host, out var a) ? a : throw new FormatException($"'{host}' is not an IP address of this computer."),
    };

    internal static string Describe(SimulatorActivity a)
    {
        var time = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        switch (a.Kind)
        {
            case ActivityKind.Connected: return $"{time}  {a.Link} connected{(a.Note is null ? "" : $" ({a.Note})")}";
            case ActivityKind.Disconnected: return $"{time}  {a.Link} disconnected{(a.Note is null ? "" : $" ({a.Note})")}";
            case ActivityKind.FramingError: return $"{time}  {a.Link}  ! {a.Note}";
        }
        var request = a.Request is null ? "malformed request" : FunctionCodeInfo.Describe((byte)a.Request.Function);
        var ranges = FaultInjector.AddressRanges(a.Request).ToArray();
        if (ranges.Length > 0) request += " " + string.Join(", ", ranges.Select(r => r.Count == 1 ? $"@{r.Start}" : $"@{r.Start}+{r.Count}"));
        var reply = a.ResponsePdu switch
        {
            null => "no reply",
            [var f, var code] when (f & FunctionCodeInfo.ExceptionFlag) != 0 => $"exception {code:X2} {(ExceptionCode)code}",
            _ => "OK",
        };
        if (a.ResponsePdu is not null && a.ResponseAdu is null) reply += " (not sent)";
        var faults = a.Faults.Count > 0 ? $"  [fault: {string.Join("; ", a.Faults)}]" : "";
        var note = a.Note is not null ? $"  — {a.Note}" : "";
        return $"{time}  {a.Link}  unit {a.UnitId}{(a.Broadcast ? " (broadcast)" : "")}  {request} -> {reply}{faults}{note}";
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
