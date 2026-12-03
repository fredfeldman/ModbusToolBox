using System.Text.Json;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests.Emulation;

public class FormulaTests
{
    private sealed class Context : IFormulaContext
    {
        public Dictionary<string, double> Points { get; } = new(StringComparer.OrdinalIgnoreCase) { ["A"] = 4, ["B"] = 0.5 };
        public double Point(string name) => Points.TryGetValue(name, out var v) ? v : throw new KeyNotFoundException(name);
        public string State { get; set; } = "Running";
        public double Seconds { get; set; } = 10;
        public double StateSeconds { get; set; } = 3;
        public double Value { get; set; } = 7;
        public double Random() => 0.25;
    }

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("2 ^ 3 ^ 2", 512)]
    [InlineData("-2 ^ 2", -4)]
    [InlineData("10 % 4", 2)]
    [InlineData("A * B + t - ts", 9)]
    [InlineData("value", 7)]
    [InlineData("state == \"Running\" ? 1 : 2", 1)]
    [InlineData("state != \"Running\"", 0)]
    [InlineData("A > 3 && B < 1", 1)]
    [InlineData("!A || 0", 0)]
    [InlineData("min(A, 2, 9) + max(1, B)", 3)]
    [InlineData("clamp(A * 10, 0, 25)", 25)]
    [InlineData("abs(-3) + sqrt(16) + round(2.5) + floor(1.9) + ceil(1.1)", 13)]
    [InlineData("if(A == 4, 10, 20)", 10)]
    [InlineData("rand() * 4", 1)]
    [InlineData("round(sin(pi / 2) + cos(0))", 2)]
    [InlineData("pow(2, 10)", 1024)]
    [InlineData("1 < 2 ? 3 < 2 ? 10 : 20 : 30", 20)]
    [InlineData("1.5e3 / 3", 500)]
    public void Evaluates(string text, double expected) =>
        Assert.Equal(expected, Expression.Parse(text).Evaluate(new Context()), 9);

    [Theory]
    [InlineData("1 +")]
    [InlineData("(1")]
    [InlineData("foo(1)")]
    [InlineData("min()")]
    [InlineData("1 ? 2")]
    [InlineData("state == 3")]
    [InlineData("\"text\"")]
    [InlineData("2 $ 3")]
    public void Reports_syntax_errors(string text)
    {
        Assert.False(Expression.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Names_lists_the_points_a_formula_uses()
    {
        var e = Expression.Parse("A + b * t + max(C, ts) + value");
        Assert.Equal(["A", "b", "C"], e.Names.Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Formulas_in_json_may_be_numbers_or_strings()
    {
        var a = JsonSerializer.Deserialize<WriteAction>("""{ "set": "X", "value": 12.5 }""", DeviceProfile.JsonOptions)!;
        var b = JsonSerializer.Deserialize<WriteAction>("""{ "set": "X", "value": "Y * 2" }""", DeviceProfile.JsonOptions)!;
        Assert.Equal("12.5", a.Value!.Value.Text);
        Assert.Equal("Y * 2", b.Value!.Value.Text);
    }
}

public class SunSpecTests
{
    [Fact]
    public void Built_in_models_have_the_published_lengths()
    {
        Assert.Contains(1, SunSpec.BuiltInModels);
        Assert.Contains(103, SunSpec.BuiltInModels);
        Assert.Equal(66, SunSpec.BuiltIn(1).Length());
        Assert.Equal(50, SunSpec.BuiltIn(103).Length());
        Assert.Throws<FileNotFoundException>(() => SunSpec.BuiltIn(999));
    }

    [Fact]
    public void Built_profile_has_marker_model_chain_and_end_model()
    {
        var common = new SunSpecModelInstance(SunSpec.BuiltIn(1)) { Values = { ["Mn"] = "Acme", ["SN"] = "123" } };
        var inverter = new SunSpecModelInstance(SunSpec.BuiltIn(103)) { Values = { ["W"] = "4200", ["W_SF"] = "0", ["Hz"] = "50", ["Hz_SF"] = "-2" } };
        var profile = SunSpec.BuildProfile("Test inverter", [common, inverter]);
        Assert.Empty(ProfileValidator.Validate(profile));

        var d = new SimulatedDevice(1, profile);
        ushort[] Read(ushort address, ushort count) =>
            ((ReadRegistersResponse)ModbusPdu.DecodeResponse(d.Process(new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, address, count).ToPdu()).ResponsePdu!,
                new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, address, count))).Values;

        Assert.Equal(SunSpec.Marker, Read(40000, 2));
        Assert.Equal(new ushort[] { 1, 66 }, Read(40002, 2));
        Assert.Equal(new ushort[] { 0x4163, 0x6D65 }, Read(40004, 2)); // "Acme"
        var next = (ushort)(40004 + 66);
        Assert.Equal(new ushort[] { 103, 50 }, Read(next, 2));
        var end = (ushort)(next + 2 + 50);
        Assert.Equal(new ushort[] { 0xFFFF, 0 }, Read(end, 2));

        // Engineering values use the scale factors: Hz 50 with Hz_SF −2 → 5000.
        var hz = profile.Points.Single(p => p.Name == "M103.Hz");
        Assert.Equal(0.01, hz.Scale, 9);
        Assert.Equal(new ushort[] { 5000 }, Read(hz.Address, 1));
        Assert.Equal(new ushort[] { 4200 }, Read(profile.Points.Single(p => p.Name == "M103.W").Address, 1));

        // Unset points read "not implemented".
        var tmpOt = profile.Points.Single(p => p.Name == "M103.TmpOt");
        Assert.Equal(new ushort[] { 0x8000 }, Read(tmpOt.Address, 1));
    }

    [Fact]
    public void Library_inverter_is_a_valid_sunspec_device()
    {
        var p = ProfileLibrary.Get("sunspec-inverter");
        var d = new SimulatedDevice(1, p);
        var r = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 40000, 4);
        var v = ((ReadRegistersResponse)ModbusPdu.DecodeResponse(d.Process(r.ToPdu()).ResponsePdu!, r)).Values;
        Assert.Equal(new ushort[] { 0x5375, 0x6E53, 1, 66 }, v);
    }
}

public class SchemaTests
{
    [Fact]
    public void Generated_schemas_match_the_checked_in_files()
    {
        var root = FindRoot();
        Assert.Equal(Normalize(File.ReadAllText(Path.Combine(root, "schemas", "device-profile.schema.json"))), Normalize(ProfileSchema.DeviceProfile()));
        Assert.Equal(Normalize(File.ReadAllText(Path.Combine(root, "schemas", "plant.schema.json"))), Normalize(ProfileSchema.Plant()));

        using var doc = JsonDocument.Parse(ProfileSchema.DeviceProfile());
        var props = doc.RootElement.GetProperty("properties");
        Assert.True(props.TryGetProperty("points", out _));
        Assert.True(props.TryGetProperty("stateMachine", out _));
        Assert.True(props.TryGetProperty("quirks", out _));
    }

    [Fact]
    public void Checked_in_profiles_match_the_embedded_library()
    {
        var root = FindRoot();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "profiles"), "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            Assert.Equal(File.ReadAllText(file), ProfileLibrary.ReadJson(id));
            Assert.Empty(ProfileValidator.Validate(DeviceProfile.Load(file)));
        }
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();

    internal static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "ModbusToolBox.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
