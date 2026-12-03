using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Tags;

namespace ModbusToolBox.App.ViewModels;

/// <summary>Rolling traffic log settings of one tab (master or monitor) and what the log is doing.</summary>
public sealed partial class TrafficLogSettingsViewModel(string prefix) : ObservableObject
{
    public string Prefix { get; } = prefix;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _folder = DefaultFolder;
    [ObservableProperty] private double _maxFileMb = 10;
    [ObservableProperty] private int _maxFiles = RollingLogOptions.DefaultMaxFiles;
    [ObservableProperty] private string _status = "";

    public static string DefaultFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Modbus Tool Box", "logs");

    /// <summary>A log with these settings when enabled, else null. Throws on a bad folder or limits.</summary>
    public RollingLog? Open()
    {
        if (!Enabled) return null;
        if (string.IsNullOrWhiteSpace(Folder)) throw new FormatException("Choose a folder for the traffic log.");
        if (MaxFileMb < 0.001) throw new FormatException("The log file size must be at least 0.001 MB.");
        if (MaxFiles < 1) throw new FormatException("Keep at least one log file.");
        var log = new RollingLog(new RollingLogOptions
        {
            Folder = Folder.Trim(),
            Prefix = Prefix,
            MaxFileBytes = (long)(MaxFileMb * 1024 * 1024),
            MaxFiles = MaxFiles,
        });
        Status = $"Logging to {log.Options.Describe()}.";
        return log;
    }

    /// <summary>A line for the status bar after the log closes.</summary>
    public void Closed(RollingLog log) =>
        Status = $"Logged {log.LinesWritten} line(s) in {log.FilesStarted} file(s){(log.CurrentFile is { } f ? $", last {Path.GetFileName(f)}" : "")}" +
                 (log.Errors > 0 ? $"; {log.Errors} write error(s): {log.LastError}" : ".");
}

/// <summary>One point of the Master tab's tag map: name, value with unit or enum label, raw registers.</summary>
public sealed partial class TagRow(PointDefinition point, Action<TagRow, string>? onEdit) : ObservableObject
{
    private string _value = "";
    private bool _updating;

    public PointDefinition Point { get; } = point;
    public string Name => Point.Name;
    public string Where => $"{Point.Table switch { DataTable.Coils => "Coil", DataTable.DiscreteInputs => "DI", DataTable.InputRegisters => "IR", _ => "HR" }} {Point.Address}{(Point.Width > 1 ? $"–{Point.Address + Point.Width - 1}" : "")}";
    public string Type => Point.IsBit ? "bit" : Point.Width > 1 && Point.Type != Protocol.Data.ValueFormat.Ascii ? $"{Protocol.Data.ValueFormats.Name(Point.Type)} {Point.Order}" : Protocol.Data.ValueFormats.Name(Point.Type);
    public string Unit => Point.Unit ?? "";
    public string Description => Point.Description ?? (Point.Enum is { Count: > 0 } e ? string.Join(", ", e.Select(kv => $"{kv.Key}={kv.Value}")) : "");

    /// <summary>Holding registers and coils that the profile doesn't mark read-only can be written by editing the value.</summary>
    public bool IsWritable => Point.Access != PointAccess.ReadOnly && Point.Table is DataTable.HoldingRegisters or DataTable.Coils;

    [ObservableProperty] private string _raw = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _changed;
    [ObservableProperty] private string _time = "";

    /// <summary>The value shown. Setting it from the UI writes it to the device (a number, enum label, ON/OFF or text).</summary>
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            OnPropertyChanged();
            if (!_updating && IsWritable) onEdit?.Invoke(this, value);
        }
    }

    internal void Update(TagValue v)
    {
        _updating = true;
        var shown = v.IsOk ? v.Display : "";
        Changed = _value != "" && _value != shown && v.IsOk;
        Value = shown;
        Raw = v.RawText;
        Error = v.Error ?? "";
        Time = v.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        _updating = false;
    }
}
