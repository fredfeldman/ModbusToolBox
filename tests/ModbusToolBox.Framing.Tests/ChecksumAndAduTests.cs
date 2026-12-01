using System.Text;

namespace ModbusToolBox.Framing.Tests;

public class ChecksumAndAduTests
{
    [Fact]
    public void Crc16_modbus_check_value() =>
        // Standard check value for CRC-16/MODBUS over ASCII "123456789".
        Assert.Equal(0x4B37, Crc16.Compute("123456789"u8));

    [Theory]
    [InlineData("01 03 0000 000A", "C5CD")]
    [InlineData("01 03 0000 0001", "840A")]
    public void Rtu_crc_low_byte_first(string body, string crcBytes)
    {
        var frame = RtuAdu.Encode(Hex.Bytes(body)[0], Hex.Bytes(body)[1..]);
        Assert.Equal(crcBytes, Hex.Of(frame[^2..]));
        Assert.True(Crc16.IsValid(frame));
    }

    [Fact]
    public void Rtu_decode_rejects_bad_crc()
    {
        var frame = RtuAdu.Encode(1, Hex.Bytes("03 0000 000A"));
        frame[^1] ^= 0xFF;
        Assert.Null(RtuAdu.TryDecode(frame, out var error));
        Assert.StartsWith("CRC mismatch", error);
    }

    [Fact]
    public void Lrc_is_twos_complement_of_sum()
    {
        Assert.Equal(0xFB, Lrc.Compute(Hex.Bytes("01 03 0000 0001")));
        Assert.Equal(0x00, Lrc.Compute([]));
    }

    [Fact]
    public void Ascii_encode()
    {
        var frame = AsciiAdu.Encode(1, Hex.Bytes("03 0000 0001"));
        Assert.Equal(":010300000001FB\r\n", Encoding.ASCII.GetString(frame));
    }

    [Fact]
    public void Ascii_encode_custom_line_feed()
    {
        var frame = AsciiAdu.Encode(1, Hex.Bytes("03 0000 0001"), (byte)'!');
        Assert.EndsWith("\r!", Encoding.ASCII.GetString(frame));
    }

    [Fact]
    public void Mbap_encode()
    {
        var adu = TcpAdu.Encode(0x0001, 0xFF, Hex.Bytes("03 006B 0003"));
        Assert.Equal("00010000" + "0006" + "FF" + "03006B0003", Hex.Of(adu));
    }

    [Theory]
    [InlineData(9600, 1145.83, 1718.75, 4010.42)]
    [InlineData(19200, 572.92, 859.38, 2005.21)]
    [InlineData(38400, 286.46, 750, 1750)]
    public void Serial_timing(int baud, double charUs, double t15, double t35)
    {
        var t = SerialTiming.ForBaudRate(baud);
        Assert.Equal(charUs, t.CharacterTimeUs, 2);
        Assert.Equal(t15, t.T15Us, 2);
        Assert.Equal(t35, t.T35Us, 2);
    }
}
