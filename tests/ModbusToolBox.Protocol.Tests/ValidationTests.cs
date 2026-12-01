namespace ModbusToolBox.Protocol.Tests;

/// <summary>Limit checks a server makes before executing a request ([MB-AP] §6 state diagrams).</summary>
public class ValidationTests
{
    [Theory]
    [InlineData(FunctionCode.ReadCoils, 1, null)]
    [InlineData(FunctionCode.ReadCoils, 2000, null)]
    [InlineData(FunctionCode.ReadCoils, 0, ExceptionCode.IllegalDataValue)]
    [InlineData(FunctionCode.ReadCoils, 2001, ExceptionCode.IllegalDataValue)]
    [InlineData(FunctionCode.ReadDiscreteInputs, 2001, ExceptionCode.IllegalDataValue)]
    public void Read_bits_quantity(FunctionCode fc, int quantity, ExceptionCode? expected) =>
        Assert.Equal(expected, new ReadBitsRequest(fc, 0, (ushort)quantity).Validate()?.Code);

    [Theory]
    [InlineData(125, null)]
    [InlineData(126, ExceptionCode.IllegalDataValue)]
    [InlineData(0, ExceptionCode.IllegalDataValue)]
    public void Read_registers_quantity(int quantity, ExceptionCode? expected) =>
        Assert.Equal(expected, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, (ushort)quantity).Validate()?.Code);

    [Fact]
    public void Address_overflow_is_illegal_data_address() =>
        Assert.Equal(ExceptionCode.IllegalDataAddress,
            new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0xFFFF, 2).Validate()?.Code);

    [Fact]
    public void Last_register_is_readable() =>
        Assert.Null(new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0xFFFF, 1).Validate());

    [Theory]
    [InlineData((ushort)0xFF00, null)]
    [InlineData((ushort)0x0000, null)]
    [InlineData((ushort)0x0001, ExceptionCode.IllegalDataValue)]
    [InlineData((ushort)0x00FF, ExceptionCode.IllegalDataValue)]
    public void Single_coil_value(ushort raw, ExceptionCode? expected) =>
        Assert.Equal(expected, new WriteSingleCoilRequest(0, raw).Validate()?.Code);

    [Fact]
    public void Write_multiple_limits()
    {
        Assert.Null(new WriteMultipleCoilsRequest(0, new bool[1968]).Validate());
        Assert.Equal(ExceptionCode.IllegalDataValue, new WriteMultipleCoilsRequest(0, new bool[1969]).Validate()?.Code);
        Assert.Null(new WriteMultipleRegistersRequest(0, new ushort[123]).Validate());
        Assert.Equal(ExceptionCode.IllegalDataValue, new WriteMultipleRegistersRequest(0, new ushort[124]).Validate()?.Code);
    }

    [Fact]
    public void Read_write_multiple_limits()
    {
        Assert.Null(new ReadWriteMultipleRegistersRequest(0, 125, 0, new ushort[121]).Validate());
        Assert.Equal(ExceptionCode.IllegalDataValue, new ReadWriteMultipleRegistersRequest(0, 126, 0, new ushort[1]).Validate()?.Code);
        Assert.Equal(ExceptionCode.IllegalDataValue, new ReadWriteMultipleRegistersRequest(0, 1, 0, new ushort[122]).Validate()?.Code);
    }

    [Fact]
    public void Byte_count_mismatch_suggests_illegal_data_value()
    {
        // FC16 claiming 2 registers but a byte count of 3.
        var ex = Assert.Throws<ModbusFormatException>(() => ModbusPdu.DecodeRequest(Hex.Bytes("10 0001 0002 03 000A01")));
        Assert.Equal(ExceptionCode.IllegalDataValue, ex.SuggestedException);
    }

    [Fact]
    public void Truncated_pdu_throws() =>
        Assert.Throws<ModbusFormatException>(() => ModbusPdu.DecodeRequest(Hex.Bytes("03 006B 00")));

    [Fact]
    public void Trailing_bytes_throw() =>
        Assert.Throws<ModbusFormatException>(() => ModbusPdu.DecodeRequest(Hex.Bytes("03 006B 0003 00")));

    [Fact]
    public void Bad_file_reference_type_suggests_illegal_data_address()
    {
        var ex = Assert.Throws<ModbusFormatException>(() => ModbusPdu.DecodeRequest(Hex.Bytes("14 07 05 0004 0001 0002")));
        Assert.Equal(ExceptionCode.IllegalDataAddress, ex.SuggestedException);
    }

    [Fact]
    public void Response_byte_count_checked_against_request()
    {
        var request = new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 3);
        Assert.Throws<ModbusFormatException>(() => ModbusPdu.DecodeResponse(Hex.Bytes("03 04 0001 0002"), request));
    }

    [Fact]
    public void Oversized_pdu_cannot_be_encoded() =>
        Assert.Throws<InvalidOperationException>(() => new RawRequest(0x41, new byte[253]).ToPdu());
}
