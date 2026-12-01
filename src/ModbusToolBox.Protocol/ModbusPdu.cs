namespace ModbusToolBox.Protocol;

/// <summary>Decodes request and response PDUs into typed messages.</summary>
public static class ModbusPdu
{
    /// <summary>
    /// Decodes a request PDU. Throws <see cref="ModbusFormatException"/> when the bytes are malformed;
    /// unknown function codes decode to <see cref="RawRequest"/>. Call <see cref="ModbusRequest.Validate"/>
    /// afterwards for the limit checks a server makes.
    /// </summary>
    public static ModbusRequest DecodeRequest(ReadOnlySpan<byte> pdu)
    {
        if (pdu.IsEmpty) throw new ModbusFormatException("Empty PDU.");
        var r = new PduReader(pdu);
        var fc = r.Byte();
        if (FunctionCodeInfo.IsException(fc))
            throw new ModbusFormatException($"Function code 0x{fc:X2} has bit 7 set, which marks an exception response, not a request [MB-AP] §7.", ExceptionCode.IllegalFunction);

        ModbusRequest result;
        switch ((FunctionCode)fc)
        {
            case FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs:
                result = new ReadBitsRequest((FunctionCode)fc, r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters:
                result = new ReadRegistersRequest((FunctionCode)fc, r.UInt16(), r.UInt16());
                break;
            case FunctionCode.WriteSingleCoil:
                result = new WriteSingleCoilRequest(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.WriteSingleRegister:
                result = new WriteSingleRegisterRequest(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReadExceptionStatus:
                result = new ReadExceptionStatusRequest();
                break;
            case FunctionCode.Diagnostics:
                result = new DiagnosticsRequest((DiagnosticSubFunction)r.UInt16(), r.Bytes(r.Remaining).ToArray());
                break;
            case FunctionCode.GetCommEventCounter:
                result = new GetCommEventCounterRequest();
                break;
            case FunctionCode.GetCommEventLog:
                result = new GetCommEventLogRequest();
                break;
            case FunctionCode.WriteMultipleCoils:
            {
                var start = r.UInt16();
                var quantity = r.UInt16();
                var byteCount = r.Byte();
                if (byteCount != BitPacking.ByteCount(quantity))
                    throw new ModbusFormatException($"Byte count {byteCount} does not match {quantity} coils (expected {BitPacking.ByteCount(quantity)}) [MB-AP] §6.11.");
                result = new WriteMultipleCoilsRequest(start, BitPacking.Unpack(r.Bytes(byteCount), quantity));
                break;
            }
            case FunctionCode.WriteMultipleRegisters:
            {
                var start = r.UInt16();
                var quantity = r.UInt16();
                var byteCount = r.Byte();
                if (byteCount != quantity * 2)
                    throw new ModbusFormatException($"Byte count {byteCount} does not match {quantity} registers (expected {quantity * 2}) [MB-AP] §6.12.");
                result = new WriteMultipleRegistersRequest(start, r.Registers(quantity));
                break;
            }
            case FunctionCode.ReportServerId:
                result = new ReportServerIdRequest();
                break;
            case FunctionCode.ReadFileRecord:
            {
                var byteCount = r.Byte();
                if (byteCount != r.Remaining)
                    throw new ModbusFormatException($"Byte count {byteCount} does not match the {r.Remaining} data bytes present [MB-AP] §6.14.");
                if (byteCount % 7 != 0)
                    throw new ModbusFormatException($"Byte count {byteCount} is not a multiple of 7 [MB-AP] §6.14.");
                var refs = new List<FileRecordReference>();
                while (r.Remaining > 0)
                {
                    ReadReferenceType(ref r, "§6.14");
                    refs.Add(new FileRecordReference(r.UInt16(), r.UInt16(), r.UInt16()));
                }
                result = new ReadFileRecordRequest(refs);
                break;
            }
            case FunctionCode.WriteFileRecord:
                result = new WriteFileRecordRequest(ReadWriteFileBody(ref r));
                break;
            case FunctionCode.MaskWriteRegister:
                result = new MaskWriteRegisterRequest(r.UInt16(), r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReadWriteMultipleRegisters:
            {
                var readStart = r.UInt16();
                var readQuantity = r.UInt16();
                var writeStart = r.UInt16();
                var writeQuantity = r.UInt16();
                var byteCount = r.Byte();
                if (byteCount != writeQuantity * 2)
                    throw new ModbusFormatException($"Write byte count {byteCount} does not match {writeQuantity} registers [MB-AP] §6.17.");
                result = new ReadWriteMultipleRegistersRequest(readStart, readQuantity, writeStart, r.Registers(writeQuantity));
                break;
            }
            case FunctionCode.ReadFifoQueue:
                result = new ReadFifoQueueRequest(r.UInt16());
                break;
            case FunctionCode.EncapsulatedInterfaceTransport:
            {
                var mei = r.Byte();
                result = mei == MeiType.ReadDeviceIdentification
                    ? new ReadDeviceIdentificationRequest((ReadDeviceIdCode)r.Byte(), r.Byte())
                    : new EncapsulatedInterfaceRequest(mei, r.Bytes(r.Remaining).ToArray());
                break;
            }
            default:
                result = new RawRequest(fc, r.Bytes(r.Remaining).ToArray());
                break;
        }

        r.End();
        return result;
    }

    /// <summary>
    /// Decodes a response PDU. Pass the matching <paramref name="request"/> when known: it trims coil
    /// lists to the requested quantity and checks the byte count against it.
    /// </summary>
    public static ModbusResponse DecodeResponse(ReadOnlySpan<byte> pdu, ModbusRequest? request = null)
    {
        if (pdu.IsEmpty) throw new ModbusFormatException("Empty PDU.");
        var r = new PduReader(pdu);
        var fc = r.Byte();

        ModbusResponse result;
        if (FunctionCodeInfo.IsException(fc))
        {
            result = new ExceptionResponse((FunctionCode)(fc & 0x7F), (ExceptionCode)r.Byte());
            r.End();
            return result;
        }

        switch ((FunctionCode)fc)
        {
            case FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs:
            {
                var byteCount = r.Byte();
                var data = r.Bytes(byteCount);
                var count = byteCount * 8;
                if (request is ReadBitsRequest rb)
                {
                    if (BitPacking.ByteCount(rb.Quantity) != byteCount)
                        throw new ModbusFormatException($"Byte count {byteCount} does not match the {rb.Quantity} bits requested [MB-AP] §6.1.");
                    count = rb.Quantity;
                }
                result = new ReadBitsResponse((FunctionCode)fc, BitPacking.Unpack(data, count));
                break;
            }
            case FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters:
            {
                var byteCount = r.Byte();
                if (byteCount % 2 != 0)
                    throw new ModbusFormatException($"Register byte count {byteCount} is odd [MB-AP] §6.3.");
                if (request is ReadRegistersRequest rr && rr.Quantity * 2 != byteCount)
                    throw new ModbusFormatException($"Byte count {byteCount} does not match the {rr.Quantity} registers requested [MB-AP] §6.3.");
                result = new ReadRegistersResponse((FunctionCode)fc, r.Registers(byteCount / 2));
                break;
            }
            case FunctionCode.WriteSingleCoil:
                result = new WriteSingleCoilResponse(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.WriteSingleRegister:
                result = new WriteSingleRegisterResponse(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReadExceptionStatus:
                result = new ReadExceptionStatusResponse(r.Byte());
                break;
            case FunctionCode.Diagnostics:
                result = new DiagnosticsResponse((DiagnosticSubFunction)r.UInt16(), r.Bytes(r.Remaining).ToArray());
                break;
            case FunctionCode.GetCommEventCounter:
                result = new GetCommEventCounterResponse(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.GetCommEventLog:
            {
                var byteCount = r.Byte();
                if (byteCount < 6)
                    throw new ModbusFormatException($"Byte count {byteCount} is below the 6-byte minimum [MB-AP] §6.10.");
                result = new GetCommEventLogResponse(r.UInt16(), r.UInt16(), r.UInt16(), r.Bytes(byteCount - 6).ToArray());
                break;
            }
            case FunctionCode.WriteMultipleCoils:
                result = new WriteMultipleCoilsResponse(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.WriteMultipleRegisters:
                result = new WriteMultipleRegistersResponse(r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReportServerId:
            {
                var byteCount = r.Byte();
                result = new ReportServerIdResponse(r.Bytes(byteCount).ToArray());
                break;
            }
            case FunctionCode.ReadFileRecord:
            {
                var byteCount = r.Byte();
                if (byteCount != r.Remaining)
                    throw new ModbusFormatException($"Response data length {byteCount} does not match the {r.Remaining} bytes present [MB-AP] §6.14.");
                var records = new List<ushort[]>();
                while (r.Remaining > 0)
                {
                    var length = r.Byte();
                    if (length < 1 || (length - 1) % 2 != 0)
                        throw new ModbusFormatException($"File response length {length} must be 1 + an even number of bytes [MB-AP] §6.14.");
                    ReadReferenceType(ref r, "§6.14");
                    records.Add(r.Registers((length - 1) / 2));
                }
                result = new ReadFileRecordResponse(records);
                break;
            }
            case FunctionCode.WriteFileRecord:
                result = new WriteFileRecordResponse(ReadWriteFileBody(ref r));
                break;
            case FunctionCode.MaskWriteRegister:
                result = new MaskWriteRegisterResponse(r.UInt16(), r.UInt16(), r.UInt16());
                break;
            case FunctionCode.ReadWriteMultipleRegisters:
            {
                var byteCount = r.Byte();
                if (byteCount % 2 != 0)
                    throw new ModbusFormatException($"Register byte count {byteCount} is odd [MB-AP] §6.17.");
                if (request is ReadWriteMultipleRegistersRequest rw && rw.ReadQuantity * 2 != byteCount)
                    throw new ModbusFormatException($"Byte count {byteCount} does not match the {rw.ReadQuantity} registers requested [MB-AP] §6.17.");
                result = new ReadWriteMultipleRegistersResponse(r.Registers(byteCount / 2));
                break;
            }
            case FunctionCode.ReadFifoQueue:
            {
                var byteCount = r.UInt16();
                var fifoCount = r.UInt16();
                if (byteCount != 2 + fifoCount * 2)
                    throw new ModbusFormatException($"FIFO byte count {byteCount} does not match FIFO count {fifoCount} [MB-AP] §6.18.");
                result = new ReadFifoQueueResponse(r.Registers(fifoCount));
                break;
            }
            case FunctionCode.EncapsulatedInterfaceTransport:
            {
                var mei = r.Byte();
                if (mei != MeiType.ReadDeviceIdentification)
                {
                    result = new EncapsulatedInterfaceResponse(mei, r.Bytes(r.Remaining).ToArray());
                    break;
                }
                var readCode = (ReadDeviceIdCode)r.Byte();
                var conformity = r.Byte();
                var more = r.Byte();
                if (more is not (0x00 or 0xFF))
                    throw new ModbusFormatException($"More Follows is 0x{more:X2}; must be 0x00 or 0xFF [MB-AP] §6.21.");
                var next = r.Byte();
                var count = r.Byte();
                var objects = new List<DeviceIdentificationObject>(count);
                for (var i = 0; i < count; i++)
                {
                    var id = r.Byte();
                    var length = r.Byte();
                    objects.Add(new DeviceIdentificationObject(id, r.Bytes(length).ToArray()));
                }
                result = new ReadDeviceIdentificationResponse(readCode, conformity, more == 0xFF, next, objects);
                break;
            }
            default:
                result = new RawResponse(fc, r.Bytes(r.Remaining).ToArray());
                break;
        }

        r.End();
        return result;
    }

    private static void ReadReferenceType(ref PduReader r, string section)
    {
        var refType = r.Byte();
        if (refType != ModbusLimits.FileRecordReferenceType)
            throw new ModbusFormatException($"Reference type {refType} must be 6 [MB-AP] {section}.", ExceptionCode.IllegalDataAddress);
    }

    private static List<FileRecordData> ReadWriteFileBody(ref PduReader r)
    {
        var length = r.Byte();
        if (length != r.Remaining)
            throw new ModbusFormatException($"Data length {length} does not match the {r.Remaining} bytes present [MB-AP] §6.15.");
        var records = new List<FileRecordData>();
        while (r.Remaining > 0)
        {
            ReadReferenceType(ref r, "§6.15");
            var file = r.UInt16();
            var record = r.UInt16();
            var recordLength = r.UInt16();
            records.Add(new FileRecordData(file, record, r.Registers(recordLength)));
        }
        return records;
    }
}
