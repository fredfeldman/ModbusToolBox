using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>Register maps as CSV ⇄ profile points (PLAN.md §3.10).</summary>
public sealed class RegisterMapCsvTests
{
    public static TheoryData<string> LibraryIds() => [.. ProfileLibrary.List().Where(l => l.BuiltIn).Select(l => l.Id)];

    [Theory]
    [MemberData(nameof(LibraryIds))]
    public void Every_library_profile_survives_export_and_import(string id)
    {
        var profile = ProfileLibrary.Get(id);
        foreach (var separator in new[] { ',', ';' })
        {
            var w = new StringWriter();
            RegisterMapCsv.Write(w, profile.Points, separator);
            var result = RegisterMapCsv.Parse(w.ToString());
            Assert.True(result.Success, string.Join("\n", result.Errors));
            Assert.Equal(profile.Points.Count, result.Points.Count);
            foreach (var (a, b) in profile.Points.Zip(result.Points))
            {
                Assert.Equal((a.Name, a.Table, a.Address, a.Type, a.Unit, a.Access, a.Description), (b.Name, b.Table, b.Address, b.Type, b.Unit, b.Access, b.Description));
                Assert.Equal(a.Scale, b.Scale, 12);
                Assert.Equal(a.Offset, b.Offset, 12);
                Assert.Equal(a.Width, b.Width);
                if (a.Width >= 2 && a.Type != ValueFormat.Ascii) Assert.Equal(a.Order, b.Order);
                Assert.Equal(a.Enum ?? [], b.Enum ?? []);
            }
        }
    }

    [Fact]
    public void Reads_a_manual_style_sheet_with_aliases_semicolons_decimal_commas_and_quotes()
    {
        var csv = "﻿Tag;Register Type;Addr;Data Type;Word Order;Multiplier;UOM;R/W;Comment;Values;Colour\r\n" +
                  "# exported from a spreadsheet\r\n" +
                  "Speed;HR;1;uint16;;0,1;Hz;rw;\"Setpoint; 0–60 Hz\";;red\r\n" +
                  "Power;input;0x10;float;word swap;;kW;r;;;\r\n" +
                  "Mode;holding;0002h;int;;;;;;0=Off|1=On;\r\n" +
                  ";;;;;;;;;;\r\n" +
                  "Name;holding;20;string;;;;;\"Line one\r\nline two\";;\r\n";
        var result = RegisterMapCsv.Parse(csv);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Contains("Column 'Colour' is not used.", result.Warnings);
        Assert.Equal(["Speed", "Power", "Mode", "Name"], result.Points.Select(p => p.Name));

        var speed = result.Points[0];
        Assert.Equal((DataTable.HoldingRegisters, (ushort)1, 0.1, "Hz"), (speed.Table, speed.Address, speed.Scale, speed.Unit));
        Assert.Equal("Setpoint; 0–60 Hz", speed.Description);
        var power = result.Points[1];
        Assert.Equal((DataTable.InputRegisters, (ushort)16, ValueFormat.F32, "cdab", PointAccess.ReadOnly), (power.Table, power.Address, power.Type, power.Order, power.Access));
        var mode = result.Points[2];
        Assert.Equal((ValueFormat.S16, (ushort)2), (mode.Type, mode.Address));
        Assert.Equal(new Dictionary<string, string> { ["0"] = "Off", ["1"] = "On" }, mode.Enum);
        Assert.Equal("Line one\r\nline two", result.Points[3].Description);
        Assert.Equal(1, result.Points[3].Size);
    }

    [Fact]
    public void Modicon_references_and_one_based_numbers()
    {
        var modicon = RegisterMapCsv.Parse("name,address\nflow,40001\ntemp,300010\nrun,00005\nlimit,10003\n");
        Assert.True(modicon.Success, string.Join("\n", modicon.Errors));
        Assert.Equal(
            [(DataTable.HoldingRegisters, 0), (DataTable.InputRegisters, 9), (DataTable.Coils, 4), (DataTable.DiscreteInputs, 2)],
            modicon.Points.Select(p => (p.Table, (int)p.Address)));
        Assert.Equal(PointAccess.ReadOnly, modicon.Points[1].Access);

        // A table column means the address is the address: SunSpec maps sit at 40000+.
        var sunspec = RegisterMapCsv.Parse("name,table,address\nSID,holding,40000\n");
        Assert.Equal(40000, sunspec.Points[0].Address);

        var oneBased = RegisterMapCsv.Parse("name,table,address\na,holding,1\nb,coils,10\n", new CsvImportOptions { OneBased = true });
        Assert.Equal([0, 9], oneBased.Points.Select(p => (int)p.Address));
        Assert.False(RegisterMapCsv.Parse("name,address\na,0\n", new CsvImportOptions { OneBased = true }).Success);

        var coils = RegisterMapCsv.Parse("name,address\nx,3\n", new CsvImportOptions { DefaultTable = DataTable.Coils });
        Assert.Equal(DataTable.Coils, coils.Points[0].Table);
    }

    [Fact]
    public void Bad_rows_are_reported_by_line_and_the_rest_still_read()
    {
        var csv = "name,table,address,type,access,scale\n" +
                  "ok,holding,0,u16,rw,\n" +
                  "badtype,holding,1,quad,,\n" +
                  "ro-input,input,2,,rw,\n" +
                  ",holding,3,,,\n" +
                  "ok,holding,4,,,\n" +
                  "zero,holding,5,,,0\n" +
                  "far,holding,65535,u32,,\n" +
                  "overlap,holding,0,,,\n";
        var result = RegisterMapCsv.Parse(csv);
        Assert.False(result.Success);
        Assert.Equal(["ok", "overlap"], result.Points.Select(p => p.Name));
        Assert.Collection(result.Errors,
            e => Assert.StartsWith("Line 3 (badtype): 'quad' is not a type", e),
            e => Assert.StartsWith("Line 4 (ro-input): input registers are read-only", e),
            e => Assert.Equal("Line 5: no name.", e),
            e => Assert.Equal("Line 6 (ok): the name is used twice.", e),
            e => Assert.Equal("Line 7 (zero): scale can't be 0.", e),
            e => Assert.StartsWith("Line 8 (far): 2 register(s) from 65535", e));
        Assert.Contains(result.Warnings, w => w.StartsWith("Line 9 (overlap): overlaps", StringComparison.Ordinal));

        Assert.False(RegisterMapCsv.Parse("").Success);
        Assert.StartsWith("Line 1: no header row with a name and an address column", RegisterMapCsv.Parse("a,b\n1,2\n").Errors.Single());
    }

    private const string VendorSheet =
        "ACME PM-300 Power Meter - Modbus Register Map;;;;;;\n" +
        "Firmware 2.1;;;;;;\n" +
        "Reg. No;Parameter Name;Function Code;Data Format;Resolution;R/O or R/W;Remarks\n" +
        "Measurements;;;;;;\n" +
        "30001-30002;Voltage L1-N;04;Float 32-bit (2 registers);1 V;R/O;\n" +
        "30003;Reserved;04;;;;\n" +
        "30004;Frequency;FC4;UINT16;0.01 Hz;R/O;\n" +
        "30005..30008;Serial number;4;String;;R/O;\n" +
        "Settings;;;;;;\n" +
        "40001;CT ratio;03/06/16;Unsigned 16;x1;R/W;Primary current\n" +
        "40002;Demand period;Holding Register (4x);UINT16;/60;R/W;\n" +
        "40003;t;3;int16;1/10;rw;\n";

    [Fact]
    public void Reads_a_vendor_sheet_with_title_rows_headings_ranges_and_function_codes()
    {
        var result = RegisterMapCsv.Parse(VendorSheet, new CsvImportOptions { Modicon = true });
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(["Voltage_L1_N", "Frequency", "Serial_number", "CT_ratio", "Demand_period", "t_"], result.Points.Select(p => p.Name));
        Assert.Contains("The header is on line 3; 2 row(s) above it skipped.", result.Warnings);
        Assert.Contains(result.Warnings, w => w.StartsWith("2 row(s) without an address skipped (headings or notes?): lines 4, 9", StringComparison.Ordinal));
        Assert.Contains("1 reserved/spare row(s) skipped: line 6.", result.Warnings);
        Assert.Contains(result.Warnings, w => w.StartsWith("5 name(s) changed", StringComparison.Ordinal) && w.Contains("'Voltage L1-N' → 'Voltage_L1_N'"));

        var v = result.Points[0];
        Assert.Equal((DataTable.InputRegisters, (ushort)0, ValueFormat.F32, 1.0, "V", PointAccess.ReadOnly, "Voltage L1-N"), (v.Table, v.Address, v.Type, v.Scale, v.Unit, v.Access, v.Description));
        var f = result.Points[1];
        Assert.Equal((DataTable.InputRegisters, (ushort)3, 0.01, "Hz"), (f.Table, f.Address, f.Scale, f.Unit));
        var serial = result.Points[2];
        Assert.Equal((ValueFormat.Ascii, 4), (serial.Type, serial.Size));
        var ct = result.Points[3];
        Assert.Equal((DataTable.HoldingRegisters, (ushort)0, PointAccess.ReadWrite, "CT ratio: Primary current"), (ct.Table, ct.Address, ct.Access, ct.Description));
        Assert.Equal(1.0 / 60, result.Points[4].Scale, 12);
        Assert.Equal(0.1, result.Points[5].Scale, 12);
        Assert.Empty(ProfileValidator.Validate(RegisterMapCsv.ToProfile(result.Points, "PM-300")));

        // Without --modicon a table column means plain addresses, and the import says the sheet looks like references.
        var plain = RegisterMapCsv.Parse(VendorSheet);
        Assert.Equal(30001, plain.Points[0].Address);
        Assert.Contains(plain.Warnings, w => w.StartsWith("Every address looks like a Modicon reference", StringComparison.Ordinal));
        // A reference must match its row's table.
        var mismatch = RegisterMapCsv.Parse("name,table,address\na,holding,30001\n", new CsvImportOptions { Modicon = true });
        Assert.Equal("Line 2 (a): 30001 is a Modicon reference to the input table, but the row's table is holding.", mismatch.Errors.Single());
    }

    [Fact]
    public void Columns_can_be_chosen_by_header_letter_or_number_and_left_out()
    {
        const string csv = "Item,Signal text,Where,Kind,Notes\n1,Pump speed,12,uint16,rpm setpoint\n2,Pump run,13,uint16,\n";
        Assert.False(RegisterMapCsv.Parse(csv).Success);

        var options = new CsvImportOptions { Columns = new Dictionary<string, string> { ["name"] = "Signal text", ["address"] = "c", ["type"] = "#4", ["description"] = "E" } };
        var result = RegisterMapCsv.Parse(csv, options);
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(["Pump_speed", "Pump_run"], result.Points.Select(p => p.Name));
        Assert.Equal([12, 13], result.Points.Select(p => (int)p.Address));
        Assert.Equal("Pump speed: rpm setpoint", result.Points[0].Description);
        Assert.Contains("Column 'Item' is not used.", result.Warnings);

        // An empty choice drops a field the header names.
        var noUnit = RegisterMapCsv.Parse("name,address,unit\na,1,V\n", new CsvImportOptions { Columns = new Dictionary<string, string> { ["unit"] = "" } });
        Assert.Null(noUnit.Points.Single().Unit);

        Assert.StartsWith("There's no column 'Nope' for name", RegisterMapCsv.Parse(csv, new CsvImportOptions { Columns = new Dictionary<string, string> { ["name"] = "Nope", ["address"] = "C" } }).Errors.Single());
        Assert.StartsWith("'colour' isn't a field", RegisterMapCsv.Parse(csv, new CsvImportOptions { Columns = new Dictionary<string, string> { ["colour"] = "A" } }).Errors.Single());
        Assert.StartsWith("Line 2: the header needs a name and an address column", RegisterMapCsv.Parse("name,address\na,1\n", new CsvImportOptions { HeaderLine = 2 }).Errors.Single());

        var layout = RegisterMapCsv.Inspect(csv, options)!;
        Assert.Equal(1, layout.HeaderLine);
        Assert.Equal([null, "name", "address", "type", "description"], layout.Fields);
        Assert.Equal(["1", "Pump speed", "12", "uint16", "rpm setpoint"], layout.Samples);
        Assert.Null(layout.Error);
        Assert.NotNull(RegisterMapCsv.Inspect(csv)!.Error);

        // Columns chosen by letter fit any row, so a title line above the header isn't taken for it.
        var titled = RegisterMapCsv.Parse("Pump skid\n" + csv, new CsvImportOptions { Columns = new Dictionary<string, string> { ["name"] = "B", ["address"] = "C" } });
        Assert.True(titled.Success, string.Join("\n", titled.Errors));
        Assert.Equal(["Pump_speed", "Pump_run"], titled.Points.Select(p => p.Name));
        Assert.Contains("The header is on line 2; 1 row(s) above it skipped.", titled.Warnings);
    }

    [Fact]
    public void A_hash_column_header_is_not_a_comment_but_a_hash_line_is()
    {
        var result = RegisterMapCsv.Parse("# exported 2026-12-07\n#,Name,Address\n1,Speed,10\n# end, of map\n#2,Torque,11\n");
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(["Speed", "Torque"], result.Points.Select(p => p.Name));
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("The header is on line"));
        // A '#' line with other cells is a row like any other: here one without an address.
        Assert.Contains(result.Warnings, w => w.StartsWith("1 row(s) without an address skipped") && w.EndsWith("line 4."));
    }

    [Theory]
    [InlineData("Address (hex)", "1A", 26)]
    [InlineData("Hex Address", "0x1A", 26)]
    [InlineData("Address (dec)", "26", 26)]
    [InlineData("Modbus Address", "0x10 - 0x11", 16)]
    public void Address_headers_and_ranges(string header, string address, int expected)
    {
        var result = RegisterMapCsv.Parse($"name;{header};type\na;{address};u32\n");
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.Equal(expected, result.Points.Single().Address);
    }

    [Theory]
    [InlineData("0.1", 0.1, null)]
    [InlineData("x10", 10.0, null)]
    [InlineData("×0.5", 0.5, null)]
    [InlineData("/100", 0.01, null)]
    [InlineData("÷4", 0.25, null)]
    [InlineData("1/1000", 0.001, null)]
    [InlineData("10^-2", 0.01, null)]
    [InlineData("0.1 kWh", 0.1, "kWh")]
    [InlineData("0,01°C", 0.01, "°C")]
    public void Scales_as_manuals_write_them(string text, double scale, string? unit)
    {
        var (s, u) = RegisterMapCsv.ParseScale(text);
        Assert.Equal(scale, s, 12);
        Assert.Equal(unit, u);
    }

    [Theory]
    [InlineData("FC03", DataTable.HoldingRegisters)]
    [InlineData("0x04", DataTable.InputRegisters)]
    [InlineData("1/5/15", DataTable.Coils)]
    [InlineData("02", DataTable.DiscreteInputs)]
    [InlineData("Input Register (3x)", DataTable.InputRegisters)]
    [InlineData("(4x)", DataTable.HoldingRegisters)]
    [InlineData("Analog Output", DataTable.HoldingRegisters)]
    [InlineData("DO", DataTable.Coils)]
    public void Tables_by_function_code_and_vendor_words(string text, DataTable expected) =>
        Assert.Equal(expected, RegisterMapCsv.ParseTable(text));

    [Theory]
    [InlineData("Voltage L1-N", "Voltage_L1_N")]
    [InlineData("  Temp (°C) ", "Temp_C")]
    [InlineData("3-phase power", "_3_phase_power")]
    [InlineData("value", "value_")]
    [InlineData("Ström.L1", "Ström.L1")]
    public void Names_become_formula_names(string text, string expected) =>
        Assert.Equal(expected, RegisterMapCsv.FormulaName(text));

    [Theory]
    [InlineData("Float 32-bit (2 registers)", ValueFormat.F32)]
    [InlineData("Signed 32", ValueFormat.S32)]
    [InlineData("UINT32_T", ValueFormat.U32)]
    [InlineData("bitfield16", ValueFormat.U16)]
    [InlineData("sunssf", ValueFormat.S16)]
    [InlineData("64-bit float", ValueFormat.F64)]
    public void Vendor_type_names(string text, ValueFormat expected) => Assert.Equal(expected, RegisterMapCsv.ParseType(text));

    [Fact]
    public void A_size_that_isnt_a_readable_register_count_is_a_row_error()
    {
        var result = RegisterMapCsv.Parse("name,address,type,size\nhuge,0,ascii,99999999999\nlong,10,ascii,126\nzero,20,ascii,0\nfine,30,ascii,125\n");
        Assert.Equal(["fine"], result.Points.Select(p => p.Name));
        Assert.Collection(result.Errors,
            e => Assert.Equal("Line 2 (huge): size '99999999999' must be 1–125 registers.", e),
            e => Assert.Equal("Line 3 (long): size '126' must be 1–125 registers.", e),
            e => Assert.Equal("Line 4 (zero): size '0' must be 1–125 registers.", e));

        // A hand-written profile with too long a text point is refused too.
        var profile = RegisterMapCsv.ToProfile([result.Points[0] with { Size = 200 }], "p");
        Assert.Contains(ProfileValidator.Validate(profile), e => e.Contains("more than one read can return", StringComparison.Ordinal));
    }

    [Fact]
    public void Imported_points_make_a_draft_profile_that_validates()
    {
        var result = RegisterMapCsv.Parse("name,address,type,unit\nVoltage,0,f32,V\nCurrent,2,f32,A\n");
        var profile = RegisterMapCsv.ToProfile(result.Points, "Meter");
        Assert.True(profile.Draft);
        Assert.Empty(ProfileValidator.Validate(profile));
        var tags = Tags.TagMap.FromProfile(profile);
        Assert.Equal((0, 4), ((int)tags.Blocks.Single().Start, (int)tags.Blocks.Single().Count));
    }
}
