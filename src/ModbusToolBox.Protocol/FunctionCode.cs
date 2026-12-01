namespace ModbusToolBox.Protocol;

/// <summary>
/// Public function codes defined in [MB-AP] §5.1 and §6.
/// Values outside this list are still valid on the wire (user-defined or reserved codes)
/// and are carried by <see cref="RawRequest"/> / <see cref="RawResponse"/>.
/// </summary>
public enum FunctionCode : byte
{
    ReadCoils = 0x01,
    ReadDiscreteInputs = 0x02,
    ReadHoldingRegisters = 0x03,
    ReadInputRegisters = 0x04,
    WriteSingleCoil = 0x05,
    WriteSingleRegister = 0x06,
    ReadExceptionStatus = 0x07,      // serial line only
    Diagnostics = 0x08,              // serial line only
    GetCommEventCounter = 0x0B,      // serial line only
    GetCommEventLog = 0x0C,          // serial line only
    WriteMultipleCoils = 0x0F,
    WriteMultipleRegisters = 0x10,
    ReportServerId = 0x11,           // serial line only
    ReadFileRecord = 0x14,
    WriteFileRecord = 0x15,
    MaskWriteRegister = 0x16,
    ReadWriteMultipleRegisters = 0x17,
    ReadFifoQueue = 0x18,
    EncapsulatedInterfaceTransport = 0x2B,
}

public static class FunctionCodeInfo
{
    /// <summary>Bit 7 set in a response function code marks an exception response [MB-AP] §7.</summary>
    public const byte ExceptionFlag = 0x80;

    public static bool IsException(byte functionCode) => (functionCode & ExceptionFlag) != 0;

    /// <summary>True for codes that [MB-AP] §6 marks "serial line only".</summary>
    public static bool IsSerialLineOnly(FunctionCode code) => code is
        FunctionCode.ReadExceptionStatus or FunctionCode.Diagnostics or
        FunctionCode.GetCommEventCounter or FunctionCode.GetCommEventLog or
        FunctionCode.ReportServerId;

    /// <summary>User-defined ranges 65–72 and 100–110 [MB-AP] §5.1.</summary>
    public static bool IsUserDefined(byte code) => code is >= 65 and <= 72 or >= 100 and <= 110;

    public static bool IsPublic(byte code) => Enum.IsDefined((FunctionCode)code);

    public static string Describe(byte code)
    {
        if (IsException(code))
            return $"Exception response to {Describe((byte)(code & 0x7F))}";
        if (IsPublic(code))
            return $"{(FunctionCode)code} (0x{code:X2})";
        return IsUserDefined(code) ? $"User-defined function 0x{code:X2}" : $"Reserved/unknown function 0x{code:X2}";
    }
}
