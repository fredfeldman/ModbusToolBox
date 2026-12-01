namespace ModbusToolBox.Protocol;

/// <summary>Exception codes from [MB-AP] §7.</summary>
public enum ExceptionCode : byte
{
    IllegalFunction = 0x01,
    IllegalDataAddress = 0x02,
    IllegalDataValue = 0x03,
    ServerDeviceFailure = 0x04,
    Acknowledge = 0x05,
    ServerDeviceBusy = 0x06,
    MemoryParityError = 0x08,
    GatewayPathUnavailable = 0x0A,
    GatewayTargetDeviceFailedToRespond = 0x0B,
}

/// <summary>Sub-function codes for FC 08 Diagnostics [MB-AP] §6.8.1.</summary>
public enum DiagnosticSubFunction : ushort
{
    ReturnQueryData = 0x0000,
    RestartCommunicationsOption = 0x0001,
    ReturnDiagnosticRegister = 0x0002,
    ChangeAsciiInputDelimiter = 0x0003,
    ForceListenOnlyMode = 0x0004,
    ClearCountersAndDiagnosticRegister = 0x000A,
    ReturnBusMessageCount = 0x000B,
    ReturnBusCommunicationErrorCount = 0x000C,
    ReturnBusExceptionErrorCount = 0x000D,
    ReturnServerMessageCount = 0x000E,
    ReturnServerNoResponseCount = 0x000F,
    ReturnServerNakCount = 0x0010,
    ReturnServerBusyCount = 0x0011,
    ReturnBusCharacterOverrunCount = 0x0012,
    ClearOverrunCounterAndFlag = 0x0014,
}

/// <summary>Read Device ID codes for FC 43 / MEI 14 [MB-AP] §6.21.</summary>
public enum ReadDeviceIdCode : byte
{
    Basic = 0x01,
    Regular = 0x02,
    Extended = 0x03,
    Individual = 0x04,
}

/// <summary>Standard object IDs for FC 43 / MEI 14 [MB-AP] §6.21.</summary>
public enum DeviceIdObject : byte
{
    VendorName = 0x00,
    ProductCode = 0x01,
    MajorMinorRevision = 0x02,
    VendorUrl = 0x03,
    ProductName = 0x04,
    ModelName = 0x05,
    UserApplicationName = 0x06,
}

/// <summary>MEI types for FC 43 [MB-AP] §6.19.</summary>
public static class MeiType
{
    public const byte CanOpenGeneralReference = 0x0D;
    public const byte ReadDeviceIdentification = 0x0E;
}
