using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing.Tests;

public class FrameDissectorTests
{
    private static FrameField Field(FrameDissection d, string name) => Assert.Single(d.Fields, f => f.Name == name);

    [Fact]
    public void Rtu_request_from_the_spec()
    {
        // [MB-AP] §6.3 example, slave 1, as RTU.
        var bytes = FrameDissector.ParseInput("01 03 00 6B 00 03 74 17");
        var d = FrameDissector.Dissect(bytes);
        Assert.True(d.IsValid, string.Join("; ", d.Errors));
        Assert.Equal(FrameFormat.Rtu, d.Format);
        Assert.Equal(FrameDirection.Request, d.Direction);
        Assert.Equal((byte)1, d.UnitId);
        Assert.Equal("107 (0x006B)", Field(d, "Starting address").Value);
        Assert.Equal("3 (0x0003)", Field(d, "Quantity").Value);
        Assert.Contains("OK", Field(d, "CRC").Value);
        Assert.Equal(2, Field(d, "Starting address").Length);
        Assert.Equal(2, Field(d, "Starting address").Offset);
        Assert.IsType<ReadRegistersRequest>(d.Request);
    }

    [Fact]
    public void Rtu_bad_crc_is_an_error()
    {
        var d = FrameDissector.Dissect(FrameDissector.ParseInput("0x01,0x03,0x00,0x6B,0x00,0x03,0x74,0x18"));
        Assert.False(d.IsValid);
        Assert.True(Field(d, "CRC").IsError);
        Assert.Contains(d.Errors, e => e.Contains("CRC"));
    }

    [Fact]
    public void Tcp_response_with_registers()
    {
        var adu = TcpAdu.Encode(7, 1, Convert.FromHexString("0306022B00000064"));
        var d = FrameDissector.Dissect(adu);
        Assert.Equal(FrameFormat.Tcp, d.Format);
        Assert.Equal(FrameDirection.Response, d.Direction);
        Assert.Equal("7", Field(d, "Transaction ID").Value);
        Assert.Equal("022B 0000 0064", Field(d, "Register values").Value);
        Assert.True(d.IsValid);
    }

    [Fact]
    public void Tcp_length_mismatch()
    {
        var adu = TcpAdu.Encode(1, 1, Convert.FromHexString("03006B0003"));
        adu[5]++;
        var d = FrameDissector.Dissect(adu, FrameFormat.Tcp);
        Assert.True(Field(d, "Length").IsError);
        Assert.False(d.IsValid);
    }

    [Fact]
    public void Ascii_frame_maps_fields_to_character_positions()
    {
        var d = FrameDissector.Dissect(FrameDissector.ParseInput(":1103006B00037E"));
        Assert.Equal(FrameFormat.Ascii, d.Format);
        Assert.True(d.IsValid, string.Join("; ", d.Errors));
        Assert.Equal((byte)0x11, d.UnitId);
        var start = Field(d, "Starting address");
        Assert.Equal(5, start.Offset);
        Assert.Equal(4, start.Length);
        Assert.Equal("CR LF", Field(d, "End").Value);
    }

    [Fact]
    public void Ascii_wrong_lrc_and_lowercase()
    {
        var d = FrameDissector.Dissect(FrameDissector.ParseInput(":1103006b00037F\\r\\n"));
        Assert.Contains(d.Errors, e => e.Contains("LRC"));
        Assert.Contains(d.Warnings, w => w.Contains("Lowercase"));
    }

    [Fact]
    public void Exception_response()
    {
        var d = FrameDissector.Dissect(RtuAdu.Encode(1, [0x83, 0x02]));
        Assert.Equal(FrameDirection.Response, d.Direction);
        Assert.Contains("IllegalDataAddress", Field(d, "Exception code").Value);
        Assert.Equal(ExceptionCode.IllegalDataAddress, Assert.IsType<ExceptionResponse>(d.Response).Code);
    }

    [Fact]
    public void Truncated_pdu_and_limit_warning()
    {
        var d = FrameDissector.Dissect(Convert.FromHexString("01100001"), FrameFormat.Tcp);
        Assert.False(d.IsValid);

        var bare = FrameDissector.Dissect(TcpAdu.Encode(1, 1, Convert.FromHexString("0300000100")), FrameFormat.Tcp, FrameDirection.Request);
        Assert.Contains(bare.Warnings, w => w.Contains("exception 03"));
    }

    [Fact]
    public void Device_identification_response_objects()
    {
        var pdu = new ReadDeviceIdentificationResponse(ReadDeviceIdCode.Basic, 0x81, false, 0,
            [DeviceIdentificationObject.FromString(0, "ACME"), DeviceIdentificationObject.FromString(1, "X1")]).ToPdu();
        var d = FrameDissector.Dissect(TcpAdu.Encode(1, 1, pdu), direction: FrameDirection.Response);
        Assert.True(d.IsValid, string.Join("; ", d.Errors));
        Assert.Equal("\"ACME\"", Field(d, "Object 1: value").Value);
        Assert.Equal("\"X1\"", Field(d, "Object 2: value").Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zz")]
    public void Bad_input(string text) => Assert.Throws<FormatException>(() => FrameDissector.ParseInput(text));
}
