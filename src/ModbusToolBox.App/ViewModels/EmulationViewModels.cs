using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.App.ViewModels;

/// <summary>One point in a device's live panel. "Set to" writes it as the device would see it.</summary>
public sealed partial class LivePointRow(DeviceRuntime runtime, PointDefinition point) : ObservableObject
{
    public PointDefinition Point { get; } = point;
    public string Name => Point.Name;
    public string Where => $"{TableShort(Point.Table)} {Point.Address}{(Point.Width > 1 ? $"–{Point.Address + Point.Width - 1}" : "")}";
    public string Type => Point.IsBit ? "bit" : ValueFormats.Name(Point.Type);
    public string Access => Point.Access switch { PointAccess.ReadOnly => "R", PointAccess.WriteOnly => "W", _ => "R/W" };
    public string? Description => Point.Description;
    public bool Generated => Point.Source is { Kind: not PointSourceKind.Fixed };

    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _raw = "";
    [ObservableProperty] private string _error = "";

    /// <summary>Editing this sets the point (engineering value, enum label, ON/OFF or 0x hex); it then clears.</summary>
    public string SetTo
    {
        get => "";
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            try
            {
                runtime.SetPoint(Name, value);
                Error = "";
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                Error = ex.Message;
            }
            OnPropertyChanged();
        }
    }

    public void Update(PointSnapshot s)
    {
        Value = s.Value;
        Raw = s.Raw;
    }

    internal static string TableShort(DataTable t) => t switch
    {
        DataTable.Coils => "Coil",
        DataTable.DiscreteInputs => "DI",
        DataTable.InputRegisters => "IR",
        _ => "HR",
    };
}

/// <summary>The live panel of one emulated device: values, state, recent requests and controls.</summary>
public sealed partial class EmulatedDeviceViewModel : ObservableObject
{
    private readonly SimulatedDevice _device;

    public EmulatedDeviceViewModel(PlantEndpointRun endpoint, PlantDevice definition, SimulatedDevice device)
    {
        Endpoint = endpoint;
        _device = device;
        Definition = definition;
        if (device.Runtime is { } rt)
        {
            foreach (var p in rt.Points) Points.Add(new LivePointRow(rt, p));
            foreach (var s in rt.States) States.Add(s);
        }
        Quirks = string.Join(Environment.NewLine, device.Profile.Quirks.Select(q => $"{q}: {q.Breaks}{(q.Note is { } n ? $" ({n})" : "")}"));
        Refresh();
    }

    public PlantEndpointRun Endpoint { get; }
    public PlantDevice Definition { get; }
    public SimulatedDevice Device => _device;
    public byte UnitId => _device.UnitId;
    public string Title => $"{Endpoint.Name} · unit {UnitId} · {Definition.Name ?? _device.Profile.Name}";
    public string ProfileName => _device.Profile.Name;
    public string? ProfileDescription => _device.Profile.Description;
    public string Quirks { get; }
    public bool HasQuirks => Quirks.Length > 0;
    public bool HasStates => States.Count > 0;
    public bool IsReplay => _device.Replay is not null;
    public bool IsDraft => _device.Profile.Draft;

    public ObservableCollection<LivePointRow> Points { get; } = [];
    public ObservableCollection<string> States { get; } = [];
    public BoundedLog Recent { get; } = new(300);

    [ObservableProperty] private string _state = "";
    [ObservableProperty] private string? _selectedState;
    [ObservableProperty] private string _counters = "";
    [ObservableProperty] private string _replayInfo = "";
    [ObservableProperty] private string _error = "";

    [RelayCommand]
    public void ForceState()
    {
        if (_device.Runtime is not { } rt || SelectedState is not { } s) return;
        try
        {
            rt.ForceState(s);
            Error = "";
        }
        catch (ArgumentException ex)
        {
            Error = ex.Message;
        }
        Refresh();
    }

    [RelayCommand]
    public void PowerCycle()
    {
        _device.PowerCycle();
        Recent.Append($"{DateTime.Now:HH:mm:ss.fff}  power cycled from the panel");
        Refresh();
    }

    [RelayCommand]
    public void RewindReplay()
    {
        _device.Replay?.Rewind();
        Refresh();
    }

    /// <summary>Moves generated values and the state machine on (as a request would) and shows them.</summary>
    public void Refresh()
    {
        if (_device.Runtime is { } rt)
        {
            rt.Refresh();
            var snapshot = rt.Snapshot();
            for (var i = 0; i < snapshot.Count && i < Points.Count; i++) Points[i].Update(snapshot[i]);
            State = rt.State.Length == 0 ? "" : $"{rt.State} for {rt.SecondsInState:0} s";
        }
        var c = _device.Counters;
        Counters = $"Messages {c.ServerMessages}, exceptions {c.BusExceptionErrors}, no response {c.ServerNoResponses}, busy {c.ServerBusy}";
        if (_device.Replay is { } replay)
            ReplayInfo = $"Replaying {replay.Exchanges.Count} recorded exchange(s): played {replay.Played}, unmatched {replay.Misses}, next {replay.Position + 1}; " +
                         (replay.Unmatched == ReplayUnmatched.Profile ? "unmatched requests go to the profile." : "unmatched requests get no reply.");
    }
}

/// <summary>
/// The Emulation tab (PLAN.md §3.3): run a plant file, or one profile (library or file, or a capture to replay)
/// on one link; a live panel per device.
/// </summary>
public sealed partial class EmulationViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private PlantRunner? _runner;
    private Timer? _refresh;

    public EmulationViewModel(IUiDispatcher ui)
    {
        _ui = ui;
        Link.Port = 1502;
        Link.Host = "0.0.0.0";
        ReloadLibrary();
    }

    public LinkSettingsViewModel Link { get; } = new() { IsServer = true };

    [ObservableProperty, NotifyPropertyChangedFor(nameof(UseProfile))] private bool _usePlant;
    [ObservableProperty] private string? _plantPath;
    [ObservableProperty] private LibraryProfile? _selectedLibrary;
    [ObservableProperty] private string? _profilePath;
    [ObservableProperty] private string _units = "1";
    [ObservableProperty] private string? _replayPath;
    [ObservableProperty] private bool _replayFallback;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStopped))] private bool _isRunning;
    [ObservableProperty] private string _status = "Stopped.";
    [ObservableProperty] private bool _logActivity = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelectedDevice))] private EmulatedDeviceViewModel? _selectedDevice;

    public bool HasSelectedDevice => SelectedDevice is not null;

    public bool UseProfile
    {
        get => !UsePlant;
        set => UsePlant = !value;
    }

    public bool IsStopped => !IsRunning;

    /// <summary>Asks whether a profile's C# script (full path) may run; the window asks the person. Null: scripts never run.</summary>
    public Func<string, bool>? AllowScript { get; set; }

    public ObservableCollection<LibraryProfile> Library { get; } = [];
    public ObservableCollection<EmulatedDeviceViewModel> Devices { get; } = [];
    public BoundedLog Activity { get; } = new(2000);
    public PlantRunner? Runner => _runner;

    /// <summary>What the profile choice resolves to: a file when one is given, else the library entry.</summary>
    public string? ProfileReference =>
        !string.IsNullOrWhiteSpace(ProfilePath) ? ProfilePath : SelectedLibrary is { } l ? $"library:{l.Id}" : null;

    public void ReloadLibrary()
    {
        var selected = SelectedLibrary?.Id;
        Library.Clear();
        foreach (var p in ProfileLibrary.List()) Library.Add(p);
        SelectedLibrary = Library.FirstOrDefault(l => l.Id == selected) ?? Library.FirstOrDefault();
    }

    /// <summary>The plant for "one profile on one link".</summary>
    public PlantFile BuildQuickPlant()
    {
        var units = SimulatorViewModel.ParseUnits(Units);
        var framing = Link.Framing switch { FramingMode.Rtu => "rtu", FramingMode.Ascii => "ascii", _ => "tcp" };
        var endpoint = Link.Kind switch
        {
            LinkKind.Tcp => new PlantEndpoint { Tcp = $"{Host()}:{Link.Port}", Framing = framing },
            LinkKind.Udp => new PlantEndpoint { Udp = $"{Host()}:{Link.Port}", Framing = framing },
            LinkKind.Tls => new PlantEndpoint
            {
                Tls = $"{Host()}:{Link.Port}",
                Framing = framing,
                Security = new PlantSecurity
                {
                    Certificate = Link.CertificatePath.Trim().Length > 0 ? Link.CertificatePath.Trim() : throw new FormatException("TLS needs a server certificate (.pfx or .pem)."),
                    Key = Link.KeyFile(),
                    Password = Link.CertificatePassword.Length > 0 ? Link.CertificatePassword : null,
                    ClientCa = Link.CaPath.Trim().Length > 0 ? Link.CaPath.Trim() : null,
                    RequireClientCertificate = Link.RequireClientCertificate,
                    Roles = Link.Roles.Trim().Length > 0 ? [.. Link.Roles.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : null,
                },
            },
            _ => new PlantEndpoint
            {
                Serial = Link.PortName ?? throw new FormatException("Choose a serial port."),
                BaudRate = Link.BaudRate,
                Parity = Link.Parity.ToString().ToLowerInvariant(),
                DataBits = Link.DataBits,
                StopBits = Link.StopBits,
                Framing = framing,
            },
        };
        var replay = string.IsNullOrWhiteSpace(ReplayPath) ? null : ReplayPath;
        return new PlantFile
        {
            Name = replay is null ? "Profile" : "Replay",
            Endpoints =
            [
                endpoint with
                {
                    Devices = [.. units.Select(u => new PlantDevice { Unit = u, Profile = ProfileReference, Replay = replay, ReplayFallback = ReplayFallback })],
                },
            ],
        };

        string Host() => Link.Host is "" or "*" or "0.0.0.0" ? "*" : Link.Host;
    }

    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning) return;
        try
        {
            var plant = UsePlant
                ? PlantFile.Load(string.IsNullOrWhiteSpace(PlantPath) ? throw new FormatException("Choose a plant file.") : PlantPath)
                : BuildQuickPlant();
            var runner = await ScriptTrust.RunAsync(() => PlantRunner.StartAsync(plant), AllowScript);
            _runner = runner;
            Devices.Clear();
            foreach (var e in runner.Endpoints)
                foreach (var (def, device) in e.Devices)
                    Devices.Add(new EmulatedDeviceViewModel(e, def, device));
            runner.Activity += (run, a) => _ui.Post(() => OnActivity(run, a));
            foreach (var e in runner.Endpoints)
            {
                EndpointWatch.OnStoppedByItself(e.Endpoint, _ui, async reason =>
                {
                    if (_runner != runner) return;
                    // Other endpoints of the plant keep serving; when none is left, the plant has stopped.
                    if (runner.Endpoints.All(x => x.Endpoint.Completion.IsCompleted)) await StopAsync();
                    Status = $"Stopped: {e.Endpoint.Description}: {reason}.";
                });
            }
            SelectedDevice = Devices.FirstOrDefault();
            IsRunning = true;
            Status = $"Running {plant.Name ?? "plant"}: {string.Join("; ", runner.Endpoints.Select(e => e.Endpoint.Description))}; {Devices.Count} device(s).";
            _refresh = new Timer(_ => _ui.Post(RefreshDevices), null, 500, 500);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException
                                       or InvalidOperationException or ArgumentException or JsonException)
        {
            Status = $"Start failed: {ex.Message}";
        }
        OnPropertyChanged(nameof(Runner));
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        _refresh?.Dispose();
        _refresh = null;
        if (_runner is { } r) await r.StopAsync();
        _runner = null;
        IsRunning = false;
        Status = "Stopped.";
        OnPropertyChanged(nameof(Runner));
    }

    [RelayCommand]
    public void ClearActivity() => Activity.Clear();

    public void RefreshDevices()
    {
        // Only the panel on screen; the others catch up when selected.
        SelectedDevice?.Refresh();
    }

    partial void OnSelectedDeviceChanged(EmulatedDeviceViewModel? value) => value?.Refresh();

    private void OnActivity(PlantEndpointRun run, SimulatorActivity a)
    {
        var line = SimulatorViewModel.Describe(a);
        if (LogActivity) Activity.Append($"[{run.Name}] {line}");
        foreach (var d in Devices)
            if (d.Endpoint == run && (a.UnitId == d.UnitId || a.UnitId is null || a.Broadcast))
                d.Recent.Append(line);
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

/// <summary>A point in the profile editor's grid.</summary>
public sealed partial class EditorPointRow : ObservableObject
{
    private readonly PointDefinition _original;

    public EditorPointRow(PointDefinition p)
    {
        _original = p;
        _name = p.Name;
        _table = p.Table;
        _address = p.Address;
        _type = p.Type;
        _order = p.Order;
        _size = p.Size?.ToString(CultureInfo.InvariantCulture) ?? "";
        _scale = p.Scale;
        _offset = p.Offset;
        _unit = p.Unit ?? "";
        _access = p.Access;
        _min = Text(p.Min);
        _max = Text(p.Max);
        _outOfRange = p.OutOfRange;
        _wholeOnly = p.WholeOnly;
        _value = p.Type == ValueFormat.Ascii ? p.Text ?? "" : Text(p.Value);
        _nonVolatile = p.NonVolatile;
        _sourceKind = p.Source?.Kind ?? PointSourceKind.Fixed;
        _formula = p.Source?.Formula ?? "";
        _description = p.Description ?? "";
    }

    [ObservableProperty] private string _name;
    [ObservableProperty] private DataTable _table;
    [ObservableProperty] private ushort _address;
    [ObservableProperty] private ValueFormat _type;
    [ObservableProperty] private string _order;
    [ObservableProperty] private string _size;
    [ObservableProperty] private double _scale;
    [ObservableProperty] private double _offset;
    [ObservableProperty] private string _unit;
    [ObservableProperty] private PointAccess _access;
    [ObservableProperty] private string _min;
    [ObservableProperty] private string _max;
    [ObservableProperty] private OutOfRangeBehaviour _outOfRange;
    [ObservableProperty] private bool _wholeOnly;
    [ObservableProperty] private string _value;
    [ObservableProperty] private bool _nonVolatile;
    [ObservableProperty] private PointSourceKind _sourceKind;
    [ObservableProperty] private string _formula;
    [ObservableProperty] private string _description;

    /// <summary>Other source settings (period, min/max, file) are kept from the file and edited as JSON.</summary>
    public string SourceDetails => _original.Source is { } s && s.Kind == SourceKind && s.Kind is not (PointSourceKind.Formula or PointSourceKind.Fixed)
        ? s.Kind == PointSourceKind.Playback ? $"{s.File} every {s.PeriodMs} ms" : $"{s.Min}…{s.Max}, {s.PeriodMs} ms"
        : "";

    public PointDefinition ToPoint()
    {
        var source = SourceKind == PointSourceKind.Fixed
            ? null
            : (_original.Source ?? new PointSource()) with { Kind = SourceKind, Formula = SourceKind == PointSourceKind.Formula ? Formula : _original.Source?.Formula };
        var ascii = Type == ValueFormat.Ascii;
        return _original with
        {
            Name = Name.Trim(),
            Table = Table,
            Address = Address,
            Type = Type,
            Order = string.IsNullOrWhiteSpace(Order) ? "abcd" : Order.Trim().ToLowerInvariant(),
            Size = Number(Size, "size") is { } n ? (int)n : null,
            Scale = Scale,
            Offset = Offset,
            Unit = Empty(Unit),
            Access = Access,
            Min = Number(Min, "min"),
            Max = Number(Max, "max"),
            OutOfRange = OutOfRange,
            WholeOnly = WholeOnly,
            Value = ascii ? null : Number(Value, "value"),
            Text = ascii ? Empty(Value) : null,
            NonVolatile = NonVolatile,
            Source = source,
            Description = Empty(Description),
        };
    }

    private string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private double? Number(string text, string what) =>
        string.IsNullOrWhiteSpace(text) ? null
        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v
        : throw new FormatException($"{Name}: {what} '{text}' is not a number.");

    private static string Text(double? v) => v?.ToString("R", CultureInfo.InvariantCulture) ?? "";
}

/// <summary>
/// The profile editor (PLAN.md §3.3): identity, link behaviour and the point map in a form, the rest
/// (state machine, write rules, quirks, blocks) as JSON; validate, save, and hand over to the Emulation tab.
/// </summary>
public sealed partial class ProfileEditorViewModel : ObservableObject
{
    private DeviceProfile _base = new();

    public ProfileEditorViewModel()
    {
        foreach (var p in ProfileLibrary.List()) Library.Add(p);
        SelectedLibrary = Library.FirstOrDefault();
        Load(DeviceProfile.FromJson("""{ "schemaVersion": 2, "name": "New device" }"""), null);
    }

    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _source = "";
    [ObservableProperty] private string _checked = "";
    [ObservableProperty] private bool _draft;
    [ObservableProperty] private string _vendorName = "";
    [ObservableProperty] private string _productCode = "";
    [ObservableProperty] private string _revision = "";
    [ObservableProperty] private string _modelName = "";
    [ObservableProperty] private string _supportedFunctions = "";
    [ObservableProperty] private int _replyDelayMs;
    [ObservableProperty] private int _replyDelayJitterMs;
    [ObservableProperty] private int _minRequestGapMs;
    [ObservableProperty] private string _json = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private LibraryProfile? _selectedLibrary;
    [ObservableProperty] private EditorPointRow? _selectedPoint;

    public ObservableCollection<LibraryProfile> Library { get; } = [];
    public ObservableCollection<EditorPointRow> Points { get; } = [];
    public ObservableCollection<string> Problems { get; } = [];

    /// <summary>Behaviour not in the form, shown so people know it is there.</summary>
    [ObservableProperty] private string _advancedSummary = "";

    /// <summary>Raised with a saved file's path when "Emulate" is pressed.</summary>
    public event Action<string>? EmulateRequested;

    public void Load(DeviceProfile p, string? path)
    {
        _base = p;
        FilePath = path;
        Name = p.Name;
        Description = p.Description ?? "";
        Source = p.Source ?? "";
        Checked = p.Checked ?? "";
        Draft = p.Draft;
        VendorName = p.Identity.VendorName;
        ProductCode = p.Identity.ProductCode;
        Revision = p.Identity.MajorMinorRevision;
        ModelName = p.Identity.ModelName ?? "";
        SupportedFunctions = p.Link.SupportedFunctions is { } fcs ? string.Join(", ", fcs) : "";
        ReplyDelayMs = p.Link.ReplyDelayMs;
        ReplyDelayJitterMs = p.Link.ReplyDelayJitterMs;
        MinRequestGapMs = p.Link.MinRequestGapMs;
        Points.Clear();
        foreach (var point in p.Points) Points.Add(new EditorPointRow(point));
        Json = p.ToJson();
        Problems.Clear();
        AdvancedSummary = Summarise(p);
        Status = path is null ? $"Editing {p.Name}." : $"Opened {path}.";
    }

    private static string Summarise(DeviceProfile p)
    {
        var parts = new List<string>();
        if (p.StateMachine is { } sm) parts.Add($"state machine ({sm.States.Count} states, {sm.Transitions.Count} transitions)");
        if (p.OnWrite.Count > 0) parts.Add($"{p.OnWrite.Count} write rule(s)");
        if (p.Quirks.Count > 0) parts.Add($"quirks: {string.Join(", ", p.Quirks.Select(q => q.Kind))}");
        if (p.Blocks.Count > 0) parts.Add($"{p.Blocks.Count} plain block(s)");
        if (p.Script is { } script) parts.Add($"C# script {script}");
        return parts.Count == 0 ? "No state machine, write rules or quirks; add them on the JSON page." : "Also in this profile (edit on the JSON page): " + string.Join("; ", parts) + ".";
    }

    /// <summary>The profile as the form describes it, on top of the parts the form doesn't show.</summary>
    public DeviceProfile Build()
    {
        List<byte>? fcs = null;
        if (!string.IsNullOrWhiteSpace(SupportedFunctions))
        {
            fcs = [];
            foreach (var part in SupportedFunctions.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
            {
                var v = ValueFormats.ParseInteger(part);
                if (v is < 1 or > 127) throw new FormatException($"Function code '{part}' must be 1–127.");
                fcs.Add((byte)v);
            }
        }
        return _base with
        {
            SchemaVersion = DeviceProfile.CurrentSchemaVersion,
            Name = Name.Trim(),
            Description = Empty(Description),
            Source = Empty(Source),
            Checked = Empty(Checked),
            Draft = Draft,
            Identity = _base.Identity with { VendorName = VendorName, ProductCode = ProductCode, MajorMinorRevision = Revision, ModelName = Empty(ModelName) },
            Link = _base.Link with { SupportedFunctions = fcs, ReplyDelayMs = ReplyDelayMs, ReplyDelayJitterMs = ReplyDelayJitterMs, MinRequestGapMs = MinRequestGapMs },
            Points = [.. Points.Select(r => r.ToPoint())],
        };
    }

    private static string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [RelayCommand]
    private void ValidateForm() => Validate();

    /// <summary>Checks the form; the problems list says what's wrong. True when there is nothing.</summary>
    public bool Validate()
    {
        Problems.Clear();
        try
        {
            var p = Build();
            foreach (var e in ProfileValidator.Validate(p)) Problems.Add(e);
            if (Problems.Count == 0) Json = p.ToJson();
        }
        catch (FormatException ex)
        {
            Problems.Add(ex.Message);
        }
        Status = Problems.Count == 0 ? "No problems found." : $"{Problems.Count} problem(s).";
        return Problems.Count == 0;
    }

    [RelayCommand]
    public void New() => Load(DeviceProfile.FromJson("""{ "schemaVersion": 2, "name": "New device" }"""), null);

    /// <summary>Starts from a copy of the selected library profile (saved under a new name).</summary>
    [RelayCommand]
    public void OpenLibrary()
    {
        if (SelectedLibrary is not { } l) return;
        Load(ProfileLibrary.Get(l.Id), l.BuiltIn ? null : l.Path);
        if (l.BuiltIn) Status = $"Copy of library:{l.Id}; save it to a file to keep changes.";
    }

    public void Open(string path)
    {
        try
        {
            Load(DeviceProfile.Load(path), path);
        }
        catch (Exception ex) when (ex is FormatException or IOException or JsonException or UnauthorizedAccessException)
        {
            Status = $"Can't open {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    /// <summary>
    /// Reads a register map CSV (PLAN.md §3.10) into the point list: points with a name already in the list are
    /// replaced, others are added. Returns the status line.
    /// </summary>
    public string ImportCsv(string path, bool oneBased = false)
    {
        Project.CsvImportResult result;
        try { result = Project.RegisterMapCsv.Load(path, new Project.CsvImportOptions { OneBased = oneBased }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Status = $"Can't read {path}: {ex.Message}";
        }
        return ImportPoints(result, Path.GetFileName(path));
    }

    /// <summary>Adds the points of a register map import (from the import dialog): same-name points are replaced. Returns the status line.</summary>
    public string ImportPoints(Project.CsvImportResult result, string fileName)
    {
        Problems.Clear();
        foreach (var e in result.Errors) Problems.Add(e);
        foreach (var w in result.Warnings) Problems.Add("Warning: " + w);
        if (!result.Success) return Status = $"Not imported: {result.Errors.Count} problem(s) in {fileName}.";
        int added = 0, replaced = 0;
        foreach (var p in result.Points)
        {
            var row = new EditorPointRow(p);
            var i = Points.ToList().FindIndex(r => r.Name.Trim().Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) { Points[i] = row; replaced++; }
            else { Points.Add(row); added++; }
        }
        return Status = $"Imported {fileName}: {added} point(s) added, {replaced} replaced{(result.Warnings.Count > 0 ? $", {result.Warnings.Count} warning(s)" : "")}. Validate, then save.";
    }

    /// <summary>Writes the form's points as a register map CSV. Returns the status line.</summary>
    public string ExportCsv(string path, char separator = ',')
    {
        try
        {
            var points = Points.Select(r => r.ToPoint()).ToList();
            Project.RegisterMapCsv.Save(path, points, separator);
            return Status = $"Wrote {points.Count} point(s) to {path}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return Status = $"Not exported: {ex.Message}";
        }
    }

    [RelayCommand]
    public void AddPoint()
    {
        var used = Points.Where(p => p.Table == DataTable.HoldingRegisters).Select(p => p.Address + p.ToPointWidth()).DefaultIfEmpty(0).Max();
        var n = Points.Count + 1;
        while (Points.Any(p => p.Name == $"Point{n}")) n++;
        var row = new EditorPointRow(new PointDefinition { Name = $"Point{n}", Address = (ushort)Math.Min(used, 0xFFFF) });
        Points.Add(row);
        SelectedPoint = row;
    }

    [RelayCommand]
    public void RemovePoint()
    {
        if (SelectedPoint is { } p) Points.Remove(p);
    }

    /// <summary>Saves to <paramref name="path"/> (or the current file). Refuses while there are problems.</summary>
    public bool Save(string? path = null)
    {
        path ??= FilePath;
        if (path is null)
        {
            Status = "Choose a file to save to.";
            return false;
        }
        if (!Validate())
        {
            Status = $"Not saved: {Problems.Count} problem(s).";
            return false;
        }
        try
        {
            var p = Build();
            p.Save(path);
            _base = p with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) };
            FilePath = path;
            Status = $"Saved {path}.";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Not saved: {ex.Message}";
            return false;
        }
    }

    /// <summary>Shows the form as JSON (for the parts the form doesn't cover).</summary>
    [RelayCommand]
    public void RefreshJson()
    {
        try
        {
            Json = Build().ToJson();
            Status = "JSON updated from the form.";
        }
        catch (FormatException ex)
        {
            Status = ex.Message;
        }
    }

    /// <summary>Takes the JSON page back into the form.</summary>
    [RelayCommand]
    public void ApplyJson()
    {
        try
        {
            var path = FilePath;
            Load(DeviceProfile.FromJson(Json) with { BaseDirectory = _base.BaseDirectory }, path);
            Status = "JSON applied.";
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            Problems.Clear();
            foreach (var line in ex.Message.Split(Environment.NewLine)) Problems.Add(line);
            Status = "The JSON has problems; the form is unchanged.";
        }
    }

    [RelayCommand]
    public void Emulate()
    {
        if (Save()) EmulateRequested?.Invoke(FilePath!);
    }
}

internal static class EditorPointRowExtensions
{
    public static int ToPointWidth(this EditorPointRow row)
    {
        try { return row.ToPoint().Width; }
        catch (FormatException) { return 1; }
    }
}

/// <summary>Option lists for the emulation views.</summary>
public static class EmulationChoices
{
    public static IReadOnlyList<Choice<PointAccess>> Accesses { get; } =
        [new("R/W", PointAccess.ReadWrite), new("Read only", PointAccess.ReadOnly), new("Write only", PointAccess.WriteOnly)];

    public static IReadOnlyList<Choice<OutOfRangeBehaviour>> OutOfRange { get; } =
        [new("Reject (03)", OutOfRangeBehaviour.Reject), new("Clamp", OutOfRangeBehaviour.Clamp)];

    public static IReadOnlyList<Choice<PointSourceKind>> SourceKinds { get; } =
        [.. Enum.GetValues<PointSourceKind>().Select(k => new Choice<PointSourceKind>(k == PointSourceKind.Fixed ? "—" : JsonNamingPolicy.CamelCase.ConvertName(k.ToString()), k))];

    public static IReadOnlyList<string> Orders { get; } = ["abcd", "cdab", "badc", "dcba"];
}
