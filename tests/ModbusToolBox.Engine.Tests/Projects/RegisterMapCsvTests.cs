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
        Assert.StartsWith("Line 1: the first row must name the columns", RegisterMapCsv.Parse("a,b\n1,2\n").Errors.Single());
    }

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
