using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol.Data;
using static ModbusToolBox.Engine.Tests.Projects.XlsxBuilder;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>Register maps read straight from Excel workbooks (PLAN.md §3.10).</summary>
public sealed class RegisterMapXlsxTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mbtb-xlsx-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Book(XlsxBuilder builder, string name = "map.xlsx")
    {
        var path = Path.Combine(_dir, name);
        builder.Save(path);
        return path;
    }

    [Fact]
    public void Reads_a_vendor_workbook_with_a_title_shared_inline_and_rich_strings_and_stored_numbers()
    {
        var path = Book(new XlsxBuilder().Sheet("Registers",
        [
            ["ACME PM100 Modbus map"],
            null,
            ["Address", "Parameter Name", "Data Type", new Rich("Scale", " Factor"), "Units", "R/W", "Logged"],
            ["Measurements"],
            [0, "Voltage L1-N", "float32", new Stored("0.10000000000000001"), "V", "R", true],
            [2, new Inline("Current L1"), "uint16", 0.01, "A", "R", false],
            [3, "Reserved"],
            [4, "Setpoint", "int16", 1, "%", "R/W", null],
        ], merges: ["A1:G1", "A4:G4"]));

        var result = RegisterMapCsv.Load(path);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(["Voltage_L1_N", "Current_L1", "Setpoint"], result.Points.Select(p => p.Name));
        var v = result.Points[0];
        Assert.Equal((DataTable.HoldingRegisters, (ushort)0, ValueFormat.F32, 0.1, "V", PointAccess.ReadOnly), (v.Table, v.Address, v.Type, v.Scale, v.Unit, v.Access));
        Assert.Equal("Voltage L1-N", v.Description);
        Assert.Equal(0.01, result.Points[1].Scale);
        Assert.Equal(PointAccess.ReadWrite, result.Points[2].Access);
        Assert.Contains("The header is on line 3; 1 row(s) above it skipped.", result.Warnings);
        Assert.Contains("Column 'Logged' is not used.", result.Warnings);
        Assert.Contains(result.Warnings, w => w.StartsWith("1 row(s) without an address skipped") && w.EndsWith("line 4."));
        Assert.Contains(result.Warnings, w => w.StartsWith("1 reserved/spare row(s) skipped: line 7"));
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("Read sheet"));

        // Inspect shows the row numbers and sample values as the sheet holds them; the styled empty column Z isn't one.
        var layout = RegisterMapCsv.InspectFile(path)!;
        Assert.Null(layout.Error);
        Assert.Equal(3, layout.HeaderLine);
        Assert.Equal(["Address", "Parameter Name", "Data Type", "Scale Factor", "Units", "R/W", "Logged"], layout.Headers);
        Assert.Equal(["address", "name", "type", "scale", "unit", "access", null], layout.Fields);
        Assert.Equal(["0", "Voltage L1-N", "float32", "0.1", "V", "R", "TRUE"], layout.Samples);
    }

    [Fact]
    public void A_cell_merged_down_rows_fills_them_and_a_merged_name_is_one_point()
    {
        var path = Book(new XlsxBuilder().Sheet("Map",
        [
            ["Table", "Name", "Address", "Type"],
            ["Input registers", "Energy", 0, "float32"],
            [null, null, 1, null],
            [null, "Frequency", 2, "uint16"],
            [null, "Power", 3, "int16"],
            ["Holding registers", "Mode", 0, "uint16"],
        ], merges: ["A2:A5", "B2:B3"]));

        var result = RegisterMapCsv.Load(path);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(
            [("Energy", DataTable.InputRegisters, 0, ValueFormat.F32), ("Frequency", DataTable.InputRegisters, 2, ValueFormat.U16),
             ("Power", DataTable.InputRegisters, 3, ValueFormat.S16), ("Mode", DataTable.HoldingRegisters, 0, ValueFormat.U16)],
            result.Points.Select(p => (p.Name, p.Table, (int)p.Address, p.Type)));
        Assert.Contains("1 row(s) under a merged name cell skipped; the point named above covers them: line 3.", result.Warnings);
    }

    [Fact]
    public void Picks_the_first_sheet_with_a_header_or_the_one_chosen_by_name_or_number()
    {
        object?[]?[] registers = [["Name", "Address"], ["Speed", 1]];
        var path = Book(new XlsxBuilder()
            .Sheet("Cover", [["PM100 manual"], ["Rev", 2]])
            .Sheet("Secret", [["Name", "Address"], ["Hidden", 9]], hidden: true)
            .Sheet("Registers", registers));

        var result = RegisterMapCsv.Load(path);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal("Speed", Assert.Single(result.Points).Name);
        Assert.Contains("Read sheet 'Registers' of 2 ('Cover', 'Registers'); choose another sheet to read a different one.", result.Warnings);

        var map = RegisterMapCsv.ReadFile(path);
        Assert.Equal("Registers", map.Name);
        Assert.Equal(["Cover", "Registers"], map.Sheets);

        result = RegisterMapCsv.Load(path, new CsvImportOptions { Sheet = " registers " });
        Assert.True(result.Success);
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("Read sheet"));

        result = RegisterMapCsv.Load(path, new CsvImportOptions { Sheet = "1" });
        Assert.Contains(result.Errors, e => e.Contains("no header row with a name and an address column"));

        // A hidden sheet isn't offered but can be named.
        Assert.Equal("Hidden", Assert.Single(RegisterMapCsv.Load(path, new CsvImportOptions { Sheet = "Secret" }).Points).Name);

        Assert.Equal(["There's no sheet 'Prices'; the workbook has 'Cover', 'Registers'."], RegisterMapCsv.Load(path, new CsvImportOptions { Sheet = "Prices" }).Errors);
        Assert.Equal(["There's no sheet '3'; the workbook has 'Cover', 'Registers'."], RegisterMapCsv.Load(path, new CsvImportOptions { Sheet = "3" }).Errors);
    }

    [Fact]
    public void Files_are_told_apart_by_content_and_bad_ones_say_why()
    {
        // A workbook saved with a .csv name is still a workbook.
        var named = Book(new XlsxBuilder().Sheet("S", [["Name", "Address"], ["A", 1]]), "really-a-workbook.csv");
        Assert.Equal("A", Assert.Single(RegisterMapCsv.Load(named).Points).Name);

        var xls = Path.Combine(_dir, "old.xls");
        File.WriteAllBytes(xls, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]);
        Assert.Equal(["old.xls is an old Excel 97–2003 file (.xls) or a password-protected workbook; save it as .xlsx without a password, or as CSV."], RegisterMapCsv.Load(xls).Errors);

        var broken = Path.Combine(_dir, "broken.xlsx");
        File.WriteAllBytes(broken, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5]);
        Assert.StartsWith("broken.xlsx can't be read as an Excel workbook", Assert.Single(RegisterMapCsv.Load(broken).Errors));
        Assert.Throws<FormatException>(() => RegisterMapCsv.InspectFile(broken));

        var zip = Path.Combine(_dir, "other.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create)) archive.CreateEntry("readme.txt");
        Assert.Equal(["The workbook part is missing; is this an Excel .xlsx file?"], RegisterMapCsv.Load(zip).Errors);

        var csv = Path.Combine(_dir, "plain.csv");
        File.WriteAllText(csv, "name,address\nA,1\n");
        Assert.Equal(["plain.csv is a CSV file, so it has no sheets to choose from."], RegisterMapCsv.Load(csv, new CsvImportOptions { Sheet = "1" }).Errors);
    }

    [Fact]
    public void Reads_a_workbook_or_csv_that_Excel_has_open()
    {
        var path = Book(new XlsxBuilder().Sheet("S", [["Name", "Address"], ["A", 1]]));
        var csv = Path.Combine(_dir, "open.csv");
        File.WriteAllText(csv, "name,address\nB,2\n");
        // Excel holds files open for writing and lets others read.
        using var book = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var text = new FileStream(csv, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Assert.Equal("A", Assert.Single(RegisterMapCsv.Load(path).Points).Name);
        Assert.Equal("B", Assert.Single(RegisterMapCsv.Load(csv).Points).Name);
    }

    [Fact]
    public void Columns_chosen_by_letter_still_find_the_header_and_its_sheet()
    {
        var path = Book(new XlsxBuilder()
            .Sheet("Cover", [["PM100 manual"]])
            .Sheet("Registers", [["Pump skid"], ["No", "Signal text", "Where"], [1, "Pump speed", 10]]));
        var result = RegisterMapCsv.Load(path, new CsvImportOptions { Columns = new Dictionary<string, string> { ["name"] = "B", ["address"] = "#3" } });
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal([("Pump_speed", 10)], result.Points.Select(p => (p.Name, (int)p.Address)));
        Assert.Contains(result.Warnings, w => w.StartsWith("Read sheet 'Registers'"));
        Assert.Contains("The header is on line 2; 1 row(s) above it skipped.", result.Warnings);
    }

    [Fact]
    public void A_hash_column_and_cells_showing_errors_are_values_not_comments()
    {
        var path = Book(new XlsxBuilder().Sheet("S",
        [
            ["#", "Name", "Address"],
            [1, "Speed", 10],
            ["#REF!", "Torque", 11],
            ["# note", null, null],
        ]));
        var result = RegisterMapCsv.Load(path);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(["Speed", "Torque"], result.Points.Select(p => p.Name));
        Assert.Contains("Column '#' is not used.", result.Warnings);
        Assert.Contains(result.Warnings, w => w.StartsWith("1 row(s) without an address skipped") && w.EndsWith("line 4."));
    }

    [Fact]
    public void Excel_escapes_in_strings_are_decoded()
    {
        var path = Book(new XlsxBuilder().Sheet("S",
        [
            ["Parameter_x000D_\nName", "Register_x000D_\nAddress", new Inline("Description")],
            ["Speed_x000D_", 10, new Inline("keeps _x005F_x000D_ as written")],
        ]));
        var result = RegisterMapCsv.Load(path);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        var point = Assert.Single(result.Points);
        Assert.Equal(("Speed", 10, "keeps _x000D_ as written"), (point.Name, (int)point.Address, point.Description));
        Assert.Equal("a\rb_c", XlsxWorkbook.Unescape("a_x000D_b_x005F_c"));
    }

    [Fact]
    public void A_part_too_large_to_be_a_register_map_is_refused()
    {
        var builder = new XlsxBuilder().Sheet("S", [["Name", "Address"], ["A", 1]]);
        builder.Parts["xl/sharedStrings.xml"] = s =>
        {
            var w = new StreamWriter(s);
            w.Write("<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            var chunk = string.Concat(Enumerable.Repeat("<si><t>a</t></si>", 4096));
            for (long n = 0; n < 65L * 1024 * 1024; n += chunk.Length) w.Write(chunk);
            w.Write("</sst>");
            w.Flush();
        };
        var error = Assert.Single(RegisterMapCsv.Load(Book(builder)).Errors);
        Assert.Equal("Part xl/sharedStrings.xml of the workbook is larger than 64 MB; that is too large for a register map.", error);
    }

    [Fact]
    public void Sheets_are_found_by_their_relationship_wherever_the_part_is()
    {
        var path = Book(new XlsxBuilder { SheetPath = "sheet{0}.xml" }.Sheet("Map", [["Name", "Address"], ["A", 1]]));
        var map = RegisterMapCsv.ReadFile(path);
        Assert.Equal("Map", map.Name);
        Assert.Equal("A", Assert.Single(RegisterMapCsv.Parse(map).Points).Name);
    }
}
