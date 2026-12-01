using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

public enum FrameFormat { Rtu, Ascii, Tcp }

public enum FrameDirection { Unknown, Request, Response }

[Flags]
public enum FrameIssues
{
    None = 0,
    /// <summary>RTU: a silence longer than t1.5 inside the frame; [MB-SL] says the frame must be discarded.</summary>
    InterCharacterGap = 1,
    /// <summary>ASCII: lowercase hex digits; [MB-SL] specifies uppercase.</summary>
    LowercaseHex = 2,
    /// <summary>Serial: address 248–255, which [MB-SL] reserves.</summary>
    ReservedAddress = 4,
    /// <summary>The PDU is valid as both a request and a response (e.g. FC 05/06 echoes).</summary>
    AmbiguousDirection = 8,
}

/// <summary>A complete, checksum-valid frame.</summary>
/// <param name="UnitId">Serial slave address, or the MBAP Unit ID for TCP.</param>
/// <param name="Raw">Exact bytes as received, including checksum/header.</param>
/// <param name="TimestampUs">Time the first byte arrived (µs, caller's clock). Estimated when several frames arrive in one chunk.</param>
public sealed record ModbusFrame(FrameFormat Format, byte UnitId, byte[] Pdu, byte[] Raw, long TimestampUs)
{
    public ushort? TransactionId { get; init; }
    public FrameDirection Direction { get; init; }
    public FrameIssues Issues { get; init; }

    public bool IsBroadcast => Format != FrameFormat.Tcp && UnitId == ModbusLimits.BroadcastAddress;
    public byte FunctionCode => Pdu[0];
}

public enum FramingErrorKind
{
    /// <summary>Bytes that don't form any frame.</summary>
    Noise,
    /// <summary>Looks like a frame of the right length but the CRC is wrong.</summary>
    CrcError,
    LrcError,
    /// <summary>Frame ended (silence, new start, end of stream) before it was complete.</summary>
    Incomplete,
    TooShort,
    TooLong,
    InvalidCharacter,
    BadMbapLength,
    NonModbusProtocolId,
}

public abstract record FramingEvent(long TimestampUs);

public sealed record FrameReceived(ModbusFrame Frame) : FramingEvent(Frame.TimestampUs);

public sealed record FramingError(FramingErrorKind Kind, byte[] Bytes, string Message, long TimestampUs) : FramingEvent(TimestampUs);

/// <summary>
/// Splits a byte stream into frames. Feed bytes as they arrive with the time the chunk's last byte was
/// received; call <see cref="Flush"/> at end of stream (or when the caller sees the line go idle).
/// </summary>
public interface IFrameParser
{
    IReadOnlyList<FramingEvent> Feed(ReadOnlySpan<byte> data, long timestampUs);
    IReadOnlyList<FramingEvent> Flush(long timestampUs);
    void Reset();
}

internal static class DirectionClassifier
{
    public static FrameDirection Classify(ReadOnlySpan<byte> pdu, FrameDirection expected, out bool ambiguous)
    {
        ambiguous = false;
        if (expected != FrameDirection.Unknown) return expected;
        var req = PduLength.ForRequest(pdu);
        var resp = PduLength.ForResponse(pdu);
        var reqOk = req.Status == PduLengthStatus.Known && req.Length == pdu.Length;
        var respOk = resp.Status == PduLengthStatus.Known && resp.Length == pdu.Length;
        if (reqOk && respOk) { ambiguous = true; return FrameDirection.Unknown; }
        if (reqOk) return FrameDirection.Request;
        if (respOk) return FrameDirection.Response;
        return FrameDirection.Unknown;
    }
}
