namespace ModbusToolBox.Protocol;

public enum PduLengthStatus
{
    /// <summary>The full PDU length is known.</summary>
    Known,
    /// <summary>More bytes are needed before the length can be worked out.</summary>
    NeedMore,
    /// <summary>The function code doesn't define its length (user-defined codes, FC 08 sub-function 0, other MEI types).</summary>
    Unknown,
    /// <summary>The bytes can't be the start of a PDU in this direction.</summary>
    Invalid,
}

public readonly record struct PduLengthResult(PduLengthStatus Status, int Length = 0)
{
    public static PduLengthResult NeedMore => new(PduLengthStatus.NeedMore);
    public static PduLengthResult Unknown => new(PduLengthStatus.Unknown);
    public static PduLengthResult Invalid => new(PduLengthStatus.Invalid);

    public static PduLengthResult Of(int length) =>
        length is >= 1 and <= ModbusLimits.MaxPduLength ? new(PduLengthStatus.Known, length) : Invalid;
}

/// <summary>
/// Works out a PDU's total length from its first bytes. RTU frames have no length field, so a
/// receiver or bus monitor has to derive the length from the function code and byte-count fields
/// ([MB-AP] §6 PDU layouts) to split frames without relying on t3.5 timing alone.
/// </summary>
public static class PduLength
{
    public static PduLengthResult ForRequest(ReadOnlySpan<byte> pdu)
    {
        if (pdu.IsEmpty) return PduLengthResult.NeedMore;
        var fc = pdu[0];
        if (fc == 0 || FunctionCodeInfo.IsException(fc)) return PduLengthResult.Invalid;

        return (FunctionCode)fc switch
        {
            FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs or
            FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters or
            FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister => PduLengthResult.Of(5),

            FunctionCode.ReadExceptionStatus or FunctionCode.GetCommEventCounter or
            FunctionCode.GetCommEventLog or FunctionCode.ReportServerId => PduLengthResult.Of(1),

            FunctionCode.Diagnostics => Diagnostics(pdu),
            FunctionCode.WriteMultipleCoils or FunctionCode.WriteMultipleRegisters => ByteCountAt(pdu, 5, 6),
            FunctionCode.ReadFileRecord or FunctionCode.WriteFileRecord => ByteCountAt(pdu, 1, 2),
            FunctionCode.MaskWriteRegister => PduLengthResult.Of(7),
            FunctionCode.ReadWriteMultipleRegisters => ByteCountAt(pdu, 9, 10),
            FunctionCode.ReadFifoQueue => PduLengthResult.Of(3),
            FunctionCode.EncapsulatedInterfaceTransport =>
                pdu.Length < 2 ? PduLengthResult.NeedMore
                : pdu[1] == MeiType.ReadDeviceIdentification ? PduLengthResult.Of(4)
                : PduLengthResult.Unknown,
            _ => PduLengthResult.Unknown,
        };
    }

    public static PduLengthResult ForResponse(ReadOnlySpan<byte> pdu)
    {
        if (pdu.IsEmpty) return PduLengthResult.NeedMore;
        var fc = pdu[0];
        if (fc == 0) return PduLengthResult.Invalid;
        if (FunctionCodeInfo.IsException(fc))
            return (fc & 0x7F) == 0 ? PduLengthResult.Invalid : PduLengthResult.Of(2);

        return (FunctionCode)fc switch
        {
            FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs or
            FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters or
            FunctionCode.GetCommEventLog or FunctionCode.ReportServerId or
            FunctionCode.ReadFileRecord or FunctionCode.WriteFileRecord or
            FunctionCode.ReadWriteMultipleRegisters => ByteCountAt(pdu, 1, 2),

            FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister or
            FunctionCode.WriteMultipleCoils or FunctionCode.WriteMultipleRegisters or
            FunctionCode.GetCommEventCounter => PduLengthResult.Of(5),

            FunctionCode.ReadExceptionStatus => PduLengthResult.Of(2),
            FunctionCode.Diagnostics => Diagnostics(pdu),
            FunctionCode.MaskWriteRegister => PduLengthResult.Of(7),
            FunctionCode.ReadFifoQueue =>
                pdu.Length < 3 ? PduLengthResult.NeedMore : PduLengthResult.Of(3 + ((pdu[1] << 8) | pdu[2])),
            FunctionCode.EncapsulatedInterfaceTransport => DeviceIdResponse(pdu),
            _ => PduLengthResult.Unknown,
        };
    }

    private static PduLengthResult ByteCountAt(ReadOnlySpan<byte> pdu, int index, int fixedPart) =>
        pdu.Length <= index ? PduLengthResult.NeedMore : PduLengthResult.Of(fixedPart + pdu[index]);

    private static PduLengthResult Diagnostics(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 3) return PduLengthResult.NeedMore;
        var sub = (pdu[1] << 8) | pdu[2];
        return sub == (int)DiagnosticSubFunction.ReturnQueryData ? PduLengthResult.Unknown : PduLengthResult.Of(5);
    }

    private static PduLengthResult DeviceIdResponse(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 2) return PduLengthResult.NeedMore;
        if (pdu[1] != MeiType.ReadDeviceIdentification) return PduLengthResult.Unknown;
        // fc, mei, read code, conformity, more follows, next object id, number of objects
        if (pdu.Length < 7) return PduLengthResult.NeedMore;
        var count = pdu[6];
        var pos = 7;
        for (var i = 0; i < count; i++)
        {
            if (pdu.Length < pos + 2) return PduLengthResult.NeedMore;
            pos += 2 + pdu[pos + 1];
            if (pos > ModbusLimits.MaxPduLength) return PduLengthResult.Invalid;
        }
        return PduLengthResult.Of(pos);
    }
}
