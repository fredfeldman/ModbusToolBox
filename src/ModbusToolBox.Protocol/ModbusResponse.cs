using System.Text;

namespace ModbusToolBox.Protocol;

/// <summary>A response PDU. <see cref="ToPdu"/> encodes it; <see cref="ModbusPdu.DecodeResponse"/> decodes it.</summary>
public abstract record ModbusResponse
{
    /// <summary>The function the response answers. For exceptions, the original code without bit 7.</summary>
    public abstract FunctionCode Function { get; }

    /// <summary>The function code byte on the wire.</summary>
    public virtual byte FunctionCodeByte => (byte)Function;

    public byte[] ToPdu()
    {
        var w = new PduWriter();
        w.Byte(FunctionCodeByte);
        WriteData(w);
        if (w.Length > ModbusLimits.MaxPduLength)
            throw new InvalidOperationException($"Encoded PDU is {w.Length} bytes; the maximum is {ModbusLimits.MaxPduLength} [MB-AP] §4.1.");
        return w.ToArray();
    }

    internal abstract void WriteData(PduWriter w);
}

/// <summary>Exception response: function code with bit 7 set, then one exception code [MB-AP] §7.</summary>
public sealed record ExceptionResponse(FunctionCode RequestFunction, ExceptionCode Code) : ModbusResponse
{
    public override FunctionCode Function => RequestFunction;
    public override byte FunctionCodeByte => (byte)((byte)RequestFunction | FunctionCodeInfo.ExceptionFlag);
    internal override void WriteData(PduWriter w) => w.Byte((byte)Code);
}

/// <summary>FC 01 / 02 response [MB-AP] §6.1, §6.2. Decoded without the request, the list is padded to whole bytes.</summary>
public sealed record ReadBitsResponse(FunctionCode BitFunction, bool[] Values) : ModbusResponse
{
    public override FunctionCode Function => BitFunction;

    internal override void WriteData(PduWriter w)
    {
        var packed = BitPacking.Pack(Values);
        w.Byte((byte)packed.Length).Bytes(packed);
    }
}

/// <summary>FC 03 / 04 response [MB-AP] §6.3, §6.4.</summary>
public sealed record ReadRegistersResponse(FunctionCode RegisterFunction, ushort[] Values) : ModbusResponse
{
    public override FunctionCode Function => RegisterFunction;
    internal override void WriteData(PduWriter w) => w.Byte((byte)(Values.Length * 2)).Registers(Values);
}

/// <summary>FC 05 response: echo of the request [MB-AP] §6.5.</summary>
public sealed record WriteSingleCoilResponse(ushort Address, ushort RawValue) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.WriteSingleCoil;
    public bool Value => RawValue == ModbusLimits.CoilOn;
    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(RawValue);
}

/// <summary>FC 06 response: echo of the request [MB-AP] §6.6.</summary>
public sealed record WriteSingleRegisterResponse(ushort Address, ushort Value) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.WriteSingleRegister;
    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(Value);
}

/// <summary>FC 07 response: eight exception status outputs [MB-AP] §6.7.</summary>
public sealed record ReadExceptionStatusResponse(byte Status) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.ReadExceptionStatus;
    internal override void WriteData(PduWriter w) => w.Byte(Status);
}

/// <summary>FC 08 response [MB-AP] §6.8. Most sub-functions echo the request or return a 2-byte counter.</summary>
public sealed record DiagnosticsResponse(DiagnosticSubFunction SubFunction, byte[] Data) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.Diagnostics;
    internal override void WriteData(PduWriter w) => w.UInt16((ushort)SubFunction).Bytes(Data);

    /// <summary>The 2-byte data field as a value (counters, diagnostic register).</summary>
    public ushort? DataValue => Data.Length == 2 ? (ushort)((Data[0] << 8) | Data[1]) : null;
}

/// <summary>FC 11 response [MB-AP] §6.9. Status 0xFFFF means a previous command is still being processed.</summary>
public sealed record GetCommEventCounterResponse(ushort Status, ushort EventCount) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.GetCommEventCounter;
    public bool Busy => Status == 0xFFFF;
    internal override void WriteData(PduWriter w) => w.UInt16(Status).UInt16(EventCount);
}

/// <summary>FC 12 response [MB-AP] §6.10. Events are newest first, up to 64 bytes.</summary>
public sealed record GetCommEventLogResponse(ushort Status, ushort EventCount, ushort MessageCount, byte[] Events) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.GetCommEventLog;

    internal override void WriteData(PduWriter w) =>
        w.Byte((byte)(6 + Events.Length)).UInt16(Status).UInt16(EventCount).UInt16(MessageCount).Bytes(Events);
}

/// <summary>FC 15 response [MB-AP] §6.11.</summary>
public sealed record WriteMultipleCoilsResponse(ushort StartAddress, ushort Quantity) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.WriteMultipleCoils;
    internal override void WriteData(PduWriter w) => w.UInt16(StartAddress).UInt16(Quantity);
}

/// <summary>FC 16 response [MB-AP] §6.12.</summary>
public sealed record WriteMultipleRegistersResponse(ushort StartAddress, ushort Quantity) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.WriteMultipleRegisters;
    internal override void WriteData(PduWriter w) => w.UInt16(StartAddress).UInt16(Quantity);
}

/// <summary>
/// FC 17 response [MB-AP] §6.13. The content is device specific: a server ID, a run indicator
/// (0x00 OFF / 0xFF ON) and optional additional data. It is kept raw.
/// </summary>
public sealed record ReportServerIdResponse(byte[] Data) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.ReportServerId;
    internal override void WriteData(PduWriter w) => w.Byte((byte)Data.Length).Bytes(Data);
}

/// <summary>FC 20 response: one register array per sub-request [MB-AP] §6.14.</summary>
public sealed record ReadFileRecordResponse(IReadOnlyList<ushort[]> Records) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.ReadFileRecord;

    internal override void WriteData(PduWriter w)
    {
        w.Byte((byte)Records.Sum(r => 2 + r.Length * 2));
        foreach (var r in Records)
            w.Byte((byte)(1 + r.Length * 2)).Byte(ModbusLimits.FileRecordReferenceType).Registers(r);
    }
}

/// <summary>FC 21 response: echo of the request [MB-AP] §6.15.</summary>
public sealed record WriteFileRecordResponse(IReadOnlyList<FileRecordData> Records) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.WriteFileRecord;
    internal override void WriteData(PduWriter w) => WriteFileRecordRequest.WriteBody(w, Records);
}

/// <summary>FC 22 response: echo of the request [MB-AP] §6.16.</summary>
public sealed record MaskWriteRegisterResponse(ushort Address, ushort AndMask, ushort OrMask) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.MaskWriteRegister;
    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(AndMask).UInt16(OrMask);
}

/// <summary>FC 23 response: the registers read [MB-AP] §6.17.</summary>
public sealed record ReadWriteMultipleRegistersResponse(ushort[] Values) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.ReadWriteMultipleRegisters;
    internal override void WriteData(PduWriter w) => w.Byte((byte)(Values.Length * 2)).Registers(Values);
}

/// <summary>FC 24 response [MB-AP] §6.18. The byte count field is 2 bytes and includes the FIFO count.</summary>
public sealed record ReadFifoQueueResponse(ushort[] Values) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.ReadFifoQueue;

    internal override void WriteData(PduWriter w) =>
        w.UInt16((ushort)(2 + Values.Length * 2)).UInt16((ushort)Values.Length).Registers(Values);
}

/// <summary>One object of a Read Device Identification response.</summary>
public sealed record DeviceIdentificationObject(byte Id, byte[] Value)
{
    public static DeviceIdentificationObject FromString(byte id, string value) => new(id, Encoding.ASCII.GetBytes(value));

    /// <summary>Standard objects 0x00–0x06 are ASCII strings [MB-AP] §6.21.</summary>
    public string Text => Encoding.ASCII.GetString(Value);
    public DeviceIdObject? StandardId => Id <= (byte)DeviceIdObject.UserApplicationName ? (DeviceIdObject)Id : null;
}

/// <summary>FC 43 / MEI 14 response [MB-AP] §6.21.</summary>
public sealed record ReadDeviceIdentificationResponse(
    ReadDeviceIdCode ReadCode,
    byte ConformityLevel,
    bool MoreFollows,
    byte NextObjectId,
    IReadOnlyList<DeviceIdentificationObject> Objects) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.EncapsulatedInterfaceTransport;

    internal override void WriteData(PduWriter w)
    {
        w.Byte(MeiType.ReadDeviceIdentification).Byte((byte)ReadCode).Byte(ConformityLevel)
         .Byte(MoreFollows ? (byte)0xFF : (byte)0x00).Byte(NextObjectId).Byte((byte)Objects.Count);
        foreach (var o in Objects)
            w.Byte(o.Id).Byte((byte)o.Value.Length).Bytes(o.Value);
    }
}

/// <summary>FC 43 response for any MEI type other than 14.</summary>
public sealed record EncapsulatedInterfaceResponse(byte MeiTypeValue, byte[] Data) : ModbusResponse
{
    public override FunctionCode Function => FunctionCode.EncapsulatedInterfaceTransport;
    internal override void WriteData(PduWriter w) => w.Byte(MeiTypeValue).Bytes(Data);
}

/// <summary>Any function code, raw data (user-defined/reserved codes, or replies the tool can't interpret).</summary>
public sealed record RawResponse(byte Code, byte[] Data) : ModbusResponse
{
    public override FunctionCode Function => (FunctionCode)Code;
    public override byte FunctionCodeByte => Code;
    internal override void WriteData(PduWriter w) => w.Bytes(Data);
}
