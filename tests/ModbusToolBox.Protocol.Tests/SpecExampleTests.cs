namespace ModbusToolBox.Protocol.Tests;

/// <summary>
/// Request/response examples from the function code descriptions in [MB-AP] §6 (V1.1b3).
/// Each PDU must decode to the right type and re-encode byte for byte.
/// </summary>
public class SpecExampleTests
{
    public static TheoryData<string, string, Type> Requests => new()
    {
        { "§6.1 FC01", "01 0013 0013", typeof(ReadBitsRequest) },
        { "§6.2 FC02", "02 00C4 0016", typeof(ReadBitsRequest) },
        { "§6.3 FC03", "03 006B 0003", typeof(ReadRegistersRequest) },
        { "§6.4 FC04", "04 0008 0001", typeof(ReadRegistersRequest) },
        { "§6.5 FC05", "05 00AC FF00", typeof(WriteSingleCoilRequest) },
        { "§6.6 FC06", "06 0001 0003", typeof(WriteSingleRegisterRequest) },
        { "§6.7 FC07", "07", typeof(ReadExceptionStatusRequest) },
        { "§6.8 FC08", "08 0000 A537", typeof(DiagnosticsRequest) },
        { "§6.9 FC11", "0B", typeof(GetCommEventCounterRequest) },
        { "§6.10 FC12", "0C", typeof(GetCommEventLogRequest) },
        { "§6.11 FC15", "0F 0013 000A 02 CD01", typeof(WriteMultipleCoilsRequest) },
        { "§6.12 FC16", "10 0001 0002 04 000A 0102", typeof(WriteMultipleRegistersRequest) },
        { "§6.13 FC17", "11", typeof(ReportServerIdRequest) },
        { "§6.14 FC20", "14 0E 06 0004 0001 0002 06 0003 0009 0002", typeof(ReadFileRecordRequest) },
        { "§6.15 FC21", "15 0D 06 0004 0007 0003 06AF 04BE 100D", typeof(WriteFileRecordRequest) },
        { "§6.16 FC22", "16 0004 00F2 0025", typeof(MaskWriteRegisterRequest) },
        { "§6.17 FC23", "17 0003 0006 000E 0003 06 00FF 00FF 00FF", typeof(ReadWriteMultipleRegistersRequest) },
        { "§6.18 FC24", "18 04DE", typeof(ReadFifoQueueRequest) },
        { "§6.21 FC43/14", "2B 0E 01 00", typeof(ReadDeviceIdentificationRequest) },
    };

    public static TheoryData<string, string, Type> Responses => new()
    {
        { "§6.1 FC01", "01 03 CD6B05", typeof(ReadBitsResponse) },
        { "§6.2 FC02", "02 03 ACDB35", typeof(ReadBitsResponse) },
        { "§6.3 FC03", "03 06 022B 0000 0064", typeof(ReadRegistersResponse) },
        { "§6.4 FC04", "04 02 000A", typeof(ReadRegistersResponse) },
        { "§6.5 FC05", "05 00AC FF00", typeof(WriteSingleCoilResponse) },
        { "§6.6 FC06", "06 0001 0003", typeof(WriteSingleRegisterResponse) },
        { "§6.7 FC07", "07 6D", typeof(ReadExceptionStatusResponse) },
        { "§6.8 FC08", "08 0000 A537", typeof(DiagnosticsResponse) },
        { "§6.9 FC11", "0B FFFF 0108", typeof(GetCommEventCounterResponse) },
        { "§6.10 FC12", "0C 08 0000 0108 0121 2000", typeof(GetCommEventLogResponse) },
        { "§6.11 FC15", "0F 0013 000A", typeof(WriteMultipleCoilsResponse) },
        { "§6.12 FC16", "10 0001 0002", typeof(WriteMultipleRegistersResponse) },
        { "§6.14 FC20", "14 0C 05 06 0DFE 0020 05 06 33CD 0040", typeof(ReadFileRecordResponse) },
        { "§6.15 FC21", "15 0D 06 0004 0007 0003 06AF 04BE 100D", typeof(WriteFileRecordResponse) },
        { "§6.16 FC22", "16 0004 00F2 0025", typeof(MaskWriteRegisterResponse) },
        { "§6.17 FC23", "17 0C 00FE 0ACD 0001 0003 000D 00FF", typeof(ReadWriteMultipleRegistersResponse) },
        { "§6.18 FC24", "18 0006 0002 01B8 1284", typeof(ReadFifoQueueResponse) },
        { "§7 exception", "81 02", typeof(ExceptionResponse) },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void Request_decodes_and_reencodes(string section, string hex, Type expectedType)
    {
        var pdu = Hex.Bytes(hex);
        var request = ModbusPdu.DecodeRequest(pdu);
        Assert.IsType(expectedType, request);
        Assert.True(Hex.Of(pdu) == Hex.Of(request.ToPdu()), $"{section} re-encoding differs");
        Assert.Null(request.Validate());
        AssertLength(pdu, PduLength.ForRequest(pdu));
    }

    /// <summary>FC 08 sub-function 0 (Return Query Data) echoes any amount of data, so its length can't be predicted.</summary>
    private static void AssertLength(byte[] pdu, PduLengthResult length)
    {
        if (pdu is [0x08, 0x00, 0x00, ..])
        {
            Assert.Equal(PduLengthStatus.Unknown, length.Status);
            return;
        }
        Assert.Equal(PduLengthStatus.Known, length.Status);
        Assert.Equal(pdu.Length, length.Length);
    }

    [Theory]
    [MemberData(nameof(Responses))]
    public void Response_decodes_and_reencodes(string section, string hex, Type expectedType)
    {
        var pdu = Hex.Bytes(hex);
        var response = ModbusPdu.DecodeResponse(pdu);
        Assert.IsType(expectedType, response);
        Assert.True(Hex.Of(pdu) == Hex.Of(response.ToPdu()), $"{section} re-encoding differs");
        AssertLength(pdu, PduLength.ForResponse(pdu));
    }

    [Fact]
    public void FC01_response_is_trimmed_to_requested_quantity()
    {
        // [MB-AP] §6.1: coils 20–38 are CD 6B 05; status of coil 27..20 = 1100 1101.
        var request = ModbusPdu.DecodeRequest(Hex.Bytes("01 0013 0013"));
        var response = Assert.IsType<ReadBitsResponse>(ModbusPdu.DecodeResponse(Hex.Bytes("01 03 CD6B05"), request));
        Assert.Equal(19, response.Values.Length);
        Assert.Equal([true, false, true, true, false, false, true, true], response.Values[..8]); // 0xCD, LSB first
    }

    [Fact]
    public void FC03_example_fields()
    {
        var r = Assert.IsType<ReadRegistersResponse>(ModbusPdu.DecodeResponse(Hex.Bytes("03 06 022B 0000 0064")));
        Assert.Equal(new ushort[] { 555, 0, 100 }, r.Values);
    }

    [Fact]
    public void FC15_example_fields()
    {
        var r = Assert.IsType<WriteMultipleCoilsRequest>(ModbusPdu.DecodeRequest(Hex.Bytes("0F 0013 000A 02 CD01")));
        Assert.Equal(19, r.StartAddress);
        Assert.Equal(10, r.Values.Length);
        Assert.Equal([true, false, true, true, false, false, true, true, true, false], r.Values);
    }

    [Fact]
    public void FC22_mask_example_result()
    {
        // [MB-AP] §6.16: current 0x12, AND 0xF2, OR 0x25 gives 0x17.
        var r = new MaskWriteRegisterRequest(4, 0x00F2, 0x0025);
        Assert.Equal(0x0017, r.Apply(0x0012));
    }

    [Fact]
    public void FC43_device_id_response_round_trip()
    {
        var response = new ReadDeviceIdentificationResponse(ReadDeviceIdCode.Basic, 0x01, false, 0x00,
        [
            DeviceIdentificationObject.FromString(0, "Company identification"),
            DeviceIdentificationObject.FromString(1, "Product code XX"),
            DeviceIdentificationObject.FromString(2, "V2.11"),
        ]);
        var pdu = response.ToPdu();
        Assert.Equal(PduLength.ForResponse(pdu), PduLengthResult.Of(pdu.Length));

        var decoded = Assert.IsType<ReadDeviceIdentificationResponse>(ModbusPdu.DecodeResponse(pdu));
        Assert.Equal(3, decoded.Objects.Count);
        Assert.Equal("Product code XX", decoded.Objects[1].Text);
        Assert.Equal(DeviceIdObject.MajorMinorRevision, decoded.Objects[2].StandardId);
    }

    [Fact]
    public void Exception_response_fields()
    {
        var r = Assert.IsType<ExceptionResponse>(ModbusPdu.DecodeResponse(Hex.Bytes("81 02")));
        Assert.Equal(FunctionCode.ReadCoils, r.Function);
        Assert.Equal(ExceptionCode.IllegalDataAddress, r.Code);
        Assert.Equal(0x81, r.FunctionCodeByte);
    }

    [Fact]
    public void Unknown_function_codes_round_trip_raw()
    {
        var pdu = Hex.Bytes("41 0102 0304");
        var req = Assert.IsType<RawRequest>(ModbusPdu.DecodeRequest(pdu));
        Assert.Equal(Hex.Of(pdu), Hex.Of(req.ToPdu()));
        Assert.True(FunctionCodeInfo.IsUserDefined(0x41));
        Assert.Equal(PduLengthStatus.Unknown, PduLength.ForRequest(pdu).Status);
    }
}
