using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ModbusToolBox.Project;

/// <summary>A row of a register map sheet: its line (CSV) or row number (workbook), its cells, and the columns filled from a merged cell above.</summary>
internal sealed record SheetRow(int Line, List<string> Cells, HashSet<int>? Merged = null);

/// <summary>
/// Reads the cell values of an Excel workbook (.xlsx, .xlsm) for the register map import (PLAN.md §3.10): the
/// file is a zip of XML parts, so no Excel or third-party library is needed. Values are what the cells hold,
/// not how they are displayed: shared and inline strings as text, numbers in invariant form (0.1, 40001),
/// booleans as TRUE/FALSE and formulas by their last calculated value. A cell merged over several rows gives
/// its value to each of them (a table name merged down a block of registers).
/// </summary>
internal sealed class XlsxWorkbook : IDisposable
{
    public sealed record Sheet(string Name, bool Hidden, string Part);

    private const long MaxPartBytes = 64L * 1024 * 1024;
    private const int MaxColumns = 16384;

    private readonly ZipArchive _zip;
    private readonly Dictionary<string, ZipArchiveEntry> _entries;
    private List<string>? _strings;
    private readonly string? _stringsPart;

    public IReadOnlyList<Sheet> Sheets { get; }

    private XlsxWorkbook(ZipArchive zip)
    {
        _zip = zip;
        _entries = new(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries) _entries.TryAdd(e.FullName.Replace('\\', '/'), e);

        var bookPart = Relationships("_rels/.rels", "").FirstOrDefault(r => r.Type.EndsWith("/officeDocument", StringComparison.Ordinal)).Target ?? "xl/workbook.xml";
        var bookRels = RelsPath(bookPart);
        var rels = Relationships(bookRels, Folder(bookPart));
        _stringsPart = rels.FirstOrDefault(r => r.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)).Target;

        var book = Load(bookPart) ?? throw new FormatException("The workbook part is missing; is this an Excel .xlsx file?");
        var byId = rels.Where(r => r.Id is not null).GroupBy(r => r.Id!).ToDictionary(g => g.Key, g => g.First());
        var sheets = new List<Sheet>();
        foreach (var s in book.Descendants().Where(e => e.Name.LocalName == "sheet"))
        {
            var id = s.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Contains("relationships", StringComparison.Ordinal))?.Value;
            if (id is null || !byId.TryGetValue(id, out var rel)) continue;
            // By the relationship's type, not the part's path: chart sheets and dialog sheets have no cells.
            if (!rel.Type.EndsWith("/worksheet", StringComparison.Ordinal)) continue;
            var part = rel.Target;
            var state = (string?)s.Attribute("state");
            sheets.Add(new Sheet((string?)s.Attribute("name") ?? $"Sheet{sheets.Count + 1}", state is "hidden" or "veryHidden", part));
        }
        Sheets = sheets;
    }

    /// <summary>Opens a workbook; a file that isn't one throws <see cref="FormatException"/>.</summary>
    public static XlsxWorkbook Open(string path)
    {
        // Excel keeps a workbook it has open locked for writing; reading alongside it still works.
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return new XlsxWorkbook(new ZipArchive(stream, ZipArchiveMode.Read));
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            stream.Dispose();
            throw new FormatException($"{Path.GetFileName(path)} can't be read as an Excel workbook: {ex.Message}");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose() => _zip.Dispose();

    /// <summary>The sheet's rows that hold a value, by row number, with merged cells filled down.</summary>
    public List<SheetRow> ReadSheet(Sheet sheet)
    {
        try
        {
            return Read(sheet);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new FormatException($"Sheet '{sheet.Name}' can't be read: {ex.Message}");
        }
    }

    private List<SheetRow> Read(Sheet sheet)
    {
        if (!_entries.ContainsKey(sheet.Part)) throw new FormatException($"Sheet '{sheet.Name}' is missing from the workbook.");
        var rows = new SortedDictionary<int, SheetRow>();
        var merges = new List<XElement>();
        var rowNumber = 0;
        // Row by row, so only the values are held, not the whole sheet's XML.
        foreach (var row in Stream(sheet.Part, "row", "mergeCell"))
        {
            if (row.Name.LocalName == "mergeCell")
            {
                merges.Add(row);
                continue;
            }
            rowNumber = int.TryParse((string?)row.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : rowNumber + 1;
            var cells = new List<string>();
            var column = -1;
            foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                column = CellColumn((string?)c.Attribute("r")) ?? column + 1;
                if (column >= MaxColumns) continue;
                var value = CellValue(c);
                if (value.Length == 0) continue;
                while (cells.Count <= column) cells.Add("");
                cells[column] = value;
            }
            if (cells.Count > 0) rows[rowNumber] = new SheetRow(rowNumber, cells);
        }

        // A cell merged down several rows (a table or group name beside a block of registers) belongs to each of them.
        foreach (var m in merges)
        {
            if ((string?)m.Attribute("ref") is not { } range || range.Split(':') is not [var from, var to]) continue;
            if (CellColumn(from) is not { } left || CellRow(from) is not { } top || CellRow(to) is not { } bottom || bottom <= top) continue;
            if (!rows.TryGetValue(top, out var first) || left >= first.Cells.Count || first.Cells[left].Length == 0) continue;
            var value = first.Cells[left];
            for (var r = top + 1; r <= bottom; r++)
            {
                if (!rows.TryGetValue(r, out var below)) continue;
                while (below.Cells.Count <= left) below.Cells.Add("");
                if (below.Cells[left].Length > 0) continue;
                below.Cells[left] = value;
                rows[r] = below with { Merged = [.. below.Merged ?? [], left] };
            }
        }
        return [.. rows.Values];
    }

    private string CellValue(XElement c)
    {
        var type = (string?)c.Attribute("t");
        var v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
        switch (type)
        {
            case "s":
                _strings ??= LoadStrings();
                return int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < _strings.Count ? _strings[i] : "";
            case "inlineStr":
                return c.Elements().FirstOrDefault(e => e.Name.LocalName == "is") is { } inline ? Text(inline) : v ?? "";
            case "b":
                return v switch { "1" => "TRUE", "0" => "FALSE", _ => v ?? "" };
            case "str":
                return Unescape(v ?? "");
            case "e" or "d":
                return v ?? "";
            default:
                if (v is null) return "";
                // Numbers as stored; 15 digits drop binary noise such as 0.30000000000000004.
                return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    ? d.ToString("G15", CultureInfo.InvariantCulture)
                    : v;
        }
    }

    private List<string> LoadStrings()
    {
        return [.. Stream(_stringsPart ?? "xl/sharedStrings.xml", "si").Select(Text)];
    }

    /// <summary>The text of a string item: its runs, without phonetic (ruby) runs.</summary>
    private static string Text(XElement item) =>
        Unescape(string.Concat(item.Descendants()
            .Where(e => e.Name.LocalName == "t" && !e.Ancestors().TakeWhile(a => a != item).Any(a => a.Name.LocalName == "rPh"))
            .Select(e => e.Value)));

    private static readonly Regex Escape = new("_x([0-9A-Fa-f]{4})_", RegexOptions.CultureInvariant);

    /// <summary>
    /// Characters XML can't hold as text, as Excel writes them: "_x000D_" for a carriage return (text pasted from
    /// a PDF) and "_x005F_" for a '_' that starts something looking like an escape.
    /// </summary>
    internal static string Unescape(string text) =>
        text.Contains("_x", StringComparison.Ordinal) ? Escape.Replace(text, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()) : text;

    /// <summary>0-based column of a cell reference such as "B3" or "AA10".</summary>
    internal static int? CellColumn(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var n = 0;
        var letters = 0;
        foreach (var ch in reference)
        {
            if (!char.IsAsciiLetter(ch)) break;
            n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
            if (++letters > 3) return null;
        }
        return letters == 0 ? null : n - 1;
    }

    private static int? CellRow(string reference)
    {
        var digits = reference.SkipWhile(char.IsAsciiLetter).ToArray();
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : null;
    }

    private List<(string? Id, string Type, string Target)> Relationships(string part, string folder)
    {
        var doc = Load(part);
        if (doc is null) return [];
        return [.. doc.Descendants().Where(e => e.Name.LocalName == "Relationship" && (string?)e.Attribute("TargetMode") != "External")
            .Select(e => ((string?)e.Attribute("Id"), (string?)e.Attribute("Type") ?? "", Resolve(folder, (string?)e.Attribute("Target") ?? "")))];
    }

    private static string Folder(string part) => part.LastIndexOf('/') is var i and >= 0 ? part[..(i + 1)] : "";

    private static string RelsPath(string part) => Folder(part) + "_rels/" + part[Folder(part).Length..] + ".rels";

    private static string Resolve(string folder, string target)
    {
        var path = target.StartsWith('/') ? target[1..] : folder + target;
        var parts = new List<string>();
        foreach (var p in path.Replace('\\', '/').Split('/'))
        {
            if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (p is not ("." or "")) parts.Add(p);
        }
        return string.Join('/', parts);
    }

    /// <summary>A small part (the workbook, relationships) as a whole document.</summary>
    private XDocument? Load(string part)
    {
        if (!_entries.TryGetValue(part, out var entry)) return null;
        using var reader = Reader(part, entry);
        return XDocument.Load(reader);
    }

    /// <summary>The part's elements with these names, one at a time, so a large part is never held whole.</summary>
    private IEnumerable<XElement> Stream(string part, params string[] names)
    {
        if (!_entries.TryGetValue(part, out var entry)) yield break;
        using var reader = Reader(part, entry);
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && names.Contains(reader.LocalName))
                yield return (XElement)XNode.ReadFrom(reader);
            else
                reader.Read();
        }
    }

    private static XmlReader Reader(string part, ZipArchiveEntry entry)
    {
        // The declared size can lie (a zip bomb), so the bytes are counted as they are inflated too.
        if (entry.Length > MaxPartBytes) throw TooLarge(part);
        var stream = new CappedStream(entry.Open(), MaxPartBytes, part);
        return XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true });
    }

    private static FormatException TooLarge(string part) =>
        new($"Part {part} of the workbook is larger than {MaxPartBytes / (1024 * 1024)} MB; that is too large for a register map.");

    /// <summary>Reads at most a set number of bytes, then fails.</summary>
    private sealed class CappedStream(Stream inner, long cap, string part) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            _read += n;
            return _read > cap ? throw TooLarge(part) : n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
