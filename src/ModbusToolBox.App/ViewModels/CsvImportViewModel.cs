using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ModbusToolBox.Project;

namespace ModbusToolBox.App.ViewModels;

/// <summary>One column of the CSV in the import dialog: its header, a sample value and the field it fills.</summary>
public sealed partial class CsvColumnRow(CsvImportViewModel owner, int index, string header, string sample, string field) : ObservableObject
{
    public int Index { get; } = index;
    public string Letter { get; } = RegisterMapCsv.ColumnLetter(index);
    public string Header { get; } = header;
    public string Sample { get; } = sample.ReplaceLineEndings(" ");
    public IReadOnlyList<string> Choices => CsvImportViewModel.FieldChoices;

    [ObservableProperty] private string _field = field;

    partial void OnFieldChanged(string value) => owner.ColumnChanged(this);
}

/// <summary>
/// The register map import dialog (PLAN.md §3.10): shows the header row the importer found and the field each
/// column fills, lets the person choose columns for a vendor sheet, and previews what the import gives.
/// </summary>
public sealed partial class CsvImportViewModel : ObservableObject
{
    public const string NotUsed = "(not used)";
    public static readonly IReadOnlyList<string> FieldChoices = [NotUsed, .. RegisterMapCsv.Columns];

    private readonly string? _path;
    private RegisterMapSheet _map;
    private bool _loading;

    public CsvImportViewModel(string text, string fileName) : this(RegisterMapCsv.Read(text), fileName, null) { }

    private CsvImportViewModel(RegisterMapSheet map, string fileName, string? path)
    {
        _map = map;
        _path = path;
        FileName = fileName;
        _sheet = map.Name ?? "";
        Layout(null);
    }

    /// <summary>A CSV file or Excel workbook; throws <see cref="FormatException"/> for a file that's neither (see <see cref="RegisterMapCsv.ReadFile"/>).</summary>
    public static CsvImportViewModel FromFile(string path) => new(RegisterMapCsv.ReadFile(path), Path.GetFileName(path), path);

    public string FileName { get; }

    /// <summary>The workbook's visible sheets; empty for CSV.</summary>
    public IReadOnlyList<string> Sheets => _map.Sheets;
    public bool HasSheets => _map.Sheets.Count > 1;

    /// <summary>The worksheet shown; choosing another reads it and finds its header again.</summary>
    [ObservableProperty] private string _sheet;

    partial void OnSheetChanged(string value)
    {
        if (_loading || _path is null || value == _map.Name) return;
        try
        {
            _map = RegisterMapCsv.ReadFile(_path, new CsvImportOptions { Sheet = value });
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            Columns.Clear();
            Problems.Clear();
            Summary = ex.Message;
            CanImport = false;
            return;
        }
        Layout(null);
    }
    public ObservableCollection<CsvColumnRow> Columns { get; } = [];
    public ObservableCollection<string> Problems { get; } = [];

    [ObservableProperty] private bool _oneBased;
    [ObservableProperty] private bool _modicon;
    [ObservableProperty] private string _headerLine = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _canImport;

    public CsvImportResult? Result { get; private set; }

    partial void OnOneBasedChanged(bool value) => Preview();
    partial void OnModiconChanged(bool value) => Preview();

    partial void OnHeaderLineChanged(string value)
    {
        if (_loading) return;
        if (value.Trim().Length == 0) Layout(null);
        else if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line >= 1) Layout(line);
        else
        {
            Problems.Clear();
            Summary = "The header line must be a line number.";
            CanImport = false;
        }
    }

    /// <summary>Reads the header (found, or on the given line) and sets each column's field from its name.</summary>
    private void Layout(int? line)
    {
        _loading = true;
        try
        {
            Columns.Clear();
            var layout = RegisterMapCsv.Inspect(_map, new CsvImportOptions { HeaderLine = line });
            if (layout is null)
            {
                Problems.Clear();
                Summary = _map.Name is null ? "The file has no rows." : $"Sheet '{_map.Name}' has no rows.";
                CanImport = false;
                return;
            }
            for (var i = 0; i < layout.Headers.Count; i++)
                Columns.Add(new CsvColumnRow(this, i, layout.Headers[i], layout.Samples[i], layout.Fields[i] ?? NotUsed));
            if (line is null) HeaderLine = layout.HeaderLine.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _loading = false;
        }
        Preview();
    }

    /// <summary>A field fills one column: choosing it for this column takes it off any other.</summary>
    internal void ColumnChanged(CsvColumnRow row)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            if (row.Field != NotUsed)
                foreach (var other in Columns.Where(c => c != row && c.Field == row.Field)) other.Field = NotUsed;
        }
        finally
        {
            _loading = false;
        }
        Preview();
    }

    /// <summary>The options the import uses: every field set to its column (#N) or left out, so the choices here are exactly what's read.</summary>
    public CsvImportOptions Options() => new()
    {
        OneBased = OneBased,
        Modicon = Modicon ? true : null,
        HeaderLine = int.TryParse(HeaderLine.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : null,
        Sheet = _map.Name,
        Columns = RegisterMapCsv.Columns.ToDictionary(f => f, f => Columns.FirstOrDefault(c => c.Field == f) is { } c ? $"#{c.Index + 1}" : ""),
    };

    private void Preview()
    {
        if (_loading) return;
        Problems.Clear();
        if (Columns.Count == 0) return;
        Result = RegisterMapCsv.Parse(_map, Options());
        foreach (var e in Result.Errors) Problems.Add(e);
        foreach (var w in Result.Warnings) Problems.Add("Warning: " + w);
        CanImport = Result.Success && Result.Points.Count > 0;
        Summary = Result.Success
            ? $"{Result.Points.Count} point(s) to import{(Result.Warnings.Count > 0 ? $", {Result.Warnings.Count} warning(s)" : "")}."
            : $"{Result.Errors.Count} problem(s); choose the columns or fix the file. {Result.Points.Count} row(s) read so far.";
    }
}
