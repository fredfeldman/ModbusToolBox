using System.Globalization;
using System.Text;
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
}

public sealed record CsvImportResult(List<PointDefinition> Points, List<string> Errors, List<string> Warnings)
{
    public bool Success => Errors.Count == 0;
}

/// <summary>
/// Register maps as CSV (PLAN.md §3.10), to and from profile points: name, table, address, type, word order,
/// scale, offset, unit, access, size, description and enum labels. Reading is forgiving, since maps come from
/// vendor manuals and spreadsheets: the header names columns in any order (with common alternative names),
/// the separator is comma, semicolon or tab, and an address may be a Modicon reference such as 40001 or 300010.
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
    };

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

    public static CsvImportResult Load(string path, CsvImportOptions? options = null) => Parse(File.ReadAllText(path), options);

    public static CsvImportResult Parse(string text, CsvImportOptions? options = null)
    {
        options ??= new CsvImportOptions();
        var points = new List<PointDefinition>();
        var errors = new List<string>();
        var warnings = new List<string>();
        text = text.TrimStart('﻿');
        var separator = DetectSeparator(text);
        var rows = ReadRows(text, separator).Where(r => !(r.Cells.Count == 0 || r.Cells.All(string.IsNullOrWhiteSpace) || r.Cells[0].TrimStart().StartsWith('#'))).ToList();
        if (rows.Count == 0)
        {
            errors.Add("The file has no rows.");
            return new(points, errors, warnings);
        }

        var header = rows[0].Cells.Select(c => Aliases.TryGetValue(c.Trim(), out var k) ? k : null).ToList();
        if (!header.Contains("name") || !header.Contains("address"))
        {
            errors.Add($"Line {rows[0].Line}: the first row must name the columns, with at least 'name' and 'address' (known: {string.Join(", ", Columns)}).");
            return new(points, errors, warnings);
        }
        foreach (var unknown in rows[0].Cells.Where((c, i) => header[i] is null && c.Trim().Length > 0))
            warnings.Add($"Column '{unknown.Trim()}' is not used.");

        foreach (var row in rows.Skip(1))
        {
            string Cell(string key)
            {
                var i = header.IndexOf(key);
                return i >= 0 && i < row.Cells.Count ? row.Cells[i].Trim() : "";
            }
            var where = $"Line {row.Line}";
            try
            {
                var name = Cell("name");
                if (name.Length == 0) throw new FormatException("no name.");
                where += $" ({name})";
                var (table, address) = ParseAddress(Cell("address"), Cell("table"), options);
                var isBit = table is DataTable.Coils or DataTable.DiscreteInputs;
                var type = Cell("type") is { Length: > 0 } t && !isBit ? ParseType(t) : ValueFormat.U16;
                var order = Cell("order") is { Length: > 0 } o ? ParseOrder(o) : "abcd";
                var size = Cell("size") is { Length: > 0 } s ? ParseSize(s) : (int?)null;
                if (type != ValueFormat.Ascii && size is not null && size != ValueFormats.Width(type))
                    warnings.Add($"{where}: size {size} ignored; {ValueFormats.Name(type)} uses {ValueFormats.Width(type)} register(s).");
                var scale = Cell("scale") is { Length: > 0 } sc ? ParseNumber(sc, "scale") : 1;
                if (scale == 0) throw new FormatException("scale can't be 0.");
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
                    Unit = Cell("unit") is { Length: > 0 } u ? u : null,
                    Access = Cell("access") is { Length: > 0 } a ? ParseAccess(a, table) : table is DataTable.InputRegisters or DataTable.DiscreteInputs ? PointAccess.ReadOnly : PointAccess.ReadWrite,
                    Description = Cell("description") is { Length: > 0 } d ? d : null,
                    Enum = Cell("enum") is { Length: > 0 } en ? ParseEnum(en) : null,
                };
                if (point.Address + point.Width > 0x10000) throw new FormatException($"{point.Width} register(s) from {point.Address} run past 65535.");
                if (points.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new FormatException("the name is used twice.");
                if (points.FirstOrDefault(p => p.Overlaps(point.Table, point.Address, point.Width)) is { } other)
                    warnings.Add($"{where}: overlaps {other}.");
                points.Add(point);
            }
            catch (FormatException ex)
            {
                errors.Add($"{where}: {ex.Message}");
            }
        }
        return new(points, errors, warnings);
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

    internal static (DataTable Table, ushort Address) ParseAddress(string address, string table, CsvImportOptions options)
    {
        if (address.Length == 0) throw new FormatException("no address.");
        var a = address.Replace("_", "").Replace(" ", "");
        if (table.Length == 0 && TryModicon(a, out var mt, out var ma)) return (mt, ma);
        var t = table.Length > 0 ? ParseTable(table) : options.DefaultTable;
        long value;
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

    public static DataTable ParseTable(string text) => text.Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " ") switch
    {
        "holding" or "holding register" or "holding registers" or "hr" or "4x" or "fc3" or "output register" or "output registers" => DataTable.HoldingRegisters,
        "input" or "input register" or "input registers" or "ir" or "3x" or "fc4" => DataTable.InputRegisters,
        "coils" or "coil" or "co" or "0x" or "fc1" or "output" or "outputs" or "digital output" => DataTable.Coils,
        "discrete" or "discrete input" or "discrete inputs" or "di" or "1x" or "fc2" or "input status" or "digital input" => DataTable.DiscreteInputs,
        var t => throw new FormatException($"'{t}' is not a table (holding, input, coils or discrete)."),
    };

    internal static ValueFormat ParseType(string text)
    {
        var t = text.Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
        t = t switch
        {
            "uint16" or "uint" or "word" or "unsigned" or "ushort" or "u" => "u16",
            "int16" or "int" or "short" or "signed" or "integer" => "s16",
            "uint32" or "dword" or "udint" or "ulong32" => "u32",
            "int32" or "dint" or "long" => "s32",
            "float" or "float32" or "real" or "single" or "ieee754" => "f32",
            "double" or "float64" or "lreal" => "f64",
            "uint64" or "ulint" or "qword" => "u64",
            "int64" or "lint" => "s64",
            "string" or "text" or "char" or "chars" => "ascii",
            "bool" or "bit" or "boolean" => "u16",
            _ => t,
        };
        if (ValueFormats.Names.Contains(t)) return ValueFormats.Parse(t);
        throw new FormatException($"'{text}' is not a type ({string.Join(", ", ValueFormats.Names)}).");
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
        var access = text.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "") switch
        {
            "rw" or "r/w" or "readwrite" or "read/write" or "wr" => PointAccess.ReadWrite,
            "r" or "ro" or "read" or "readonly" => PointAccess.ReadOnly,
            "w" or "wo" or "write" or "writeonly" => PointAccess.WriteOnly,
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
        var first = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')) ?? "";
        var counts = new[] { (',', first.Count(c => c == ',')), (';', first.Count(c => c == ';')), ('\t', first.Count(c => c == '\t')) };
        return counts.MaxBy(c => c.Item2).Item1;
    }

    /// <summary>RFC 4180 rows: quoted fields may hold separators, quotes ("") and line breaks.</summary>
    private static IEnumerable<(int Line, List<string> Cells)> ReadRows(string text, char separator)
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
                yield return (rowLine, cells);
                cells = [];
                line++;
                rowLine = line;
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || cells.Count > 0)
        {
            cells.Add(cell.ToString());
            yield return (rowLine, cells);
        }
    }
}
