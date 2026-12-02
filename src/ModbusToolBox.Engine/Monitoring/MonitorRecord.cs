using System.Globalization;
using System.Net;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Monitoring;

public enum MonitorRecordKind
{
    /// <summary>A checksum-valid frame (request or response).</summary>
    Frame,
    /// <summary>Bytes that don't form a valid frame: CRC/LRC errors, noise, truncated frames.</summary>
    FramingError,
    /// <summary>Something about the link: a TCP connection opened or closed, missing capture data.</summary>
    Event,
}

/// <summary>
/// One line of the bus monitor. Requests and responses are paired as they arrive: the response carries
/// <see cref="PairedSequence"/> and <see cref="ReplyTimeMs"/>, and the request is updated to point back.
/// </summary>
public sealed class MonitorRecord
{
    private readonly List<string> _issues = [];

    public required long Sequence { get; init; }

    /// <summary>Microseconds since the Unix epoch.</summary>
    public required long TimestampUs { get; init; }

    /// <summary>Where it was seen: "COM3", "192.168.1.5:50123 → 192.168.1.10:502", "proxy ← COM4".</summary>
    public required string Link { get; init; }

    public required MonitorRecordKind Kind { get; init; }
    public FrameFormat Format { get; init; }
    public FrameDirection Direction { get; init; }

    /// <summary>The raw ADU (or the garbled bytes of a framing error).</summary>
    public byte[] Bytes { get; init; } = [];

    public ModbusFrame? Frame { get; init; }
    public FramingErrorKind? ErrorKind { get; init; }
    public string Summary { get; init; } = "";

    /// <summary>Network endpoints (TCP/UDP), used for display and PCAPNG export.</summary>
    public IPEndPoint? Source { get; init; }
    public IPEndPoint? Destination { get; init; }

    /// <summary>True when the record came from a captured packet that is kept and exported as-is.</summary>
    public bool FromCapturedPacket { get; init; }

    /// <summary>Serial: silence on the line between the end of the previous frame and the start of this one.</summary>
    public long? GapBeforeUs { get; init; }

    /// <summary>The other half of a request/response pair.</summary>
    public long? PairedSequence { get; internal set; }

    /// <summary>On a response: time from the request (its end on serial links with known timing) to this reply.</summary>
    public double? ReplyTimeMs { get; internal set; }

    public IReadOnlyList<string> Issues
    {
        get { lock (_issues) return _issues.ToArray(); }
    }

    public byte? UnitId => Frame?.UnitId;
    public byte? FunctionCode => Frame?.FunctionCode;
    public ushort? TransactionId => Frame?.TransactionId;
    public bool IsRequest => Kind == MonitorRecordKind.Frame && Direction == FrameDirection.Request;
    public bool IsResponse => Kind == MonitorRecordKind.Frame && Direction == FrameDirection.Response;
    public bool IsException => IsResponse && Frame is { } f && FunctionCodeInfo.IsException(f.FunctionCode);
    public bool HasProblem => Kind == MonitorRecordKind.FramingError || IsException || Issues.Count > 0;

    internal void AddIssue(string issue)
    {
        lock (_issues) if (!_issues.Contains(issue)) _issues.Add(issue);
    }

    internal bool RemoveIssue(Func<string, bool> match)
    {
        lock (_issues) return _issues.RemoveAll(i => match(i)) > 0;
    }

    public string DirectionText => Kind switch
    {
        MonitorRecordKind.FramingError => "!",
        MonitorRecordKind.Event => "·",
        _ => Direction switch { FrameDirection.Request => "→", FrameDirection.Response => "←", _ => "?" },
    };

    public string BytesHex => string.Join(' ', Bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public DateTime Time => DateTime.UnixEpoch.AddTicks(TimestampUs * 10);

    public override string ToString() =>
        $"#{Sequence} {Time.ToLocalTime():HH:mm:ss.ffffff} {Link} {DirectionText} {Summary}" +
        (ReplyTimeMs is { } ms ? $" ({ms:0.###} ms)" : "") +
        (Issues.Count > 0 ? "  ! " + string.Join("; ", Issues) : "");
}

/// <summary>Counts for the monitor's status line and reports.</summary>
public sealed record MonitorStatistics
{
    public long Frames { get; init; }
    public long Requests { get; init; }
    public long Responses { get; init; }
    public long Exceptions { get; init; }
    public long NoReply { get; init; }
    public long LateReplies { get; init; }
    public long Orphans { get; init; }
    public long FramingErrors { get; init; }
    public long ChecksumErrors { get; init; }
    public long Broadcasts { get; init; }
    public long Gaps { get; init; }
    public double? MinReplyMs { get; init; }
    public double? AverageReplyMs { get; init; }
    public double? MaxReplyMs { get; init; }

    public override string ToString() =>
        $"{Frames} frames: {Requests} requests, {Responses} replies ({Exceptions} exceptions), {NoReply} without reply, " +
        $"{Orphans} unmatched replies, {FramingErrors} framing errors ({ChecksumErrors} CRC/LRC)" +
        (Broadcasts > 0 ? $", {Broadcasts} broadcasts" : "") +
        (LateReplies > 0 ? $", {LateReplies} late replies" : "") +
        (Gaps > 0 ? $", {Gaps} capture gaps" : "") +
        (AverageReplyMs is { } avg ? $"; reply time min {MinReplyMs:0.###} / avg {avg:0.###} / max {MaxReplyMs:0.###} ms" : "");
}

/// <summary>One-line descriptions of requests and responses for logs and grids.</summary>
public static class FrameSummary
{
    public static string DescribeRequest(byte[] pdu)
    {
        ModbusRequest request;
        try { request = ModbusPdu.DecodeRequest(pdu); }
        catch (ModbusFormatException ex) { return $"{FunctionCodeInfo.Describe(pdu[0])}: malformed request ({ex.Message})"; }
        return DescribeRequest(request);
    }

    public static string DescribeRequest(ModbusRequest request)
    {
        var name = Name((byte)request.Function);
        return request switch
        {
            ReadBitsRequest r => $"{name} {r.StartAddress} +{r.Quantity}",
            ReadRegistersRequest r => $"{name} {r.StartAddress} +{r.Quantity}",
            WriteSingleCoilRequest w => $"{name} {w.Address} = {(w.RawValue == 0xFF00 ? "ON" : w.RawValue == 0 ? "OFF" : $"0x{w.RawValue:X4} (invalid)")}",
            WriteSingleRegisterRequest w => $"{name} {w.Address} = {w.Value} (0x{w.Value:X4})",
            WriteMultipleCoilsRequest w => $"{name} {w.StartAddress} +{w.Values.Length}: {Bits(w.Values)}",
            WriteMultipleRegistersRequest w => $"{name} {w.StartAddress} +{w.Values.Length}: {Registers(w.Values)}",
            MaskWriteRegisterRequest m => $"{name} {m.Address} AND 0x{m.AndMask:X4} OR 0x{m.OrMask:X4}",
            ReadWriteMultipleRegistersRequest rw => $"{name} read {rw.ReadStartAddress} +{rw.ReadQuantity}, write {rw.WriteStartAddress} +{rw.WriteValues.Length}",
            ReadFifoQueueRequest q => $"{name} pointer {q.FifoPointerAddress}",
            DiagnosticsRequest d => $"{name} sub 0x{(ushort)d.SubFunction:X4} {d.SubFunction}",
            ReadDeviceIdentificationRequest id => $"{name} {id.ReadCode} from object {id.ObjectId}",
            ReadFileRecordRequest f => $"{name} {f.References.Count} reference(s)",
            WriteFileRecordRequest f => $"{name} {f.Records.Count} record(s)",
            _ => name,
        };
    }

    public static string DescribeResponse(byte[] pdu, byte[]? requestPdu)
    {
        if (FunctionCodeInfo.IsException(pdu[0]))
        {
            var code = pdu.Length > 1 ? pdu[1] : (byte)0;
            return $"Exception {code:X2} {(Enum.IsDefined((ExceptionCode)code) ? ((ExceptionCode)code).ToString() : "unknown code")} to {Name((byte)(pdu[0] & 0x7F))}";
        }
        ModbusRequest? request = null;
        if (requestPdu is not null)
        {
            try { request = ModbusPdu.DecodeRequest(requestPdu); } catch (ModbusFormatException) { }
        }
        ModbusResponse response;
        try { response = ModbusPdu.DecodeResponse(pdu, request); }
        catch (ModbusFormatException ex) { return $"{Name(pdu[0])} reply: malformed ({ex.Message})"; }

        var name = Name(pdu[0]);
        return response switch
        {
            ReadBitsResponse r => $"{name} reply: {Bits(r.Values)}",
            ReadRegistersResponse r => $"{name} reply: {Registers(r.Values)}",
            ReadWriteMultipleRegistersResponse r => $"{name} reply: {Registers(r.Values)}",
            ReadFifoQueueResponse r => $"{name} reply: {r.Values.Length} value(s) {Registers(r.Values)}",
            WriteSingleCoilResponse w => $"{name} reply: {w.Address} = {(w.RawValue == 0xFF00 ? "ON" : "OFF")}",
            WriteSingleRegisterResponse w => $"{name} reply: {w.Address} = {w.Value}",
            WriteMultipleCoilsResponse w => $"{name} reply: {w.StartAddress} +{w.Quantity} written",
            WriteMultipleRegistersResponse w => $"{name} reply: {w.StartAddress} +{w.Quantity} written",
            DiagnosticsResponse d => $"{name} reply: sub 0x{(ushort)d.SubFunction:X4}, data {Convert.ToHexString(d.Data)}",
            ReportServerIdResponse s => $"{name} reply: {s.Data.Length} byte(s)",
            ReadDeviceIdentificationResponse id => $"{name} reply: {id.Objects.Count} object(s)",
            _ => $"{name} reply",
        };
    }

    private static string Name(byte fc) => FunctionCodeInfo.IsPublic(fc) ? $"FC{fc:D2} {(FunctionCode)fc}" : FunctionCodeInfo.Describe(fc);

    private static string Registers(ushort[] values) =>
        values.Length <= 8 ? string.Join(", ", values) : string.Join(", ", values.Take(8)) + $", … ({values.Length})";

    private static string Bits(bool[] values) =>
        string.Concat(values.Take(32).Select(v => v ? '1' : '0')) + (values.Length > 32 ? $"… ({values.Length})" : "");
}

/// <summary>Converts the monotonic transport clock to wall-clock time (µs since the Unix epoch) for records and exports.</summary>
public static class CaptureClock
{
    private static readonly long EpochAtStart = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
    private static readonly long MonotonicAtStart = MonotonicClock.NowUs;

    public static long FromMonotonic(long monotonicUs) => EpochAtStart + (monotonicUs - MonotonicAtStart);

    public static long NowUs => FromMonotonic(MonotonicClock.NowUs);
}

internal static class FaultText
{
    public static string Describe(IReadOnlyList<FaultRule> faults) => string.Join("; ", faults);
}
