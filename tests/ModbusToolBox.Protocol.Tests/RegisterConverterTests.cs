using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Protocol.Tests;

public class RegisterConverterTests
{
    // 0x11223344 in each layout. Bytes are A=11 B=22 C=33 D=44.
    [Theory]
    [InlineData(WordOrder.BigEndian, (ushort)0x1122, (ushort)0x3344)]
    [InlineData(WordOrder.WordSwap, (ushort)0x3344, (ushort)0x1122)]
    [InlineData(WordOrder.ByteSwap, (ushort)0x2211, (ushort)0x4433)]
    [InlineData(WordOrder.LittleEndian, (ushort)0x4433, (ushort)0x2211)]
    public void UInt32_word_orders(WordOrder order, ushort r0, ushort r1)
    {
        Assert.Equal(0x11223344u, RegisterConverter.ToUInt32([r0, r1], order));
        Assert.Equal(new[] { r0, r1 }, RegisterConverter.FromUInt32(0x11223344, order));
    }

    [Fact]
    public void Float_big_endian()
    {
        // 123.456f = 0x42F6E979
        Assert.Equal(123.456f, RegisterConverter.ToSingle([0x42F6, 0xE979]));
        Assert.Equal(new ushort[] { 0xE979, 0x42F6 }, RegisterConverter.FromSingle(123.456f, WordOrder.WordSwap));
    }

    [Theory]
    [InlineData(WordOrder.BigEndian)]
    [InlineData(WordOrder.WordSwap)]
    [InlineData(WordOrder.ByteSwap)]
    [InlineData(WordOrder.LittleEndian)]
    public void Double_and_int64_round_trip(WordOrder order)
    {
        Assert.Equal(-12345.6789, RegisterConverter.ToDouble(RegisterConverter.FromDouble(-12345.6789, order), order));
        Assert.Equal(long.MinValue + 7, RegisterConverter.ToInt64(RegisterConverter.FromInt64(long.MinValue + 7, order), order));
    }

    [Fact]
    public void UInt64_word_swap_reverses_all_four_registers() =>
        Assert.Equal(new ushort[] { 0x7788, 0x5566, 0x3344, 0x1122 },
            RegisterConverter.FromUInt64(0x1122334455667788, WordOrder.WordSwap));

    [Fact]
    public void Signed_16_bit() => Assert.Equal(-2, RegisterConverter.ToInt16(0xFFFE));

    [Fact]
    public void Ascii_string()
    {
        var regs = RegisterConverter.FromAsciiString("ABC", 3);
        Assert.Equal(new ushort[] { 0x4142, 0x4300, 0x0000 }, regs);
        Assert.Equal("ABC", RegisterConverter.ToAsciiString(regs));
        Assert.Equal("BA", RegisterConverter.ToAsciiString([0x4142], swapBytes: true));
    }

    [Fact]
    public void Bcd()
    {
        Assert.Equal(1234, RegisterConverter.FromBcd(0x1234));
        Assert.Equal((ushort)0x9876, RegisterConverter.ToBcd(9876));
        Assert.Throws<FormatException>(() => RegisterConverter.FromBcd(0x12A4));
    }

    [Fact]
    public void Bit_packing_lsb_first()
    {
        bool[] bits = [true, false, true, true, false, false, true, true, true, false];
        Assert.Equal(new byte[] { 0xCD, 0x01 }, BitPacking.Pack(bits));
        Assert.Equal(bits, BitPacking.Unpack([0xCD, 0x01], 10));
    }
}
