namespace ModbusToolBox.Protocol;

/// <summary>
/// A request PDU. <see cref="ToPdu"/> encodes it; <see cref="ModbusPdu.DecodeRequest"/> decodes it.
/// <see cref="Validate"/> applies the checks a server must make before executing it ([MB-AP] §6
/// state diagrams): quantity limits give exception 03, address overflow gives exception 02.
/// </summary>
public abstract record ModbusRequest
{
    public abstract FunctionCode Function { get; }

    public byte[] ToPdu()
    {
        var w = new PduWriter();
        w.Byte((byte)Function);
        WriteData(w);
        if (w.Length > ModbusLimits.MaxPduLength)
            throw new InvalidOperationException($"Encoded PDU is {w.Length} bytes; the maximum is {ModbusLimits.MaxPduLength} [MB-AP] §4.1.");
        return w.ToArray();
    }

    internal abstract void WriteData(PduWriter w);

    public virtual ValidationError? Validate() => null;

    private protected static ValidationError? CheckRange(ushort start, int quantity, int max, string what, string specRef)
    {
        if (quantity < 1 || quantity > max)
            return new ValidationError(ExceptionCode.IllegalDataValue, $"{what} quantity {quantity} is outside 1–{max} {specRef}.");
        if (start + quantity > 0x10000)
            return new ValidationError(ExceptionCode.IllegalDataAddress, $"Start {start} + quantity {quantity} runs past address 65535 {specRef}.");
        return null;
    }
}

/// <summary>FC 01 Read Coils / FC 02 Read Discrete Inputs [MB-AP] §6.1, §6.2.</summary>
public sealed record ReadBitsRequest : ModbusRequest
{
    public ReadBitsRequest(FunctionCode function, ushort startAddress, ushort quantity)
    {
        if (function is not (FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs))
            throw new ArgumentException("Function must be ReadCoils or ReadDiscreteInputs.", nameof(function));
        Function = function;
        StartAddress = startAddress;
        Quantity = quantity;
    }

    public override FunctionCode Function { get; }
    public ushort StartAddress { get; }
    public ushort Quantity { get; }

    internal override void WriteData(PduWriter w) => w.UInt16(StartAddress).UInt16(Quantity);

    public override ValidationError? Validate() =>
        CheckRange(StartAddress, Quantity, ModbusLimits.MaxReadBits, "Bit read", "[MB-AP] §6.1/§6.2");
}

/// <summary>FC 03 Read Holding Registers / FC 04 Read Input Registers [MB-AP] §6.3, §6.4.</summary>
public sealed record ReadRegistersRequest : ModbusRequest
{
    public ReadRegistersRequest(FunctionCode function, ushort startAddress, ushort quantity)
    {
        if (function is not (FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters))
            throw new ArgumentException("Function must be ReadHoldingRegisters or ReadInputRegisters.", nameof(function));
        Function = function;
        StartAddress = startAddress;
        Quantity = quantity;
    }

    public override FunctionCode Function { get; }
    public ushort StartAddress { get; }
    public ushort Quantity { get; }

    internal override void WriteData(PduWriter w) => w.UInt16(StartAddress).UInt16(Quantity);

    public override ValidationError? Validate() =>
        CheckRange(StartAddress, Quantity, ModbusLimits.MaxReadRegisters, "Register read", "[MB-AP] §6.3/§6.4");
}

/// <summary>FC 05 Write Single Coil [MB-AP] §6.5. <see cref="RawValue"/> must be 0xFF00 or 0x0000.</summary>
public sealed record WriteSingleCoilRequest(ushort Address, ushort RawValue) : ModbusRequest
{
    public static WriteSingleCoilRequest Create(ushort address, bool on) =>
        new(address, on ? ModbusLimits.CoilOn : ModbusLimits.CoilOff);

    public override FunctionCode Function => FunctionCode.WriteSingleCoil;
    public bool Value => RawValue == ModbusLimits.CoilOn;

    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(RawValue);

    public override ValidationError? Validate() =>
        RawValue is ModbusLimits.CoilOn or ModbusLimits.CoilOff
            ? null
            : new ValidationError(ExceptionCode.IllegalDataValue, $"Coil value 0x{RawValue:X4} must be 0xFF00 or 0x0000 [MB-AP] §6.5.");
}

/// <summary>FC 06 Write Single Register [MB-AP] §6.6.</summary>
public sealed record WriteSingleRegisterRequest(ushort Address, ushort Value) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.WriteSingleRegister;
    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(Value);
}

/// <summary>FC 07 Read Exception Status, serial line only [MB-AP] §6.7.</summary>
public sealed record ReadExceptionStatusRequest : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.ReadExceptionStatus;
    internal override void WriteData(PduWriter w) { }
}

/// <summary>
/// FC 08 Diagnostics, serial line only [MB-AP] §6.8. Data is normally 2 bytes;
/// Return Query Data (sub-function 0) may carry any length.
/// </summary>
public sealed record DiagnosticsRequest(DiagnosticSubFunction SubFunction, byte[] Data) : ModbusRequest
{
    public DiagnosticsRequest(DiagnosticSubFunction subFunction, ushort data = 0)
        : this(subFunction, [(byte)(data >> 8), (byte)data]) { }

    public override FunctionCode Function => FunctionCode.Diagnostics;
    internal override void WriteData(PduWriter w) => w.UInt16((ushort)SubFunction).Bytes(Data);

    public override ValidationError? Validate()
    {
        if (SubFunction != DiagnosticSubFunction.ReturnQueryData && Data.Length != 2)
            return new ValidationError(ExceptionCode.IllegalDataValue, $"Sub-function {SubFunction} takes 2 data bytes [MB-AP] §6.8.1.");
        if (SubFunction == DiagnosticSubFunction.RestartCommunicationsOption && Data is not ([0x00, 0x00] or [0xFF, 0x00]))
            return new ValidationError(ExceptionCode.IllegalDataValue, "Restart Communications data must be 0x0000 or 0xFF00 [MB-AP] §6.8.1.");
        return null;
    }
}

/// <summary>FC 11 Get Comm Event Counter, serial line only [MB-AP] §6.9.</summary>
public sealed record GetCommEventCounterRequest : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.GetCommEventCounter;
    internal override void WriteData(PduWriter w) { }
}

/// <summary>FC 12 Get Comm Event Log, serial line only [MB-AP] §6.10.</summary>
public sealed record GetCommEventLogRequest : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.GetCommEventLog;
    internal override void WriteData(PduWriter w) { }
}

/// <summary>FC 15 Write Multiple Coils [MB-AP] §6.11.</summary>
public sealed record WriteMultipleCoilsRequest(ushort StartAddress, bool[] Values) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.WriteMultipleCoils;

    internal override void WriteData(PduWriter w)
    {
        var packed = BitPacking.Pack(Values);
        w.UInt16(StartAddress).UInt16((ushort)Values.Length).Byte((byte)packed.Length).Bytes(packed);
    }

    public override ValidationError? Validate() =>
        CheckRange(StartAddress, Values.Length, ModbusLimits.MaxWriteCoils, "Coil write", "[MB-AP] §6.11");
}

/// <summary>FC 16 Write Multiple Registers [MB-AP] §6.12.</summary>
public sealed record WriteMultipleRegistersRequest(ushort StartAddress, ushort[] Values) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.WriteMultipleRegisters;

    internal override void WriteData(PduWriter w) =>
        w.UInt16(StartAddress).UInt16((ushort)Values.Length).Byte((byte)(Values.Length * 2)).Registers(Values);

    public override ValidationError? Validate() =>
        CheckRange(StartAddress, Values.Length, ModbusLimits.MaxWriteRegisters, "Register write", "[MB-AP] §6.12");
}

/// <summary>FC 17 Report Server ID, serial line only [MB-AP] §6.13.</summary>
public sealed record ReportServerIdRequest : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.ReportServerId;
    internal override void WriteData(PduWriter w) { }
}

/// <summary>One sub-request of FC 20: read <see cref="RecordLength"/> registers from a file record.</summary>
public sealed record FileRecordReference(ushort FileNumber, ushort RecordNumber, ushort RecordLength);

/// <summary>One sub-request of FC 21: write <see cref="Data"/> to a file record.</summary>
public sealed record FileRecordData(ushort FileNumber, ushort RecordNumber, ushort[] Data);

/// <summary>FC 20 Read File Record [MB-AP] §6.14.</summary>
public sealed record ReadFileRecordRequest(IReadOnlyList<FileRecordReference> References) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.ReadFileRecord;

    internal override void WriteData(PduWriter w)
    {
        w.Byte((byte)(References.Count * 7));
        foreach (var r in References)
            w.Byte(ModbusLimits.FileRecordReferenceType).UInt16(r.FileNumber).UInt16(r.RecordNumber).UInt16(r.RecordLength);
    }

    public override ValidationError? Validate()
    {
        var byteCount = References.Count * 7;
        if (byteCount < ModbusLimits.MinReadFileByteCount || byteCount > ModbusLimits.MaxReadFileByteCount)
            return new ValidationError(ExceptionCode.IllegalDataValue, $"Byte count {byteCount} is outside 0x07–0xF5 [MB-AP] §6.14.");
        var responseLength = 2 + References.Sum(r => 2 + r.RecordLength * 2);
        if (responseLength > ModbusLimits.MaxPduLength)
            return new ValidationError(ExceptionCode.IllegalDataValue, $"Response would be {responseLength} bytes, over the {ModbusLimits.MaxPduLength}-byte PDU limit [MB-AP] §6.14.");
        foreach (var r in References)
        {
            if (r.FileNumber == 0)
                return new ValidationError(ExceptionCode.IllegalDataAddress, "File number 0 is not allowed (range 1–65535) [MB-AP] §6.14.");
            if (r.RecordNumber > ModbusLimits.MaxFileRecordNumber || r.RecordNumber + r.RecordLength > ModbusLimits.MaxFileRecordNumber + 1)
                return new ValidationError(ExceptionCode.IllegalDataAddress, $"Record {r.RecordNumber} (+{r.RecordLength}) is outside 0–9999 [MB-AP] §6.14.");
        }
        return null;
    }
}

/// <summary>FC 21 Write File Record [MB-AP] §6.15.</summary>
public sealed record WriteFileRecordRequest(IReadOnlyList<FileRecordData> Records) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.WriteFileRecord;

    internal override void WriteData(PduWriter w) => WriteBody(w, Records);

    internal static void WriteBody(PduWriter w, IReadOnlyList<FileRecordData> records)
    {
        w.Byte((byte)records.Sum(r => 7 + r.Data.Length * 2));
        foreach (var r in records)
            w.Byte(ModbusLimits.FileRecordReferenceType).UInt16(r.FileNumber).UInt16(r.RecordNumber)
             .UInt16((ushort)r.Data.Length).Registers(r.Data);
    }

    public override ValidationError? Validate()
    {
        var length = Records.Sum(r => 7 + r.Data.Length * 2);
        if (length < ModbusLimits.MinWriteFileDataLength || length > ModbusLimits.MaxWriteFileDataLength)
            return new ValidationError(ExceptionCode.IllegalDataValue, $"Request data length {length} is outside 0x09–0xFB [MB-AP] §6.15.");
        foreach (var r in Records)
        {
            if (r.FileNumber == 0)
                return new ValidationError(ExceptionCode.IllegalDataAddress, "File number 0 is not allowed (range 1–65535) [MB-AP] §6.15.");
            if (r.RecordNumber > ModbusLimits.MaxFileRecordNumber || r.RecordNumber + r.Data.Length > ModbusLimits.MaxFileRecordNumber + 1)
                return new ValidationError(ExceptionCode.IllegalDataAddress, $"Record {r.RecordNumber} (+{r.Data.Length}) is outside 0–9999 [MB-AP] §6.15.");
        }
        return null;
    }
}

/// <summary>FC 22 Mask Write Register [MB-AP] §6.16. Result = (current AND And) OR (Or AND NOT And).</summary>
public sealed record MaskWriteRegisterRequest(ushort Address, ushort AndMask, ushort OrMask) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.MaskWriteRegister;
    internal override void WriteData(PduWriter w) => w.UInt16(Address).UInt16(AndMask).UInt16(OrMask);

    /// <summary>Applies the mask to a register value as a server would.</summary>
    public ushort Apply(ushort current) => (ushort)((current & AndMask) | (OrMask & ~AndMask));
}

/// <summary>FC 23 Read/Write Multiple Registers [MB-AP] §6.17. The write is performed before the read.</summary>
public sealed record ReadWriteMultipleRegistersRequest(
    ushort ReadStartAddress, ushort ReadQuantity, ushort WriteStartAddress, ushort[] WriteValues) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.ReadWriteMultipleRegisters;

    internal override void WriteData(PduWriter w) =>
        w.UInt16(ReadStartAddress).UInt16(ReadQuantity).UInt16(WriteStartAddress)
         .UInt16((ushort)WriteValues.Length).Byte((byte)(WriteValues.Length * 2)).Registers(WriteValues);

    public override ValidationError? Validate() =>
        CheckRange(ReadStartAddress, ReadQuantity, ModbusLimits.MaxReadWriteReadRegisters, "Read/write (read part)", "[MB-AP] §6.17")
        ?? CheckRange(WriteStartAddress, WriteValues.Length, ModbusLimits.MaxReadWriteWriteRegisters, "Read/write (write part)", "[MB-AP] §6.17");
}

/// <summary>FC 24 Read FIFO Queue [MB-AP] §6.18.</summary>
public sealed record ReadFifoQueueRequest(ushort FifoPointerAddress) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.ReadFifoQueue;
    internal override void WriteData(PduWriter w) => w.UInt16(FifoPointerAddress);
}

/// <summary>FC 43 / MEI 14 Read Device Identification [MB-AP] §6.21.</summary>
public sealed record ReadDeviceIdentificationRequest(ReadDeviceIdCode ReadCode, byte ObjectId = 0) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.EncapsulatedInterfaceTransport;
    internal override void WriteData(PduWriter w) => w.Byte(MeiType.ReadDeviceIdentification).Byte((byte)ReadCode).Byte(ObjectId);

    public override ValidationError? Validate() =>
        ReadCode is >= ReadDeviceIdCode.Basic and <= ReadDeviceIdCode.Individual
            ? null
            : new ValidationError(ExceptionCode.IllegalDataValue, $"Read Device ID code {(byte)ReadCode} is outside 1–4 [MB-AP] §6.21.");
}

/// <summary>FC 43 with any MEI type other than 14 (e.g. 13, CANopen General Reference [MB-AP] §6.20).</summary>
public sealed record EncapsulatedInterfaceRequest(byte MeiTypeValue, byte[] Data) : ModbusRequest
{
    public override FunctionCode Function => FunctionCode.EncapsulatedInterfaceTransport;
    internal override void WriteData(PduWriter w) => w.Byte(MeiTypeValue).Bytes(Data);
}

/// <summary>Any function code, raw data. Used for user-defined/reserved codes and deliberate malformed frames.</summary>
public sealed record RawRequest(byte Code, byte[] Data) : ModbusRequest
{
    public override FunctionCode Function => (FunctionCode)Code;
    internal override void WriteData(PduWriter w) => w.Bytes(Data);
}
