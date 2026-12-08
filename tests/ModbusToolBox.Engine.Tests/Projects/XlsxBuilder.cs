using System.IO;
using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>
/// Writes minimal Excel workbooks the way Excel lays them out (shared strings, relationships, merged cells), so
/// the register map import can be tested without Excel. Cells: string → shared string, <see cref="Inline"/> →
/// inline string, <see cref="Rich"/> → shared rich text with a phonetic run, <see cref="Stored"/> → a number as
/// stored, bool → boolean, other numbers → numbers, null → no cell. A null row leaves a gap.
/// </summary>
internal sealed class XlsxBuilder
{
    public sealed record Inline(string Text);
    public sealed record Rich(params string[] Runs);
    public sealed record Stored(string Value);

    private sealed record SheetData(string Name, object?[]?[] Rows, string[] Merges, bool Hidden);

    private readonly List<SheetData> _sheets = [];

    /// <summary>Where sheet parts go, relative to xl/ ({0} = sheet number); Excel uses worksheets/sheet{0}.xml.</summary>
    public string SheetPath { get; init; } = "worksheets/sheet{0}.xml";

    /// <summary>Extra parts to add, such as an oversized one.</summary>
    public Dictionary<string, Action<Stream>> Parts { get; } = [];

    public XlsxBuilder Sheet(string name, object?[]?[] rows, string[]? merges = null, bool hidden = false)
    {
        _sheets.Add(new(name, rows, merges ?? [], hidden));
        return this;
    }

    public void Save(string path)
    {
        var strings = new List<string>();
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Put(zip, "[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/></Types>""");
        Put(zip, "_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");

        var book = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
        var rels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (var i = 0; i < _sheets.Count; i++)
        {
            var s = _sheets[i];
            book.Append($"""<sheet name="{X(s.Name)}" sheetId="{i + 1}"{(s.Hidden ? " state=\"hidden\"" : "")} r:id="rId{i + 1}"/>""");
            rels.Append($"""<Relationship Id="rId{i + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="{string.Format(SheetPath, i + 1)}"/>""");
            Put(zip, "xl/" + string.Format(SheetPath, i + 1), SheetXml(s, strings));
        }
        book.Append("</sheets></workbook>");
        rels.Append($"""<Relationship Id="rId{_sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="sharedStrings.xml"/></Relationships>""");
        Put(zip, "xl/workbook.xml", book.ToString());
        Put(zip, "xl/_rels/workbook.xml.rels", rels.ToString());

        var sst = new StringBuilder($"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="{strings.Count}" uniqueCount="{strings.Count}">""");
        foreach (var s in strings) sst.Append(s);
        sst.Append("</sst>");
        if (!Parts.ContainsKey("xl/sharedStrings.xml")) Put(zip, "xl/sharedStrings.xml", sst.ToString());
        foreach (var (name, write) in Parts)
        {
            using var stream = zip.CreateEntry(name).Open();
            write(stream);
        }
    }

    private static string SheetXml(SheetData sheet, List<string> strings)
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheetData>""");
        for (var r = 0; r < sheet.Rows.Length; r++)
        {
            if (sheet.Rows[r] is not { } row) continue;
            sb.Append($"""<row r="{r + 1}">""");
            for (var c = 0; c < row.Length; c++)
            {
                var at = $"{Letter(c)}{r + 1}";
                switch (row[c])
                {
                    case null: break;
                    case string s:
                        strings.Add($"<si><t xml:space=\"preserve\">{X(s)}</t></si>");
                        sb.Append($"""<c r="{at}" t="s"><v>{strings.Count - 1}</v></c>""");
                        break;
                    case Rich rich:
                        strings.Add("<si>" + string.Concat(rich.Runs.Select(t => $"<r><rPr><b/></rPr><t xml:space=\"preserve\">{X(t)}</t></r>")) + "<rPh sb=\"0\" eb=\"1\"><t>ルビ</t></rPh></si>");
                        sb.Append($"""<c r="{at}" t="s"><v>{strings.Count - 1}</v></c>""");
                        break;
                    case Inline inline: sb.Append($"""<c r="{at}" t="inlineStr"><is><t>{X(inline.Text)}</t></is></c>"""); break;
                    case Stored stored: sb.Append($"""<c r="{at}" s="1"><v>{stored.Value}</v></c>"""); break;
                    case bool b: sb.Append($"""<c r="{at}" t="b"><v>{(b ? 1 : 0)}</v></c>"""); break;
                    case IFormattable n: sb.Append($"""<c r="{at}"><v>{n.ToString(null, CultureInfo.InvariantCulture)}</v></c>"""); break;
                }
            }
            // A styled empty cell far to the right, as Excel leaves behind: no value, so no column.
            sb.Append($"""<c r="Z{r + 1}" s="2"/></row>""");
        }
        sb.Append("</sheetData>");
        if (sheet.Merges.Length > 0)
            sb.Append($"""<mergeCells count="{sheet.Merges.Length}">""" + string.Concat(sheet.Merges.Select(m => $"""<mergeCell ref="{m}"/>""")) + "</mergeCells>");
        return sb.Append("</worksheet>").ToString();
    }

    private static string Letter(int index)
    {
        var s = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }

    private static string X(string s) => SecurityElement.Escape(s);

    private static void Put(ZipArchive zip, string name, string content)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
