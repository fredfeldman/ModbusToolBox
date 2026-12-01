namespace ModbusToolBox.Protocol;

/// <summary>Size and quantity limits from the specifications.</summary>
public static class ModbusLimits
{
    /// <summary>Maximum PDU size (function code + data) [MB-AP] §4.1.</summary>
    public const int MaxPduLength = 253;

    /// <summary>Maximum RTU ADU: address + PDU + CRC [MB-SL] (RTU framing).</summary>
    public const int MaxRtuAduLength = 256;

    /// <summary>Maximum TCP ADU: 7-byte MBAP + PDU [MB-TCP] (MBAP header).</summary>
    public const int MaxTcpAduLength = 260;

    /// <summary>Maximum ASCII frame in characters: ':' + 2×(address + PDU + LRC) + CR LF [MB-SL] (ASCII framing).</summary>
    public const int MaxAsciiFrameChars = 513;

    // Quantity limits [MB-AP] §6.
    public const int MaxReadBits = 2000;                 // FC 01, 02
    public const int MaxReadRegisters = 125;             // FC 03, 04
    public const int MaxWriteCoils = 1968;               // FC 15 (0x7B0)
    public const int MaxWriteRegisters = 123;            // FC 16 (0x7B)
    public const int MaxReadWriteReadRegisters = 125;    // FC 23 read part (0x7D)
    public const int MaxReadWriteWriteRegisters = 121;   // FC 23 write part (0x79)
    public const int MaxFifoCount = 31;                  // FC 24

    // File record limits [MB-AP] §6.14, §6.15.
    public const int FileRecordReferenceType = 6;
    public const int MaxFileRecordNumber = 0x270F;       // 9999
    public const int MinReadFileByteCount = 0x07;
    public const int MaxReadFileByteCount = 0xF5;
    public const int MinWriteFileDataLength = 0x09;
    public const int MaxWriteFileDataLength = 0xFB;

    // Serial addressing [MB-SL] (addressing rules).
    public const byte BroadcastAddress = 0;
    public const byte MinUnicastAddress = 1;
    public const byte MaxUnicastAddress = 247;

    /// <summary>Coil ON value for FC 05 [MB-AP] §6.5.</summary>
    public const ushort CoilOn = 0xFF00;
    public const ushort CoilOff = 0x0000;
}
