using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Tags;
using ModbusToolBox.Engine.Testing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.ViewModels;

/// <summary>One row of a live grid: one address (or one multi-register value).</summary>
public sealed partial class PointRow(int address, bool editable, Action<PointRow, string>? onEdit) : ObservableObject
{
    private string _value = "";
    private bool _updating;

    public int Address { get; } = address;
    public bool IsEditable { get; } = editable;

    [ObservableProperty] private string _raw = "";
    [ObservableProperty] private bool _changed;

    /// <summary>The formatted value. Setting it from the UI writes it to the device.</summary>
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            OnPropertyChanged();
            if (!_updating && IsEditable) onEdit?.Invoke(this, value);
        }
    }

    internal void Update(string raw, string value)
    {
        _updating = true;
        Changed = _value != "" && _value != value;
        Raw = raw;
        Value = value;
        _updating = false;
    }
}

/// <summary>A poll group in the UI: its settings, live values and statistics.</summary>
public sealed partial class PollGroupViewModel : ObservableObject
{
    private ushort[]? _registers;
    private bool[]? _bits;
    private readonly Action<PointRow, string>? _onEdit;

    public PollGroupViewModel(Action<PollGroupViewModel, PointRow, string>? writer = null, PollGroup? model = null)
    {
        _onEdit = writer is null ? null : (row, text) => writer(this, row, text);
        if (model is not null)
        {
            Id = model.Id;
            _name = model.Name;
            _unitId = model.UnitId;
            _function = model.Function;
            _start = model.Start;
            _count = model.Count;
            _intervalMs = (int)model.Interval.TotalMilliseconds;
            _enabled = model.Enabled;
        }
    }

    public Guid Id { get; } = Guid.NewGuid();

    [ObservableProperty] private string _name = "Group";
    [ObservableProperty] private int _unitId = 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRegisters), nameof(IsWritable))] private FunctionCode _function = FunctionCode.ReadHoldingRegisters;
    [ObservableProperty] private int _start;
    [ObservableProperty] private int _count = 10;
    [ObservableProperty] private int _intervalMs = 1000;
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private ValueFormat _format = ValueFormat.U16;
    [ObservableProperty] private WordOrder _wordOrder = WordOrder.BigEndian;
    [ObservableProperty] private string _status = "Not polled yet.";
    [ObservableProperty] private string _statistics = "";
    [ObservableProperty] private bool _hasError;

    public ObservableCollection<PointRow> Rows { get; } = [];

    public bool IsRegisters => Function is FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters;
    public bool IsWritable => Function is FunctionCode.ReadCoils or FunctionCode.ReadHoldingRegisters;

    partial void OnFormatChanged(ValueFormat value) => Rebuild();
    partial void OnWordOrderChanged(WordOrder value) => Rebuild();

    /// <summary>Settings as an engine poll group, or an error message when they're out of range.</summary>
    public PollGroup? ToModel(out string? error)
    {
        error = (UnitId, Start, Count, IntervalMs) switch
        {
            ( < 0 or > 255, _, _, _) => "Unit must be 0–255.",
            (_, < 0 or > 65535, _, _) => "Start must be 0–65535.",
            (_, _, < 1 or > 65535, _) => "Count must be at least 1.",
            (_, _, _, < 10) => "Interval must be at least 10 ms.",
            _ when Start + Count > 0x10000 => "Start + count runs past 65535.",
            _ => null,
        };
        if (error is not null) return null;
        return new PollGroup
        {
            Id = Id,
            Name = Name,
            UnitId = (byte)UnitId,
            Function = Function,
            Start = (ushort)Start,
            Count = (ushort)Count,
            Interval = TimeSpan.FromMilliseconds(IntervalMs),
            Enabled = Enabled,
        };
    }

    internal void Apply(PollResult result)
    {
        var t = result.Transaction;
        var s = result.Statistics;
        Statistics = $"{s.Polls} polls, {s.Successes} OK, {s.Exceptions} exceptions, {s.Timeouts} timeouts, {s.OtherErrors} other" +
                     (s.LastRoundTrip is { } rtt ? $"; last {rtt.TotalMilliseconds:0.0} ms, avg {s.AverageRoundTripMs:0.0}, max {s.MaxRoundTrip!.Value.TotalMilliseconds:0.0}" : "");
        HasError = !t.IsSuccess;
        Status = t.Outcome switch
        {
            TransactionOutcome.Success => $"OK at {DateTime.Now:HH:mm:ss.fff}",
            TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse e => $"Exception {(byte)e.Code:X2} {e.Code} at {DateTime.Now:HH:mm:ss}",
            _ => $"{t.Outcome}: {t.Error} ({DateTime.Now:HH:mm:ss})",
        };
        if (result.Registers is { } regs && regs.Length == result.Group.Count) { _registers = regs; _bits = null; Rebuild(result.Group.Start); }
        else if (result.Bits is { } bits) { _bits = bits[..Math.Min(bits.Length, result.Group.Count)]; _registers = null; Rebuild(result.Group.Start); }
    }

    private int _shownStart;

    private void Rebuild() => Rebuild(_shownStart);

    private void Rebuild(int start)
    {
        var restructure = start != _shownStart;
        _shownStart = start;
        var items = new List<(int Address, string Raw, string Value)>();
        if (_bits is { } bits)
        {
            for (var i = 0; i < bits.Length; i++) items.Add((start + i, bits[i] ? "1" : "0", bits[i] ? "1" : "0"));
        }
        else if (_registers is { } regs)
        {
            if (Format == ValueFormat.Ascii)
                items.Add((start, string.Join(" ", regs.Select(r => r.ToString("X4"))), ValueFormats.Format(regs, Format)));
            else
            {
                var width = ValueFormats.Width(Format);
                for (var i = 0; i + width <= regs.Length; i += width)
                    items.Add((start + i, string.Join(" ", regs.AsSpan(i, width).ToArray().Select(r => r.ToString("X4"))), ValueFormats.Format(regs.AsSpan(i, width), Format, WordOrder)));
            }
        }

        if (restructure || Rows.Count != items.Count || Rows.Select(r => r.Address).Where((a, i) => a != items[i].Address).Any())
        {
            Rows.Clear();
            foreach (var it in items)
            {
                var row = new PointRow(it.Address, IsWritable, _onEdit);
                row.Update(it.Raw, it.Value);
                Rows.Add(row);
            }
        }
        else
        {
            for (var i = 0; i < items.Count; i++) Rows[i].Update(items[i].Raw, items[i].Value);
        }
    }
}

/// <summary>The master tab: one connection, any number of poll groups, live grids, writes and a traffic trace.</summary>
public sealed partial class MasterViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiDispatcher _ui;
    private Poller? _poller;
    private IDisposable? _statistics;
    private TagMap? _tagMap;
    private RollingLog? _log;
    private MasterTrafficLog? _logger;

    public MasterViewModel(IUiDispatcher ui)
    {
        _ui = ui;
        foreach (var p in ProfileLibrary.List()) TagLibrary.Add(p);
        Log.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TrafficLogSettingsViewModel.Enabled) && IsConnected) RestartLog();
        };
        Groups.CollectionChanged += (_, e) =>
        {
            foreach (PollGroupViewModel g in e.NewItems ?? Array.Empty<PollGroupViewModel>()) g.PropertyChanged += OnGroupChanged;
            foreach (PollGroupViewModel g in e.OldItems ?? Array.Empty<PollGroupViewModel>()) g.PropertyChanged -= OnGroupChanged;
            PushGroups();
        };
        AddGroup();
    }

    public LinkSettingsViewModel Link { get; } = new();

    [ObservableProperty] private int _timeoutMs = 1000;
    [ObservableProperty] private int _retries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDisconnected))] private bool _isConnected;
    [ObservableProperty] private string _status = "Not connected.";
    [ObservableProperty] private bool _traceEnabled = true;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RemoveGroupCommand), nameof(PollNowCommand))] private PollGroupViewModel? _selectedGroup;

    public bool IsDisconnected => !IsConnected;
    public ObservableCollection<PollGroupViewModel> Groups { get; } = [];
    public BoundedLog Traffic { get; } = new(2000);

    /// <summary>Rolling traffic log on disk (PLAN.md §3.10).</summary>
    public TrafficLogSettingsViewModel Log { get; } = new("master");

    // ---- tag map: a device profile read as named, scaled values (PLAN.md §3.10) ----

    /// <summary>library:id or a profile file. Applied with <see cref="LoadTagMapCommand"/>.</summary>
    [ObservableProperty] private string _tagProfile = "";
    [ObservableProperty] private int _tagUnit = 1;
    [ObservableProperty] private int _tagIntervalMs = 1000;
    [ObservableProperty] private string _tagStatus = "No tag map. Choose a device profile and press Load to read its points by name.";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTagMap))] private string? _tagMapName;
    [ObservableProperty] private LibraryProfile? _selectedTagLibrary;

    public ObservableCollection<LibraryProfile> TagLibrary { get; } = [];
    public ObservableCollection<TagRow> Tags { get; } = [];
    public bool HasTagMap => TagMapName is not null;

    /// <summary>The tag map in use: its profile reference, unit and interval (for saving a project).</summary>
    public (string Profile, int Unit, int IntervalMs)? TagMapSettings { get; private set; }

    partial void OnSelectedTagLibraryChanged(LibraryProfile? value)
    {
        if (value is not null) TagProfile = $"{ProfileLibrary.Scheme}{value.Id}";
    }

    /// <summary>Only these points of the profile (a project device's point list); null for every readable point.</summary>
    public IReadOnlyList<string>? TagPoints { get; set; }

    // A library reference typed or opened from a project shows in the dropdown too; a file clears it.
    partial void OnTagProfileChanged(string value)
    {
        // A point list belongs to the profile it was made for.
        TagPoints = null;
        var id = value.Trim() is var t && t.StartsWith(ProfileLibrary.Scheme, StringComparison.OrdinalIgnoreCase) ? t[ProfileLibrary.Scheme.Length..] : null;
        var match = id is null ? null : TagLibrary.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(match, SelectedTagLibrary)) SelectedTagLibrary = match;
    }

    // Unit and interval apply at once, and are what a saved project gets.
    partial void OnTagUnitChanged(int value)
    {
        if (TagMapSettings is { } s && value is >= 0 and <= 255) TagMapSettings = s with { Unit = value };
        PushGroups();
    }

    partial void OnTagIntervalMsChanged(int value)
    {
        if (TagMapSettings is { } s && value >= 10) TagMapSettings = s with { IntervalMs = value };
        PushGroups();
    }

    /// <summary>Loads <see cref="TagProfile"/> as the tag map: its readable points are polled in as few reads as the limits allow.</summary>
    [RelayCommand]
    public void LoadTagMap()
    {
        if (string.IsNullOrWhiteSpace(TagProfile)) { ClearTagMap(); return; }
        try
        {
            if (TagUnit is < 0 or > 255) throw new FormatException("Unit must be 0–255.");
            if (TagIntervalMs < 10) throw new FormatException("Interval must be at least 10 ms.");
            var profile = ProfileLibrary.Resolve(TagProfile.Trim());
            var map = TagMap.FromProfile(profile, TagPoints);
            _tagMap = map;
            Tags.Clear();
            foreach (var p in map.Points) Tags.Add(new TagRow(p, WriteTag));
            TagMapName = profile.Name;
            TagMapSettings = (TagProfile.Trim(), TagUnit, TagIntervalMs);
            var of = TagPoints is { Count: > 0 } ? $" of {profile.Points.Count}" : "";
            TagStatus = $"{profile.Name}: {map.Points.Count}{of} point(s) in {map.Blocks.Count} read(s), unit {TagUnit}.{(IsConnected ? "" : " Connect to read them.")}";
            PushGroups();
        }
        catch (Exception ex) when (ex is FormatException or IOException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            TagStatus = $"Can't load the tag map: {ex.Message}";
        }
    }

    [RelayCommand]
    public void ClearTagMap()
    {
        // Clearing the profile too says "no tag map" when a project is saved (a profile that failed to load keeps its device).
        TagProfile = "";
        _tagMap = null;
        Tags.Clear();
        TagMapName = null;
        TagMapSettings = null;
        TagStatus = "No tag map.";
        PushGroups();
    }

    private void ApplyTags(PollResult r)
    {
        if (_tagMap is not { } map || map.Blocks.FirstOrDefault(b => b.Id == r.Group.Id) is not { } block) return;
        var values = map.Apply(block, r.Transaction, out var replanned);
        if (replanned)
        {
            TagStatus = $"{TagMapName}: the device refused a read across several points; now {map.Blocks.Count} read(s).";
            PushGroups();
            return;
        }
        foreach (var v in values)
            Tags.FirstOrDefault(t => ReferenceEquals(t.Point, v.Point))?.Update(v);
    }

    private void WriteTag(TagRow row, string text) => _ = WriteTagAsync(row, text);

    /// <summary>
    /// The value in an edited tag, without what the display adds: the unit, an enum's "Label (n)" and named bits'
    /// " [A, B]". Text points are written exactly as typed.
    /// </summary>
    internal static string ValueToWrite(PointDefinition p, string text)
    {
        var value = text.Trim();
        if (p.Type == ValueFormat.Ascii && !p.IsBit) return value;
        if (p.Bits is { Count: > 0 } && value.EndsWith(']') && value.LastIndexOf('[') is > 0 and var bracket) value = value[..bracket].Trim();
        if (p.Unit is { Length: > 0 } u && value.EndsWith(u, StringComparison.Ordinal)) value = value[..^u.Length].Trim();
        if (p.Enum is { Count: > 0 } && value.EndsWith(')') && value.LastIndexOf('(') is > 0 and var open) value = value[(open + 1)..^1];
        return value;
    }

    /// <summary>Writes an edited tag: the text may be a value with or without its unit, an enum label, ON/OFF or text.</summary>
    internal async Task WriteTagAsync(TagRow row, string text)
    {
        if (Master is not { } master) { TagStatus = "Connect first to write."; return; }
        var p = row.Point;
        var value = ValueToWrite(p, text);
        try
        {
            var request = TagMap.BuildWrite(p, value);
            var t = await master.ExecuteAsync((byte)TagUnit, request);
            TagStatus = t.IsSuccess ? $"Wrote {p.Name} = {value}."
                : t.Response is ExceptionResponse e ? $"Write of {p.Name} refused: exception {(byte)e.Code:X2} {e.Code}." : $"Write of {p.Name} failed: {t.Outcome} {t.Error}";
            if (_poller is { } poller && _tagMap?.Blocks.FirstOrDefault(b => b.Points.Contains(p)) is { } block)
                await poller.PollOnceAsync(block.ToPollGroup((byte)TagUnit, TimeSpan.FromMilliseconds(TagIntervalMs)));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            TagStatus = $"Can't write '{text}' to {p.Name}: {ex.Message}";
        }
    }

    /// <summary>Counters for the dashboard; reset on every connect.</summary>
    public LinkStatistics Statistics { get; } = new();

    /// <summary>What the link is, for the dashboard's hints.</summary>
    public LinkContext? LinkContext { get; private set; }

    /// <summary>The live master while connected (used by the frame tools to send raw PDUs).</summary>
    public ModbusMaster? Master => _poller?.Master;

    [RelayCommand]
    public async Task ConnectAsync()
    {
        if (IsConnected) return;
        try
        {
            var transport = Link.CreateTransport();
            await transport.OpenAsync();
            var master = new ModbusMaster(transport, Link.Framing, new MasterOptions
            {
                ResponseTimeout = TimeSpan.FromMilliseconds(Math.Max(10, TimeoutMs)),
                Retries = Math.Max(0, Retries),
                SerialTiming = Link.Timing,
            });
            Statistics.Reset();
            _statistics = Statistics.Attach(master);
            LinkContext = Engine.Testing.LinkContext.For(master);
            long? origin = null;
            master.Traffic += e => _ui.Post(() =>
            {
                if (!TraceEnabled) return;
                origin ??= e.TimestampUs;
                Traffic.Append($"{(e.TimestampUs - origin.Value) / 1000.0,12:0.000} ms  {(e.Direction == TrafficDirection.Sent ? "TX" : "RX")}  {Hex(e.Data)}");
            });
            _poller = new Poller(master);
            _poller.Polled += r => _ui.Post(() =>
            {
                if (Groups.FirstOrDefault(g => g.Id == r.Group.Id) is { } g) g.Apply(r);
                else ApplyTags(r);
            });
            StartLog(master);
            IsConnected = true;
            PushGroups();
            _poller.Start();
            Status = $"Connected: {transport.Description}, {Link.Framing} framing.";
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Security.Authentication.AuthenticationException or FormatException or IOException or UnauthorizedAccessException or TimeoutException or System.Net.Sockets.SocketException or InvalidOperationException or ArgumentException)
        {
            Status = $"Connect failed: {ex.Message}";
        }
        OnPropertyChanged(nameof(Master));
    }

    [RelayCommand]
    public async Task DisconnectAsync()
    {
        if (_poller is { } p)
        {
            _poller = null;
            _statistics?.Dispose();
            _statistics = null;
            await p.StopAsync();
            StopLog();
            await p.Master.DisposeAsync();
        }
        IsConnected = false;
        Status = "Disconnected.";
        OnPropertyChanged(nameof(Master));
    }

    [RelayCommand]
    public void AddGroup()
    {
        var last = Groups.LastOrDefault();
        var g = new PollGroupViewModel(Write)
        {
            Name = $"Group {Groups.Count + 1}",
            UnitId = last?.UnitId ?? 1,
            Function = last?.Function ?? FunctionCode.ReadHoldingRegisters,
            Start = last is null ? 0 : last.Start + last.Count,
        };
        Groups.Add(g);
        SelectedGroup = g;
    }

    /// <summary>Replaces the poll groups (opening a project).</summary>
    public void ReplaceGroups(IEnumerable<Project.ProjectPollGroup> groups)
    {
        Groups.Clear();
        foreach (var g in groups)
        {
            Groups.Add(new PollGroupViewModel(Write, g.ToPollGroup())
            {
                Format = g.Type,
                WordOrder = ValueFormats.ParseWordOrder(g.Order),
            });
        }
        SelectedGroup = Groups.FirstOrDefault();
    }

    private bool HasSelection => SelectedGroup is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void RemoveGroup()
    {
        if (SelectedGroup is not { } g) return;
        var i = Groups.IndexOf(g);
        Groups.Remove(g);
        SelectedGroup = Groups.Count == 0 ? null : Groups[Math.Min(i, Groups.Count - 1)];
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public async Task PollNowAsync()
    {
        if (SelectedGroup is not { } g || _poller is null) return;
        if (g.ToModel(out var error) is not { } model) { g.Status = error!; return; }
        await _poller.PollOnceAsync(model);
    }

    [RelayCommand]
    public void ClearTraffic() => Traffic.Clear();

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PollGroupViewModel.Status) or nameof(PollGroupViewModel.Statistics) or nameof(PollGroupViewModel.HasError)
            or nameof(PollGroupViewModel.Format) or nameof(PollGroupViewModel.WordOrder)) return;
        PushGroups();
    }

    private void PushGroups()
    {
        if (_poller is null) return;
        var models = new List<PollGroup>();
        foreach (var g in Groups)
        {
            if (g.ToModel(out var error) is { } m) models.Add(m);
            else g.Status = error!;
        }
        if (_tagMap is { } map && TagUnit is >= 0 and <= 255 && TagIntervalMs >= 10)
            models.AddRange(map.Blocks.Select(b => b.ToPollGroup((byte)TagUnit, TimeSpan.FromMilliseconds(TagIntervalMs))));
        _poller.SetGroups(models);
    }

    private void StartLog(ModbusMaster master)
    {
        try
        {
            if (Log.Open() is { } log)
            {
                _log = log;
                _logger = new MasterTrafficLog(master, log, master.Transport.Description);
            }
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Status = $"Not logging: {ex.Message}";
        }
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

    private void RestartLog()
    {
        StopLog();
        if (Master is { } m) StartLog(m);
    }

    /// <summary>Writes an edited grid value: FC 05 for a coil, FC 06 for one register, FC 16 for wider values.</summary>
    private void Write(PollGroupViewModel group, PointRow row, string text) => _ = WriteAsync(group, row, text);

    internal async Task WriteAsync(PollGroupViewModel group, PointRow row, string text)
    {
        if (Master is not { } master) { group.Status = "Connect first to write."; return; }
        try
        {
            ModbusRequest request;
            if (group.Function == FunctionCode.ReadCoils)
            {
                var on = text.Trim().ToLowerInvariant() switch
                {
                    "1" or "on" or "true" => true,
                    "0" or "off" or "false" => false,
                    _ => throw new FormatException("Coil value must be 1/0 or on/off."),
                };
                request = WriteSingleCoilRequest.Create((ushort)row.Address, on);
            }
            else
            {
                var regs = ValueFormats.Encode(text, group.Format, group.WordOrder);
                request = regs.Length == 1 ? new WriteSingleRegisterRequest((ushort)row.Address, regs[0]) : new WriteMultipleRegistersRequest((ushort)row.Address, regs);
            }
            var t = await master.ExecuteAsync((byte)group.UnitId, request);
            group.Status = t.IsSuccess
                ? $"Wrote {text} to {row.Address} ({FunctionCodeInfo.Describe((byte)request.Function)})."
                : t.Response is ExceptionResponse e ? $"Write refused: exception {(byte)e.Code:X2} {e.Code}." : $"Write failed: {t.Outcome} {t.Error}";
            group.HasError = !t.IsSuccess;
            if (group.ToModel(out _) is { } model && _poller is { } p) await p.PollOnceAsync(model);
        }
        catch (FormatException ex)
        {
            group.Status = $"Can't write '{text}': {ex.Message}";
            group.HasError = true;
        }
    }

    internal static string Hex(ReadOnlySpan<byte> data) => string.Join(" ", data.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
