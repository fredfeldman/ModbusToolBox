using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Project;

/// <summary>Options for reading a register map CSV.</summary>
public sealed record CsvImportOptions
{
    /// <summary>Addresses are register numbers counted from 1 (as many manuals list them), not 0-based protocol addresses.</summary>
    public bool OneBased { get; init; }

    /// <summary>Table for rows without one (and without a 0x/1x/3x/4x reference in the address).</summary>
    public DataTable DefaultTable { get; init; } = DataTable.HoldingRegisters;

    /// <summary>
    /// Column choices that override the header names, for vendor sheets with headers the importer doesn't know:
    /// field (<see cref="RegisterMapCsv.Columns"/>) → the column's header text, its letter (A, B … AA) or #N for the
    /// Nth column. An empty value leaves the field out even if a header names it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Columns { get; init; }

    /// <summary>
    /// Five- and six-digit addresses as Modicon references (30001 = input register 0): null reads them so only on
    /// rows without a table (a table column means the address is the address, as in SunSpec maps at 40000+);
    /// true on every row, checking the reference against the row's table; false never.
    /// </summary>
    public bool? Modicon { get; init; }

    /// <summary>Line of the header row (a workbook's row number). By default the first of the first 30 rows that has a name and an address column.</summary>
    public int? HeaderLine { get; init; }

    /// <summary>
    /// Worksheet of an Excel workbook to read, by name or number (1 = the first visible sheet). By default the first
    /// visible sheet with a header row, or else the first.
    /// </summary>
    public string? Sheet { get; init; }
}

/// <summary>
/// The rows of a register map, read from CSV text (<see cref="RegisterMapCsv.Read"/>) or from a file, which may
/// be an Excel workbook (<see cref="RegisterMapCsv.ReadFile"/>).
/// </summary>
public sealed class RegisterMapSheet
{
    internal RegisterMapSheet(List<SheetRow> rows, string? name = null, IReadOnlyList<string>? sheets = null)
    {
        Rows = rows;
        Name = name;
        Sheets = sheets ?? [];
    }

    internal List<SheetRow> Rows { get; }

    /// <summary>The worksheet read; null for CSV.</summary>
    public string? Name { get; }

    /// <summary>The workbook's visible worksheets; empty for CSV.</summary>
    public IReadOnlyList<string> Sheets { get; }
}

public sealed record CsvImportResult(List<PointDefinition> Points, List<string> Errors, List<string> Warnings)
{
    public bool Success => Errors.Count == 0;
}

/// <summary>
/// The header row the importer found and what it makes of each column: <see cref="Fields"/>[i] is the field
/// column i fills, or null. <see cref="Samples"/>[i] is the first value under it. <see cref="Error"/> says why
/// the file can't be read as it stands (no name or address column, a chosen column that isn't there).
/// </summary>
public sealed record CsvLayout(int HeaderLine, IReadOnlyList<string> Headers, IReadOnlyList<string?> Fields, IReadOnlyList<string> Samples, string? Error);

/// <summary>
/// Register maps as CSV (PLAN.md §3.10), to and from profile points: name, table, address, type, word order,
/// scale, offset, unit, access, size, description and enum labels. Reading is forgiving, since maps come from
/// vendor manuals and spreadsheets: the header names columns in any order (with common alternative names),
/// the separator is comma, semicolon or tab, and an address may be a Modicon reference such as 40001 or 300010.
/// Excel workbooks (.xlsx, .xlsm) are read directly, a sheet at a time (<see cref="XlsxWorkbook"/>); their
/// line numbers are the sheet's row numbers.
/// </summary>
public static class RegisterMapCsv
{
    public static readonly string[] Columns = ["name", "table", "address", "type", "order", "scale", "offset", "unit", "access", "size", "description", "enum"];

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["name"] = "name", ["tag"] = "name", ["point"] = "name", ["label"] = "name", ["parameter"] = "name", ["variable"] = "name",
        ["table"] = "table", ["area"] = "table", ["data area"] = "table", ["register type"] = "table", ["object type"] = "table", ["memory area"] = "table",
        ["address"] = "address", ["addr"] = "address", ["register"] = "address", ["reg"] = "address", ["register address"] = "address", ["start address"] = "address",
        ["type"] = "type", ["data type"] = "type", ["datatype"] = "type", ["format"] = "type", ["value type"] = "type",
        ["order"] = "order", ["word order"] = "order", ["wordorder"] = "order", ["byte order"] = "order", ["endianness"] = "order", ["endian"] = "order", ["swap"] = "order",
        ["scale"] = "scale", ["multiplier"] = "scale", ["gain"] = "scale", ["factor"] = "scale", ["scaling"] = "scale",
        ["offset"] = "offset",
        ["unit"] = "unit", ["units"] = "unit", ["uom"] = "unit", ["eng unit"] = "unit", ["engineering unit"] = "unit",
        ["access"] = "access", ["rw"] = "access", ["r/w"] = "access", ["read/write"] = "access", ["mode"] = "access",
        ["size"] = "size", ["length"] = "size", ["registers"] = "size", ["words"] = "size",
        ["description"] = "description", ["desc"] = "description", ["comment"] = "description", ["comments"] = "description", ["note"] = "description", ["notes"] = "description",
        ["enum"] = "enum", ["values"] = "enum", ["labels"] = "enum", ["states"] = "enum",
        // Vendor manuals and PLC export sheets.
        ["register name"] = "name", ["parameter name"] = "name", ["tag name"] = "name", ["point name"] = "name", ["signal"] = "name", ["signal name"] = "name",
        ["variable name"] = "name", ["object name"] = "name",
        ["function code"] = "table", ["function"] = "table", ["fc"] = "table", ["type of register"] = "table", ["reg type"] = "table",
        ["modbus address"] = "address", ["register number"] = "address", ["register no"] = "address", ["reg no"] = "address", ["reg #"] = "address",
        ["register #"] = "address", ["address #"] = "address", ["start register"] = "address", ["start"] = "address", ["offset address"] = "address",
        ["data format"] = "type", ["value format"] = "type", ["data size"] = "type",
        ["scale factor"] = "scale", ["resolution"] = "scale", ["scaling factor"] = "scale", ["ratio"] = "scale",
        ["unit of measure"] = "unit", ["engineering units"] = "unit", ["eng units"] = "unit",
        ["permission"] = "access", ["read write"] = "access", ["attribute"] = "access",
        ["number of registers"] = "size", ["no of registers"] = "size", ["quantity"] = "size", ["count"] = "size", ["word count"] = "size", ["num regs"] = "size",
        ["remarks"] = "description", ["remark"] = "description", ["explanation"] = "description", ["meaning"] = "description",
        ["value labels"] = "enum", ["enumeration"] = "enum", ["options"] = "enum",
    };

    /// <summary>Rows that only hold space in the map: skipped with one warning.</summary>
    private static readonly Regex Placeholder = new(@"^(reserved|spare|unused|not used|n/?a|-+)(\s*\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Range = new(@"^(.+?)\s*(?:\.\.|~|–|—|\bto\b|-)\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const int HeaderSearchRows = 30;

    // ---------------- export ----------------

    /// <summary>Writes the points with a header row. Use ';' for spreadsheets set to a decimal comma.</summary>
    public static void Write(TextWriter w, IEnumerable<PointDefinition> points, char separator = ',')
    {
        w.WriteLine(string.Join(separator, Columns));
        foreach (var p in points)
        {
            string[] cells =
            [
                p.Name,
                TableName(p.Table),
                p.Address.ToString(CultureInfo.InvariantCulture),
                p.IsBit ? "" : ValueFormats.Name(p.Type),
                p.IsBit || p.Width < 2 || p.Type == ValueFormat.Ascii ? "" : p.Order,
                p.Scale == 1 ? "" : Num(p.Scale),
                p.Offset == 0 ? "" : Num(p.Offset),
                p.Unit ?? "",
                p.Access switch { PointAccess.ReadOnly => "r", PointAccess.WriteOnly => "w", _ => "rw" },
                p.Type == ValueFormat.Ascii && !p.IsBit ? (p.Size ?? 1).ToString(CultureInfo.InvariantCulture) : "",
                p.Description ?? "",
                p.Enum is { Count: > 0 } e ? string.Join("; ", e.Select(kv => $"{kv.Key}={kv.Value}")) : "",
            ];
            w.WriteLine(string.Join(separator, cells.Select(c => Quote(c, separator))));
        }
    }

    /// <summary>Writes a CSV file with a BOM so Excel reads it as UTF-8.</summary>
    public static void Save(string path, IEnumerable<PointDefinition> points, char separator = ',')
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        Write(w, points, separator);
    }

    // ---------------- import ----------------

    /// <summary>Reads a CSV file or an Excel workbook; a file that can't be read as either gives the reason as an error.</summary>
    public static CsvImportResult Load(string path, CsvImportOptions? options = null)
    {
        RegisterMapSheet sheet;
        try
        {
            sheet = ReadFile(path, options);
        }
        catch (FormatException ex)
        {
            return new([], [ex.Message], []);
        }
        return Parse(sheet, options);
    }

    public static CsvImportResult Parse(string text, CsvImportOptions? options = null) => Parse(Read(text), options);

    /// <summary>The rows of CSV text (comma, semicolon or tab separated).</summary>
    public static RegisterMapSheet Read(string text) => new(ReadTable(text));

    /// <summary>
    /// The rows of a CSV file or an Excel workbook (.xlsx, .xlsm; recognised by content, whatever the extension),
    /// from the sheet <see cref="CsvImportOptions.Sheet"/> names or the first with a header row. Throws
    /// <see cref="FormatException"/> for an old binary .xls file, a damaged workbook or a sheet that isn't there.
    /// </summary>
    public static RegisterMapSheet ReadFile(string path, CsvImportOptions? options = null)
    {
        options ??= new CsvImportOptions();
        // Excel keeps files it has open locked for writing; reading alongside it still works.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[4];
        var read = file.ReadAtLeast(head, 4, throwOnEndOfStream: false);
        if (read == 4 && head is [0x50, 0x4B, 0x03, 0x04])
        {
            file.Dispose();
            return ReadWorkbook(path, options);
        }
        if (read == 4 && head is [0xD0, 0xCF, 0x11, 0xE0])
            // Password-protected .xlsx files are stored the same way as .xls.
            throw new FormatException($"{Path.GetFileName(path)} is an old Excel 97–2003 file (.xls) or a password-protected workbook; save it as .xlsx without a password, or as CSV.");
        if (options.Sheet is not null) throw new FormatException($"{Path.GetFileName(path)} is a CSV file, so it has no sheets to choose from.");
        file.Position = 0;
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return Read(reader.ReadToEnd());
    }

    private static RegisterMapSheet ReadWorkbook(string path, CsvImportOptions options)
    {
        using var book = XlsxWorkbook.Open(path);
        var visible = book.Sheets.Where(s => !s.Hidden).ToList();
        var names = visible.Select(s => s.Name).ToList();
        if (options.Sheet is { } spec)
        {
            spec = spec.Trim();
            var sheet = book.Sheets.FirstOrDefault(s => s.Name.Trim().Equals(spec, StringComparison.OrdinalIgnoreCase))
                ?? (int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= visible.Count ? visible[n - 1] : null)
                ?? throw new FormatException($"There's no sheet '{spec}'; the workbook has {SheetList(names)}.");
            return new(Usable(book.ReadSheet(sheet), comments: false), sheet.Name, names);
        }
        RegisterMapSheet? first = null;
        foreach (var s in visible)
        {
            var rows = Usable(book.ReadSheet(s), comments: false);
            if (rows.Count == 0) continue;
            var sheet = new RegisterMapSheet(rows, s.Name, names);
            if (FindHeader(rows, options).Error is null) return sheet;
            first ??= sheet;
        }
        return first ?? new([], names.FirstOrDefault(), names);
    }

    private static string SheetList(IReadOnlyList<string> names) =>
        names.Count == 0 ? "no visible sheets" : string.Join(", ", names.Take(10).Select(n => $"'{n}'")) + (names.Count > 10 ? " …" : "");

    public static CsvImportResult Parse(RegisterMapSheet sheet, CsvImportOptions? options = null)
    {
        options ??= new CsvImportOptions();
        var points = new List<PointDefinition>();
        var errors = new List<string>();
        var warnings = new List<string>();
        var rows = sheet.Rows;
        if (rows.Count == 0)
        {
            errors.Add(sheet.Name is null ? "The file has no rows." : $"Sheet '{sheet.Name}' has no rows.");
            return new(points, errors, warnings);
        }
        if (sheet.Sheets.Count > 1 && options.Sheet is null)
            warnings.Add($"Read sheet '{sheet.Name}' of {sheet.Sheets.Count} ({SheetList(sheet.Sheets)}); choose another sheet to read a different one.");

        var (headerIndex, header, error) = FindHeader(rows, options);
        if (error is not null)
        {
            errors.Add(error);
            return new(points, errors, warnings);
        }
        var headerRow = rows[headerIndex];
        if (headerIndex > 0) warnings.Add($"The header is on line {headerRow.Line}; {headerIndex} row(s) above it skipped.");
        foreach (var unknown in headerRow.Cells.Where((c, i) => (i >= header.Count || header[i] is null) && c.Trim().Length > 0))
            warnings.Add($"Column '{unknown.Trim()}' is not used.");
        // "Address (hex)", "Hex Address": the numbers are hex without a 0x.
        var addressColumn = header.IndexOf("address");
        var hexAddresses = addressColumn < headerRow.Cells.Count && headerRow.Cells[addressColumn].Contains("hex", StringComparison.OrdinalIgnoreCase);

        var noAddress = new List<int>();
        var placeholders = new List<int>();
        var continued = new List<int>();
        var nameColumn = header.IndexOf("name");
        var renamed = new List<string>();
        int withTable = 0, modiconLike = 0;
        foreach (var row in rows.Skip(headerIndex + 1))
        {
            string Cell(string key)
            {
                var i = header.IndexOf(key);
                return i >= 0 && i < row.Cells.Count ? row.Cells[i].Trim() : "";
            }
            var where = $"Line {row.Line}";
            try
            {
                var raw = Cell("name");
                // A workbook name cell merged down several rows names one point (a 32-bit value listed register by register).
                if (row.Merged?.Contains(nameColumn) == true)
                {
                    continued.Add(row.Line);
                    continue;
                }
                // Section headings ("Measurements") and notes have no address; reserved gaps hold no value.
                // A heading may sit in any column, so a row with a single cell is one too.
                if (row.Cells.Count(c => c.Trim().Length > 0) <= 1 || (Cell("address").Length == 0 && raw.Length > 0))
                {
                    noAddress.Add(row.Line);
                    continue;
                }
                if (raw.Length == 0) throw new FormatException("no name.");
                where += $" ({raw})";
                if (Placeholder.IsMatch(raw))
                {
                    placeholders.Add(row.Line);
                    continue;
                }
                var name = FormulaName(raw);
                if (name != raw) renamed.Add($"'{raw}' → '{name}'");
                var (table, address, span) = ParseAddressRange(Cell("address"), Cell("table"), options, hexAddresses);
                if (options.Modicon is null && !hexAddresses && Cell("table").Length > 0)
                {
                    withTable++;
                    var start = Range.Match(Cell("address")) is { Success: true } r ? r.Groups[1].Value : Cell("address");
                    if (TryModicon(start.Replace("_", "").Replace(" ", ""), out var mt, out _) && mt == table) modiconLike++;
                }
                var isBit = table is DataTable.Coils or DataTable.DiscreteInputs;
                var typeCell = Cell("type");
                var type = typeCell.Length > 0 && !isBit ? ParseType(typeCell) : ValueFormat.U16;
                var order = Cell("order") is { Length: > 0 } o ? ParseOrder(o) : "abcd";
                var size = Cell("size") is { Length: > 0 } s ? ParseSize(s) : (int?)null;
                if (type == ValueFormat.Ascii && size is null && span > 1) size = span;
                if (type != ValueFormat.Ascii && size is not null && size != ValueFormats.Width(type))
                    warnings.Add($"{where}: size {size} ignored; {ValueFormats.Name(type)} uses {ValueFormats.Width(type)} register(s).");
                else if (!isBit && span > 1 && span != (type == ValueFormat.Ascii ? size : ValueFormats.Width(type)))
                    warnings.Add(typeCell.Length == 0
                        ? $"{where}: the address spans {span} registers but no type is given; read as u16."
                        : $"{where}: the address spans {span} registers; {ValueFormats.Name(type)} uses {(type == ValueFormat.Ascii ? size : ValueFormats.Width(type))}.");
                var (scale, scaleUnit) = Cell("scale") is { Length: > 0 } sc ? ParseScale(sc) : (1, null);
                if (scale == 0) throw new FormatException("scale can't be 0.");
                var description = Cell("description") is { Length: > 0 } d ? d : null;
                var point = new PointDefinition
                {
                    Name = name,
                    Table = table,
                    Address = address,
                    Type = type,
                    Order = order,
                    Size = type == ValueFormat.Ascii ? size ?? 1 : null,
                    Scale = scale,
                    Offset = Cell("offset") is { Length: > 0 } off ? ParseNumber(off, "offset") : 0,
                    Unit = Cell("unit") is { Length: > 0 } u ? u : scaleUnit,
                    Access = Cell("access") is { Length: > 0 } a ? ParseAccess(a, table) : table is DataTable.InputRegisters or DataTable.DiscreteInputs ? PointAccess.ReadOnly : PointAccess.ReadWrite,
                    // Keep the sheet's own name when it had to change to be usable in formulas.
                    Description = name == raw ? description : description is null ? raw : $"{raw}: {description}",
                    Enum = Cell("enum") is { Length: > 0 } en ? ParseEnum(en) : null,
                };
                if (point.Address + point.Width > 0x10000) throw new FormatException($"{point.Width} register(s) from {point.Address} run past 65535.");
                if (points.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new FormatException(name == raw ? "the name is used twice." : $"the name '{name}' is used twice.");
                if (points.FirstOrDefault(p => p.Overlaps(point.Table, point.Address, point.Width)) is { } other)
                    warnings.Add($"{where}: overlaps {other}.");
                points.Add(point);
            }
            catch (FormatException ex)
            {
                errors.Add($"{where}: {ex.Message}");
            }
        }
        if (withTable > 0 && modiconLike == withTable)
            warnings.Add("Every address looks like a Modicon reference for its table (30001 = input register 0), but with a table column they were read as plain addresses; " +
                "import with Modicon references on (--modicon) if the manual means references.");
        if (noAddress.Count > 0) warnings.Add($"{noAddress.Count} row(s) without an address skipped (headings or notes?): {Lines(noAddress)}.");
        if (placeholders.Count > 0) warnings.Add($"{placeholders.Count} reserved/spare row(s) skipped: {Lines(placeholders)}.");
        if (continued.Count > 0) warnings.Add($"{continued.Count} row(s) under a merged name cell skipped; the point named above covers them: {Lines(continued)}.");
        if (renamed.Count > 0)
            warnings.Add($"{renamed.Count} name(s) changed to letters, digits, '_' and '.' so formulas can use them (the sheet's name is kept in the description): {string.Join(", ", renamed.Take(3))}{(renamed.Count > 3 ? " …" : "")}.");
        return new(points, errors, warnings);
    }

    /// <summary>
    /// The header row the import would use and the field each column fills, with a sample value per column, for
    /// choosing columns by hand. Null when the file has no rows.
    /// </summary>
    public static CsvLayout? Inspect(string text, CsvImportOptions? options = null) => Inspect(Read(text), options);

    /// <inheritdoc cref="Inspect(string, CsvImportOptions?)"/>
    public static CsvLayout? Inspect(RegisterMapSheet sheet, CsvImportOptions? options = null)
    {
        var rows = sheet.Rows;
        if (rows.Count == 0) return null;
        var (index, fields, error) = FindHeader(rows, options ?? new CsvImportOptions());
        var header = rows[index];
        var width = Math.Max(header.Cells.Count, rows.Skip(index + 1).Take(50).Select(r => r.Cells.Count).DefaultIfEmpty(0).Max());
        var headers = Enumerable.Range(0, width).Select(i => i < header.Cells.Count ? header.Cells[i].Trim() : "").ToList();
        // Samples from rows that look like data, not headings.
        var data = rows.Skip(index + 1).Take(50).Where(r => r.Cells.Count(c => c.Trim().Length > 0) > 1).ToList();
        var samples = Enumerable.Range(0, width)
            .Select(i => data.Select(r => i < r.Cells.Count ? r.Cells[i].Trim() : "").FirstOrDefault(c => c.Length > 0) ?? "")
            .ToList();
        return new CsvLayout(header.Line, headers, [.. Enumerable.Range(0, width).Select(i => i < fields.Count ? fields[i] : null)], samples, error);
    }

    /// <summary><see cref="Inspect(RegisterMapSheet, CsvImportOptions?)"/> of a CSV file or workbook; see <see cref="ReadFile"/> for what it throws.</summary>
    public static CsvLayout? InspectFile(string path, CsvImportOptions? options = null) => Inspect(ReadFile(path, options), options);

    /// <summary>Spreadsheet column letters: 0 → A, 25 → Z, 26 → AA.</summary>
    public static string ColumnLetter(int index)
    {
        var s = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }

    private static List<SheetRow> ReadTable(string text)
    {
        text = text.TrimStart('﻿');
        var separator = DetectSeparator(text);
        return Usable(ReadRows(text, separator), comments: true);
    }

    /// <summary>
    /// Rows with a value. In CSV a line holding only "# …" is a comment; a '#' column header or a row number such
    /// as "#1" beside other cells is not, and a workbook has no comments (a cell showing #N/A is a value to report).
    /// </summary>
    private static List<SheetRow> Usable(IEnumerable<SheetRow> rows, bool comments) =>
        [.. rows.Where(r => !(r.Cells.All(string.IsNullOrWhiteSpace)
            || comments && r.Cells[0].TrimStart().StartsWith('#') && r.Cells.Skip(1).All(string.IsNullOrWhiteSpace)))];

    /// <summary>Row index of the header and the field of each of its columns; an error when there's no usable one.</summary>
    private static (int Index, List<string?> Fields, string? Error) FindHeader(List<SheetRow> rows, CsvImportOptions options)
    {
        foreach (var key in options.Columns?.Keys ?? [])
            if (!Columns.Contains(key, StringComparer.OrdinalIgnoreCase))
                return (0, MapHeader(rows[0].Cells, null, out _), $"'{key}' isn't a field to fill; use {string.Join(", ", Columns)}.");

        if (options.HeaderLine is { } line)
        {
            var index = rows.FindIndex(r => r.Line == line);
            if (index < 0) return (0, MapHeader(rows[0].Cells, options.Columns, out _), $"Line {line} is empty or not in the file, so it can't be the header.");
            var fields = MapHeader(rows[index].Cells, options.Columns, out var missing);
            return (index, fields, missing ?? Incomplete(fields, line));
        }

        for (var i = 0; i < Math.Min(rows.Count, HeaderSearchRows); i++)
        {
            var fields = MapHeader(rows[i].Cells, options.Columns, out var missing);
            // A column chosen by letter or #N fits any row, so the header also needs text in the name and address cells
            // (a title row above it has none there).
            if (missing is null && Incomplete(fields, 0) is null && Labelled(rows[i].Cells, fields, "name") && Labelled(rows[i].Cells, fields, "address"))
                return (i, fields, null);
        }
        // No header found: guess the first of the widest rows (title rows above it have fewer cells), so columns can be chosen.
        var window = rows.Take(HeaderSearchRows).Select(r => r.Cells.Count(c => c.Trim().Length > 0)).ToList();
        var guess = window.IndexOf(window.Max());
        var first = MapHeader(rows[guess].Cells, options.Columns, out var notFound);
        return (guess, first, notFound ?? $"Line {rows[guess].Line}: no header row with a name and an address column in the first {HeaderSearchRows} rows. " +
            $"Name the columns ({string.Join(", ", Columns)}), or choose them (name=…, address=…).");

        static bool Labelled(List<string> cells, List<string?> fields, string field) =>
            fields.IndexOf(field) is var i && i >= 0 && i < cells.Count && cells[i].Trim().Length > 0;

        static string? Incomplete(List<string?> fields, int line) =>
            fields.Contains("name") && fields.Contains("address") ? null
            : $"Line {line}: the header needs a name and an address column{(fields.Contains("name") ? "; no address" : fields.Contains("address") ? "; no name" : "")}.";
    }

    /// <summary>The field each header cell fills: the first column a header name gives a field to, then the chosen columns.</summary>
    private static List<string?> MapHeader(List<string> cells, IReadOnlyDictionary<string, string>? columns, out string? missing)
    {
        missing = null;
        var fields = new List<string?>();
        foreach (var cell in cells)
        {
            var field = HeaderField(cell);
            fields.Add(field is not null && !fields.Contains(field) ? field : null);
        }
        foreach (var (key, spec) in columns ?? new Dictionary<string, string>())
        {
            var field = key.ToLowerInvariant();
            for (var i = 0; i < fields.Count; i++)
                if (fields[i] == field) fields[i] = null;
            if (spec.Trim().Length == 0) continue;
            var index = ColumnIndex(cells, spec.Trim());
            if (index < 0)
            {
                missing ??= $"There's no column '{spec.Trim()}' for {field}; give its header text, its letter (A, B …) or #N.";
                continue;
            }
            while (fields.Count <= index) fields.Add(null);
            fields[index] = field;
        }
        return fields;
    }

    private static int ColumnIndex(List<string> cells, string spec)
    {
        if (spec.StartsWith('#')) return int.TryParse(spec[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 1000 ? n - 1 : -1;
        var byName = cells.FindIndex(c => NormalHeader(c) == NormalHeader(spec));
        if (byName >= 0) return byName;
        if (spec.Length <= 3 && spec.All(char.IsAsciiLetter))
            return spec.ToUpperInvariant().Aggregate(0, (acc, c) => acc * 26 + (c - 'A' + 1)) - 1;
        return int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 1000 ? number - 1 : -1;
    }

    private static string? HeaderField(string cell)
    {
        var n = NormalHeader(cell);
        if (n.Length == 0) return null;
        if (Aliases.TryGetValue(n, out var field)) return field;
        // "Address (dec)", "Scale [x]": the words before the brackets.
        var bare = Regex.Replace(n, @"\s*[\(\[].*?[\)\]]\s*", " ").Trim();
        bare = Regex.Replace(bare, @"\s+", " ");
        if (bare.Length > 0 && Aliases.TryGetValue(bare, out field)) return field;
        // "Hex Address", "Address Hex", "Dec Address".
        var words = bare.Split(' ').Where(w => w is not ("hex" or "dec" or "decimal" or "hexadecimal")).ToArray();
        if (words.Length > 0 && Aliases.TryGetValue(string.Join(' ', words), out field)) return field;
        // "R/O or R/W", "Access (R/W)".
        return n.Contains("r/w") || n.Contains("r/o") || n.Contains("read/write") ? "access" : null;
    }

    private static string NormalHeader(string text)
    {
        var t = Regex.Replace(text.Trim().ToLowerInvariant(), @"\s+", " ");
        t = t.Replace(".", "").Replace("_", " ").TrimEnd(':', '*').Trim();
        return t;
    }

    private static string Lines(List<int> lines) =>
        "line" + (lines.Count > 1 ? "s " : " ") + string.Join(", ", lines.Take(8)) + (lines.Count > 8 ? " …" : "");

    /// <summary>
    /// A name formulas can use (letters, digits, '_' and '.', starting with a letter or '_'): "Voltage L1-N" →
    /// "Voltage_L1_N", "3-phase power" → "_3_phase_power". Reserved formula words get a trailing '_'.
    /// </summary>
    public static string FormulaName(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '_' or '.') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var name = sb.ToString().Trim('_', '.');
        if (name.Length == 0) throw new FormatException($"'{text}' has no letters or digits to make a name from.");
        if (!char.IsLetter(name[0])) name = "_" + name;
        if (name is "t" or "ts" or "value" or "state" or "pi" or "true" or "false") name += "_";
        return name;
    }

    /// <summary>A profile from imported points; the register map is just the points.</summary>
    public static DeviceProfile ToProfile(IEnumerable<PointDefinition> points, string name, string? source = null) => new()
    {
        Name = name,
        Source = source ?? "register map CSV",
        Draft = true,
        Points = [.. points],
    };

    // ---------------- parsing helpers ----------------

    /// <summary>An address or a range ("40001-40002", "100..101", "0x10 to 0x11"): the table, the start and how many addresses it spans.</summary>
    internal static (DataTable Table, ushort Address, int Span) ParseAddressRange(string address, string table, CsvImportOptions options, bool hex = false)
    {
        var m = Range.Match(address.Trim());
        if (!m.Success)
        {
            var (t, a) = ParseAddress(address, table, options, hex);
            return (t, a, 1);
        }
        var (startTable, start) = ParseAddress(m.Groups[1].Value, table, options, hex);
        var (endTable, end) = ParseAddress(m.Groups[2].Value, table, options, hex);
        if (endTable != startTable) throw new FormatException($"the range {address} spans two tables.");
        if (end < start) throw new FormatException($"the range {address} ends before it starts.");
        return (startTable, start, end - start + 1);
    }

    internal static (DataTable Table, ushort Address) ParseAddress(string address, string table, CsvImportOptions options, bool hex = false)
    {
        if (address.Length == 0) throw new FormatException("no address.");
        var a = address.Replace("_", "").Replace(" ", "");
        if (!hex && options.Modicon != false && (table.Length == 0 || options.Modicon == true) && TryModicon(a, out var mt, out var ma))
        {
            if (table.Length > 0 && ParseTable(table) != mt)
                throw new FormatException($"{address} is a Modicon reference to the {TableName(mt)} table, but the row's table is {TableName(ParseTable(table))}.");
            return (mt, ma);
        }
        var t = table.Length > 0 ? ParseTable(table) : options.DefaultTable;
        long value;
        if (hex && !a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && !a.EndsWith('h') && !a.EndsWith('H')) a = "0x" + a;
        if (a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(a[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)) throw new FormatException($"'{address}' is not an address.");
        }
        else if (a.EndsWith('h') || a.EndsWith('H'))
        {
            if (!long.TryParse(a[..^1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)) throw new FormatException($"'{address}' is not an address.");
        }
        else if (!long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            throw new FormatException($"'{address}' is not an address.");
        // With a table given the address is taken as it is: 40002 in "holding" is protocol address 40002 (SunSpec maps live there).
        if (options.OneBased) value--;
        return value is >= 0 and <= 65535 ? (t, (ushort)value) : throw new FormatException($"address {address} is outside {(options.OneBased ? "1–65536" : "0–65535")}.");
    }

    /// <summary>0xxxx coils, 1xxxx discrete inputs, 3xxxx input registers, 4xxxx holding registers (5 or 6 digits, counted from 1).</summary>
    private static bool TryModicon(string a, out DataTable table, out ushort address)
    {
        table = default;
        address = 0;
        if (a.Length is not (5 or 6) || !a.All(char.IsAsciiDigit)) return false;
        DataTable? t = a[0] switch
        {
            '0' => DataTable.Coils,
            '1' => DataTable.DiscreteInputs,
            '3' => DataTable.InputRegisters,
            '4' => DataTable.HoldingRegisters,
            _ => null,
        };
        var n = int.Parse(a[1..], CultureInfo.InvariantCulture);
        if (t is null || n < 1 || n > 65536) return false;
        // 0xxxx with five digits is also an ordinary number; only treat it as a reference when written with its leading zero.
        table = t.Value;
        address = (ushort)(n - 1);
        return true;
    }

    public static DataTable ParseTable(string text)
    {
        var t = Regex.Replace(text.Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " "), @"\s+", " ");
        // "Holding Register (4x)": the words, else what's in the brackets.
        var bare = Regex.Replace(t, @"\s*\(.*?\)\s*", " ").Trim();
        if (TableWord(bare.Length > 0 ? bare : t.Trim('(', ')')) is { } table) return table;
        if (bare != t && Regex.Match(t, @"\((.*?)\)") is { Success: true } inner && TableWord(inner.Groups[1].Value.Trim()) is { } fromBrackets) return fromBrackets;
        throw new FormatException($"'{text.Trim()}' is not a table (holding, input, coils or discrete, or a function code).");
    }

    private static DataTable? TableWord(string t)
    {
        switch (t)
        {
            case "holding" or "holding register" or "holding registers" or "holding reg" or "hr" or "4x" or "output register" or "output registers"
                or "analog output" or "analogue output" or "ao" or "rw register" or "read write register":
                return DataTable.HoldingRegisters;
            case "input" or "input register" or "input registers" or "input reg" or "ir" or "3x" or "analog input" or "analogue input" or "ai"
                or "read only register":
                return DataTable.InputRegisters;
            case "coils" or "coil" or "co" or "0x" or "output" or "outputs" or "digital output" or "do" or "coil status":
                return DataTable.Coils;
            case "discrete" or "discrete input" or "discrete inputs" or "di" or "1x" or "input status" or "digital input" or "status input":
                return DataTable.DiscreteInputs;
        }
        // Function codes: "FC3", "03", "0x04", "3/6/16" (the read code comes first) [MB-AP] §6.
        var m = Regex.Match(t, @"^(?:fc|function|func)?\s*(?:0x)?0*(\d{1,2})(?:\s*[/,&+;]\s*.*)?$");
        if (!m.Success) return null;
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) switch
        {
            1 or 5 or 15 => DataTable.Coils,
            2 => DataTable.DiscreteInputs,
            3 or 6 or 16 or 22 or 23 => DataTable.HoldingRegisters,
            4 => DataTable.InputRegisters,
            _ => null,
        };
    }

    internal static ValueFormat ParseType(string text)
    {
        // "UINT32 (2 registers)", "Float [IEEE 754]".
        var t = Regex.Replace(text, @"[\(\[].*?[\)\]]", "").Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
        if (t.Length == 0) t = text.Trim().ToLowerInvariant();
        t = t switch
        {
            "uint16" or "uint" or "word" or "unsigned" or "ushort" or "u" or "unsigned16" or "uint16t" or "16bitunsigned" or "unsigned16bit"
                or "ui16" or "uns16" or "bitfield16" or "bitfield" or "bitmap" or "bitmap16" or "enum16" or "enum" or "uinteger" => "u16",
            "int16" or "int" or "short" or "signed" or "integer" or "signed16" or "int16t" or "sint16" or "16bitsigned" or "signed16bit"
                or "si16" or "i16" or "sunssf" or "sinteger" => "s16",
            "uint32" or "dword" or "udint" or "ulong32" or "unsigned32" or "uint32t" or "32bitunsigned" or "unsigned32bit" or "ui32"
                or "acc32" or "ulong" or "bitfield32" or "bitmap32" or "enum32" => "u32",
            "int32" or "dint" or "long" or "signed32" or "int32t" or "sint32" or "32bitsigned" or "signed32bit" or "si32" or "i32" => "s32",
            "float" or "float32" or "real" or "single" or "ieee754" or "32bitfloat" or "float32bit" or "fp32" or "fl32" or "ieeefloat"
                or "ieee754float" or "floatingpoint" or "floatingpoint32" or "real32" => "f32",
            "double" or "float64" or "lreal" or "64bitfloat" or "float64bit" or "fp64" or "real64" or "doubleprecision" => "f64",
            "uint64" or "ulint" or "qword" or "unsigned64" or "uint64t" or "acc64" or "64bitunsigned" => "u64",
            "int64" or "lint" or "signed64" or "int64t" or "sint64" or "64bitsigned" => "s64",
            "string" or "text" or "char" or "chars" or "str" or "asciistring" or "chararray" => "ascii",
            "bool" or "bit" or "boolean" => "u16",
            _ => t,
        };
        if (ValueFormats.Names.Contains(t)) return ValueFormats.Parse(t);
        throw new FormatException($"'{text}' is not a type ({string.Join(", ", ValueFormats.Names)}).");
    }

    /// <summary>
    /// A scale as manuals write it: 0.1, "x0.1", "×0.1", "/10", "÷10", "1/10", "10^-1", or with its unit ("0.1 V",
    /// "0.01Hz"). Returns the multiplier and the unit if one was written.
    /// </summary>
    internal static (double Scale, string? Unit) ParseScale(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return (ParseNumber(t, "scale"), null);
        if (t.Length > 1 && t[0] is 'x' or 'X' or '×' or '*') return (ParseNumber(t[1..], "scale"), null);
        if (t.Length > 1 && t[0] is '/' or '÷') return (1 / NonZero(ParseNumber(t[1..], "scale")), null);
        if (Regex.Match(t, @"^1\s*/\s*(.+)$") is { Success: true } frac) return (1 / NonZero(ParseNumber(frac.Groups[1].Value, "scale")), null);
        if (Regex.Match(t, @"^10\s*\^\s*([+-]?\d+)$") is { Success: true } pow) return (Math.Pow(10, int.Parse(pow.Groups[1].Value, CultureInfo.InvariantCulture)), null);
        if (Regex.Match(t, @"^([+-]?[\d.,]+(?:[eE][+-]?\d+)?)\s*([^\d\s.,].*)$") is { Success: true } unit)
            return (ParseNumber(unit.Groups[1].Value, "scale"), unit.Groups[2].Value.Trim());
        return (ParseNumber(t, "scale"), null);

        static double NonZero(double v) => v != 0 ? v : throw new FormatException("scale can't divide by 0.");
    }

    internal static string ParseOrder(string text) => text.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "") switch
    {
        "abcd" or "big" or "bigendian" or "be" or "msw" or "highfirst" or "normal" or "none" or "1234" => "abcd",
        "cdab" or "wordswap" or "wordswapped" or "swapped" or "lsw" or "lowfirst" or "3412" => "cdab",
        "badc" or "byteswap" or "byteswapped" or "2143" => "badc",
        "dcba" or "little" or "littleendian" or "le" or "4321" => "dcba",
        var t => throw new FormatException($"'{t}' is not a word order (abcd, cdab, badc or dcba)."),
    };

    internal static PointAccess ParseAccess(string text, DataTable table)
    {
        var access = Regex.Replace(text, @"\(.*?\)", "").Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "") switch
        {
            "rw" or "r/w" or "readwrite" or "read/write" or "wr" or "w/r" or "r&w" or "read&write" or "readandwrite" or "rd/wr" or "r+w" => PointAccess.ReadWrite,
            "r" or "ro" or "read" or "readonly" or "r/o" or "rd" or "readable" => PointAccess.ReadOnly,
            "w" or "wo" or "write" or "writeonly" or "w/o" or "wr/o" or "wronly" => PointAccess.WriteOnly,
            var t => throw new FormatException($"'{t}' is not an access (r, w or rw)."),
        };
        if (access != PointAccess.ReadOnly && table is DataTable.InputRegisters or DataTable.DiscreteInputs)
            throw new FormatException($"{(table == DataTable.InputRegisters ? "input registers" : "discrete inputs")} are read-only [MB-AP] §4.3.");
        return access;
    }

    /// <summary>"0=Stopped; 1=Running" (also ':' and '|' or ',' as separators).</summary>
    internal static Dictionary<string, string> ParseEnum(string text)
    {
        var result = new Dictionary<string, string>();
        foreach (var part in text.Split([';', '|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var i = part.IndexOfAny(['=', ':']);
            if (i <= 0) throw new FormatException($"enum entry '{part}' should be value=label.");
            var key = part[..i].Trim();
            var number = ParseNumber(key, "enum value");
            result[number.ToString(CultureInfo.InvariantCulture)] = part[(i + 1)..].Trim();
        }
        return result;
    }

    /// <summary>Registers of a point: at most 125, what one FC 03/04 read can return [MB-AP] §6.3.</summary>
    private static int ParseSize(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= Protocol.ModbusLimits.MaxReadRegisters
            ? n
            : throw new FormatException($"size '{text}' must be 1–{Protocol.ModbusLimits.MaxReadRegisters} registers.");

    private static double ParseNumber(string text, string what)
    {
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(t[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h)) return h;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
        // A decimal comma, from a spreadsheet in a European locale ("0,1" in a semicolon-separated file).
        if (t.Count(c => c == ',') == 1 && !t.Contains('.') && double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
        throw new FormatException($"{what} '{text}' is not a number.");
    }

    public static string TableName(DataTable t) => t switch
    {
        DataTable.Coils => "coils",
        DataTable.DiscreteInputs => "discrete",
        DataTable.InputRegisters => "input",
        _ => "holding",
    };

    private static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string Quote(string s, char separator) =>
        s.IndexOfAny([separator, '"', '\n', '\r']) >= 0 || s != s.Trim() ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static char DetectSeparator(string text)
    {
        // The separator the widest of the first lines uses most: a title line above the header may have none.
        var lines = text.Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).Take(HeaderSearchRows).ToList();
        char[] candidates = [',', ';', '\t'];
        return candidates.MaxBy(s => lines.Select(l => l.Count(c => c == s)).DefaultIfEmpty(0).Max());
    }

    /// <summary>RFC 4180 rows: quoted fields may hold separators, quotes ("") and line breaks.</summary>
    private static IEnumerable<SheetRow> ReadRows(string text, char separator)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var line = 1;
        var rowLine = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else
                {
                    if (c == '\n') line++;
                    cell.Append(c);
                }
                continue;
            }
            if (c == '"' && cell.ToString().Trim().Length == 0) { cell.Clear(); quoted = true; }
            else if (c == separator) { cells.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r') { }
            else if (c == '\n')
            {
                cells.Add(cell.ToString());
                cell.Clear();
                yield return new SheetRow(rowLine, cells);
                cells = [];
                line++;
                rowLine = line;
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || cells.Count > 0)
        {
            cells.Add(cell.ToString());
            yield return new SheetRow(rowLine, cells);
        }
    }
}
