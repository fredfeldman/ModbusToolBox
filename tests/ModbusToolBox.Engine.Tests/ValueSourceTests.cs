using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;

namespace ModbusToolBox.Engine.Tests;

/// <summary>Formula value sources in the plain simulator, and the hr()/ir()/coil()/di() formula functions.</summary>
public class ValueSourceTests
{
    private long _nowUs;

    private DataStore Store(params RegisterBlock[] blocks) =>
        new(blocks.Length > 0 ? blocks : DeviceProfile.Generic().Blocks, () => _nowUs);

    private sealed class Registers : IFormulaContext
    {
        public double Point(string name) => throw new KeyNotFoundException(name);
        public string State => "";
        public double Seconds => 0;
        public double StateSeconds => 0;
        public double Value => 0;
        public double Random() => 0;
        public double Register(DataTable table, int address) => table switch
        {
            DataTable.HoldingRegisters => 0xFFFE,
            DataTable.InputRegisters => address,
            DataTable.Coils => 1,
            _ => 0,
        };
    }

    [Theory]
    [InlineData("hr(3)", 0xFFFE)]
    [InlineData("s16(hr(3))", -2)]
    [InlineData("s16(100)", 100)]
    [InlineData("ir(40) + ir(0x10)", 56)]
    [InlineData("coil(5) && !di(5)", 1)]
    [InlineData("ir(20 + 2)", 22)]
    [InlineData("hr(-1)", double.NaN)]
    public void Formulas_read_raw_addresses(string text, double expected) =>
        Assert.Equal(expected, Expression.Parse(text).Evaluate(new Registers()), 9);

    [Fact]
    public void Formulas_list_the_addresses_they_read()
    {
        var e = Expression.Parse("hr(1) + ir(0x10) + coil(2) + di(3) + hr(value)");
        Assert.True(e.ReadsRegisters);
        Assert.Equal([(DataTable.HoldingRegisters, 1), (DataTable.InputRegisters, 16), (DataTable.Coils, 2), (DataTable.DiscreteInputs, 3)], e.Registers.ToList());
        Assert.False(Expression.Parse("t * 2").ReadsRegisters);
    }

    [Theory]
    [InlineData("hr(65536)")]
    [InlineData("hr(1.5)")]
    [InlineData("hr()")]
    [InlineData("hr(1, 2)")]
    public void Bad_addresses_are_reported(string text)
    {
        Assert.False(Expression.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Formulas_outside_a_device_say_so()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Expression.Parse("hr(1)").Evaluate(new FormulaTestsContext()));
        Assert.Contains("device profiles", ex.Message);
    }

    private sealed class FormulaTestsContext : IFormulaContext
    {
        public double Point(string name) => 0;
        public string State => "";
        public double Seconds => 0;
        public double StateSeconds => 0;
        public double Value => 0;
        public double Random() => 0;
    }

    [Fact]
    public void A_formula_source_follows_other_addresses_time_and_its_own_value()
    {
        var data = Store();
        data.SetSource(DataTable.HoldingRegisters, 1, ValueSource.Parse("hr(0) * 2 + 1"));
        data.SetSource(DataTable.HoldingRegisters, 2, ValueSource.Parse("value + floor(t)"));
        data.SetSource(DataTable.Coils, 0, ValueSource.Parse("hr(0) > 10"));
        data.SetSource(DataTable.InputRegisters, 0, ValueSource.Parse("-5"));

        data.Set(DataTable.HoldingRegisters, 0, 20);
        data.Set(DataTable.HoldingRegisters, 2, 100);
        _nowUs += 3_500_000;
        Assert.Equal([20, 41, 103], data.ReadRegisters(DataTable.HoldingRegisters, 0, 3));
        Assert.True(data.ReadBits(DataTable.Coils, 0, 1)[0]);
        Assert.Equal(0xFFFB, data.Get(DataTable.InputRegisters, 0)); // negative: 16-bit two's complement

        data.Set(DataTable.HoldingRegisters, 0, 3);
        Assert.Equal(7, data.Get(DataTable.HoldingRegisters, 1));
        Assert.False(data.ReadBits(DataTable.Coils, 0, 1)[0]);
        Assert.Equal("hr(0) * 2 + 1", data.GetSource(DataTable.HoldingRegisters, 1)?.ToString());
    }

    [Fact]
    public void Formulas_that_read_each_other_in_a_loop_see_the_stored_value()
    {
        var data = Store();
        data.Set(DataTable.HoldingRegisters, 5, 10);
        data.Set(DataTable.HoldingRegisters, 6, 1000);
        data.SetSource(DataTable.HoldingRegisters, 5, ValueSource.Parse("hr(6) + 1"));
        data.SetSource(DataTable.HoldingRegisters, 6, ValueSource.Parse("hr(5) + 1"));
        // Reading 5: hr(6) runs its formula, whose hr(5) is already being worked out, so it gets the stored 10.
        Assert.Equal(12, data.Get(DataTable.HoldingRegisters, 5));
        Assert.Equal(1002, data.Get(DataTable.HoldingRegisters, 6));

        // A long chain stops at a fixed depth instead of overflowing the stack.
        for (var a = 100; a < 5000; a++) data.SetSource(DataTable.HoldingRegisters, (ushort)a, ValueSource.Parse($"hr({a + 1}) + 1"));
        Assert.InRange(data.Get(DataTable.HoldingRegisters, 100), 1, 64);
    }

    [Fact]
    public void A_formula_with_no_answer_keeps_the_stored_value()
    {
        var data = Store();
        data.Set(DataTable.HoldingRegisters, 0, 42);
        data.SetSource(DataTable.HoldingRegisters, 0, ValueSource.Parse("hr(0) / 0 * 0"));
        Assert.Equal(42, data.Get(DataTable.HoldingRegisters, 0));
        data.SetSource(DataTable.HoldingRegisters, 0, ValueSource.Parse("hr(value + 70000)"));
        Assert.Equal(42, data.Get(DataTable.HoldingRegisters, 0));
    }

    [Theory]
    [InlineData("hr:100=sine,min=0,max=1000,period=5000", "hr:100=sine,min=0,max=1000,period=5000")]
    [InlineData("IR:0-9 = random,max=50", "ir:0-9=random,min=0,max=50")]
    [InlineData("coil:0x10=counter", "coil:16=counter,min=0,max=100,period=10000")]
    [InlineData("holding:5=max(hr(4), 2) * 2", "hr:5=max(hr(4), 2) * 2")]
    [InlineData("di:1=fixed", "di:1=fixed")]
    public void Source_rules_parse_and_print(string text, string expected) =>
        Assert.Equal(expected, SourceRule.Parse(text).ToString());

    [Theory]
    [InlineData("hr:1", "TABLE:ADDRESS")]
    [InlineData("xx:1=sine", "isn't a table")]
    [InlineData("hr:9-2=sine", "before the start")]
    [InlineData("hr:70000=sine", "0–65535")]
    [InlineData("hr:1=sine,speed=3", "isn't a setting")]
    [InlineData("hr:1=sine,period=0", "above 0")]
    [InlineData("hr:1=Speed * 2", "'Speed'")]
    [InlineData("hr:1=1 +", "unexpected end")]
    public void Bad_source_rules_say_why(string text, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => SourceRule.Parse(text));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Removing_a_rule_brings_back_the_profiles_own_source()
    {
        var own = new ValueSource { Kind = ValueSourceKind.Counter, Min = 3, Max = 3 };
        var profile = new DeviceProfile { Blocks = [new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 0, Count = 10, Source = own }] };
        var data = new DataStore(profile.AllBlocks(), () => _nowUs);
        var rule = SourceRule.Parse("hr:4-5=99");
        rule.ApplyTo(data);
        Assert.Equal([3, 99, 99, 3], data.ReadRegisters(DataTable.HoldingRegisters, 3, 4));
        rule.RemoveFrom(data, profile);
        Assert.Equal([3, 3, 3, 3], data.ReadRegisters(DataTable.HoldingRegisters, 3, 4));
        Assert.Equal(own, data.GetSource(DataTable.HoldingRegisters, 4));
    }

    [Fact]
    public void Profiles_with_block_formulas_load_and_are_checked()
    {
        var profile = DeviceProfile.FromJson("""
            {
              "blocks": [
                { "table": "holdingRegisters", "start": 0, "count": 2, "source": { "kind": "formula", "formula": "hr(1) + 5" } },
                { "table": "inputRegisters", "start": 0, "count": 1, "source": { "kind": "sine", "periodMs": 1000 } }
              ]
            }
            """);
        var data = new DataStore(profile.AllBlocks(), () => _nowUs);
        data.Set(DataTable.HoldingRegisters, 1, 7);
        // Both addresses run "hr(1) + 5": at 1 it reads itself (stored 7) → 12; at 0 it reads that 12 → 17.
        Assert.Equal([17, 12], data.ReadRegisters(DataTable.HoldingRegisters, 0, 2));

        var bad = new DeviceProfile
        {
            Blocks =
            [
                new RegisterBlock { Name = "A", Start = 0, Count = 2, Source = new ValueSource { Kind = ValueSourceKind.Formula, Formula = "Speed + hr(500)" } },
                new RegisterBlock { Name = "B", Start = 10, Source = new ValueSource { Kind = ValueSourceKind.Formula } },
                new RegisterBlock { Name = "C", Start = 20, Source = new ValueSource { Kind = ValueSourceKind.Ramp, PeriodMs = 0 } },
            ],
            Points = [new PointDefinition { Name = "P", Address = 30, Source = new PointSource { Kind = PointSourceKind.Formula, Formula = "ir(9)" } }],
        };
        var errors = ProfileValidator.Validate(bad);
        Assert.Contains(errors, e => e.Contains("Block 'A'") && e.Contains("point names ('Speed')"));
        Assert.Contains(errors, e => e.Contains("Block 'A'") && e.Contains("hr(500)"));
        Assert.Contains(errors, e => e.Contains("Block 'B'") && e.Contains("needs a formula"));
        Assert.Contains(errors, e => e.Contains("Block 'C'") && e.Contains("period"));
        Assert.Contains(errors, e => e.Contains("Point 'P'") && e.Contains("ir(9)"));
    }

    [Fact]
    public void Emulated_points_can_read_raw_addresses()
    {
        var profile = new DeviceProfile
        {
            Blocks = [new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 100, Count = 1 }],
            Points = [new PointDefinition { Name = "Double", Address = 0, Source = new PointSource { Kind = PointSourceKind.Formula, Formula = "hr(100) * 2" } }],
        };
        Assert.Empty(ProfileValidator.Validate(profile));
        var data = new DataStore(profile.AllBlocks(), () => _nowUs);
        var runtime = new DeviceRuntime(profile, data, () => _nowUs);
        data.Set(DataTable.HoldingRegisters, 100, 21);
        runtime.Refresh();
        Assert.Equal(42, data.Get(DataTable.HoldingRegisters, 0));
    }

    [Fact]
    public void Test_sequences_can_not_read_addresses_in_formulas()
    {
        var ex = Assert.Throws<FormatException>(() => TestSequence.FromJson("""{ "name": "x", "steps": [ { "set": { "a": "hr(1)" } } ] }"""));
        Assert.Contains("only work in device profiles", ex.Message);
    }
}
