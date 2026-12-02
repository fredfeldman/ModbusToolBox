using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Protocol.Tests;

public class ValueFormatsTests
{
    [Fact]
    public void Interpret_shows_every_type_and_word_order()
    {
        var regs = RegisterConverter.FromSingle(123.456f, WordOrder.WordSwap);
        var rows = ValueFormats.Interpret([.. regs, 0, 0]);
        Assert.Contains(rows, r => r is { Format: ValueFormat.F32, Order: WordOrder.WordSwap } && r.Value == "123.456001");
        Assert.Equal(4, rows.Count(r => r.Format == ValueFormat.F64));
        Assert.Single(rows, r => r.Format == ValueFormat.U16);
        Assert.Equal("cdab", rows.First(r => r.Order == WordOrder.WordSwap).OrderName);
    }

    [Fact]
    public void Interpret_skips_types_wider_than_the_input()
    {
        var rows = ValueFormats.Interpret([0x4142]);
        Assert.DoesNotContain(rows, r => r.Format == ValueFormat.U32);
        Assert.Equal("\"AB\"", rows.Single(r => r.Format == ValueFormat.Ascii).Value);
    }

    [Theory]
    [InlineData("1234 5678", new ushort[] { 0x1234, 0x5678 })]
    [InlineData("0x1234,0xABCD", new ushort[] { 0x1234, 0xABCD })]
    [InlineData("12 34 56 78", new ushort[] { 0x1234, 0x5678 })]
    public void Parse_registers(string text, ushort[] expected) => Assert.Equal(expected, ValueFormats.ParseRegisters(text));

    [Theory]
    [InlineData("-1", ValueFormat.S16, new ushort[] { 0xFFFF })]
    [InlineData("0x10", ValueFormat.U16, new ushort[] { 0x10 })]
    [InlineData("1010 0000 0000 0001", ValueFormat.Bin, new ushort[] { 0xA001 })]
    [InlineData("1234", ValueFormat.Bcd, new ushort[] { 0x1234 })]
    [InlineData("1.5", ValueFormat.F32, new ushort[] { 0x3FC0, 0x0000 })]
    public void Encode(string text, ValueFormat f, ushort[] expected) => Assert.Equal(expected, ValueFormats.Encode(text, f));

    [Theory]
    [InlineData("70000", ValueFormat.U16)]
    [InlineData("abc", ValueFormat.S32)]
    [InlineData("12345", ValueFormat.Bcd)]
    public void Encode_rejects(string text, ValueFormat f) => Assert.Throws<FormatException>(() => ValueFormats.Encode(text, f));
}
