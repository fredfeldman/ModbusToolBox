using System.Runtime.InteropServices;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

public enum RtuSplitMode
{
    /// <summary>
    /// Split by content: predict each frame's length from its function code and byte counts, confirm with
    /// the CRC, and resynchronise past noise. Works without reliable timing (USB adapters, RTU over TCP).
    /// t3.5 silences still end a frame when timing is supplied.
    /// </summary>
    Content,
    /// <summary>Split only on t3.5 silence, as [MB-SL] describes. Needs accurate timestamps.</summary>
    Timing,
    /// <summary>
    /// Split by content only: silences never end a frame. For timestamps that come in bursts (USB adapters deliver
    /// one frame in pieces milliseconds apart). Timing, if given, still estimates when each frame started.
    /// </summary>
    ContentOnly,
}

/// <summary>Streaming RTU frame splitter for masters, slaves and bus monitors.</summary>
public sealed class RtuStreamParser : IFrameParser
{
    private readonly SerialTiming? _timing;
    private readonly RtuSplitMode _mode;
    private readonly FrameDirection _expect;
    private readonly List<byte> _buffer = new(ModbusLimits.MaxRtuAduLength * 2);
    private readonly List<byte> _noise = [];
    private long _bufferStartUs;
    private long _noiseStartUs;
    private long _lastByteUs;
    private bool _haveLastByte;
    private FrameIssues _pendingIssues;

    /// <param name="timing">Character timing for gap detection; null when timestamps aren't meaningful.</param>
    /// <param name="expect">Direction the receiver expects (a master expects responses, a slave requests); Unknown for a bus monitor.</param>
    public RtuStreamParser(SerialTiming? timing = null, RtuSplitMode mode = RtuSplitMode.Content, FrameDirection expect = FrameDirection.Unknown)
    {
        if (mode == RtuSplitMode.Timing && timing is null)
            throw new ArgumentException("Timing mode needs SerialTiming.", nameof(timing));
        _timing = timing;
        _mode = mode;
        _expect = expect;
    }

    public IReadOnlyList<FramingEvent> Feed(ReadOnlySpan<byte> data, long timestampUs)
    {
        var events = new List<FramingEvent>();
        if (data.IsEmpty) return events;

        var chunkStartUs = _timing is null ? timestampUs : timestampUs - (long)_timing.TransmitTimeUs(data.Length);
        if (_timing is not null && _mode != RtuSplitMode.ContentOnly && _haveLastByte && (_buffer.Count > 0 || _noise.Count > 0))
        {
            var gap = chunkStartUs - _lastByteUs;
            if (gap >= _timing.T35Us)
                Finalize(events);
            else if (gap > _timing.T15Us && _buffer.Count > 0)
                _pendingIssues |= FrameIssues.InterCharacterGap;
        }

        if (_buffer.Count == 0) _bufferStartUs = chunkStartUs;
        foreach (var b in data) _buffer.Add(b);
        _lastByteUs = timestampUs;
        _haveLastByte = true;

        if (_mode != RtuSplitMode.Timing)
        {
            Extract(events, final: false);
        }
        else if (_buffer.Count > ModbusLimits.MaxRtuAduLength)
        {
            events.Add(new FramingError(FramingErrorKind.TooLong, _buffer.ToArray(),
                $"No t3.5 silence after {_buffer.Count} bytes; an RTU frame is at most {ModbusLimits.MaxRtuAduLength}.", _bufferStartUs));
            ClearBuffer();
        }
        return events;
    }

    /// <summary>Ends the current frame if the line has been silent for t3.5 at <paramref name="nowUs"/>.</summary>
    public IReadOnlyList<FramingEvent> CheckIdle(long nowUs)
    {
        var events = new List<FramingEvent>();
        if (_timing is not null && _mode != RtuSplitMode.ContentOnly && _haveLastByte && (_buffer.Count > 0 || _noise.Count > 0) &&
            nowUs - _lastByteUs >= _timing.T35Us)
            Finalize(events);
        return events;
    }

    public IReadOnlyList<FramingEvent> Flush(long timestampUs)
    {
        var events = new List<FramingEvent>();
        Finalize(events);
        return events;
    }

    public void Reset()
    {
        ClearBuffer();
        _noise.Clear();
        _haveLastByte = false;
    }

    private void Finalize(List<FramingEvent> events)
    {
        if (_mode != RtuSplitMode.Timing)
        {
            Extract(events, final: true);
        }
        else if (_buffer.Count > 0)
        {
            var bytes = _buffer.ToArray();
            if (Crc16.IsValid(bytes) && bytes.Length >= 4)
                EmitFrame(events, bytes.Length);
            else
                AddNoise(bytes.Length);
        }
        FlushNoise(events, endOfFrame: true);
        ClearBuffer();
    }

    private void Extract(List<FramingEvent> events, bool final)
    {
        while (_buffer.Count > 0)
        {
            var span = CollectionsMarshal.AsSpan(_buffer);
            var pdu = span[1..];
            var waiting = false;
            var unknown = false;
            var matched = 0;

            if (_buffer.Count < 4)
            {
                waiting = true;
            }
            else
            {
                foreach (var res in Candidates(pdu))
                {
                    switch (res.Status)
                    {
                        case PduLengthStatus.Known:
                            var total = res.Length + 3;
                            if (span.Length < total) waiting = true;
                            else if (matched == 0 && Crc16.IsValid(span[..total])) matched = total;
                            break;
                        case PduLengthStatus.NeedMore:
                            waiting = true;
                            break;
                        case PduLengthStatus.Unknown:
                            unknown = true;
                            break;
                    }
                }
            }

            if (matched > 0)
            {
                FlushNoise(events, endOfFrame: false);
                EmitFrame(events, matched);
                continue;
            }
            if (waiting && !final) return;

            if (unknown || (final && waiting))
            {
                // Length can't be predicted: accept the shortest CRC-valid prefix.
                var limit = Math.Min(span.Length, ModbusLimits.MaxRtuAduLength);
                var found = 0;
                for (var len = 4; len <= limit; len++)
                    if (Crc16.IsValid(span[..len])) { found = len; break; }
                if (found > 0)
                {
                    FlushNoise(events, endOfFrame: false);
                    EmitFrame(events, found);
                    continue;
                }
                if (!final && span.Length < ModbusLimits.MaxRtuAduLength) return;
            }

            AddNoise(1);
        }
    }

    private IEnumerable<PduLengthResult> Candidates(ReadOnlySpan<byte> pdu)
    {
        var list = new List<PduLengthResult>(2);
        if (_expect != FrameDirection.Response) list.Add(PduLength.ForRequest(pdu));
        if (_expect != FrameDirection.Request) list.Add(PduLength.ForResponse(pdu));
        return list;
    }

    private void EmitFrame(List<FramingEvent> events, int length)
    {
        var raw = _buffer.GetRange(0, length).ToArray();
        var pdu = raw[1..^2];
        var direction = DirectionClassifier.Classify(pdu, _expect, out var ambiguous);
        var issues = _pendingIssues;
        if (ambiguous) issues |= FrameIssues.AmbiguousDirection;
        if (raw[0] > ModbusLimits.MaxUnicastAddress) issues |= FrameIssues.ReservedAddress;
        events.Add(new FrameReceived(new ModbusFrame(FrameFormat.Rtu, raw[0], pdu, raw, _bufferStartUs)
        {
            Direction = direction,
            Issues = issues,
        }));
        Consume(length);
        _pendingIssues = FrameIssues.None;
    }

    private void AddNoise(int count)
    {
        if (_noise.Count == 0) _noiseStartUs = _bufferStartUs;
        _noise.AddRange(_buffer.GetRange(0, count));
        Consume(count);
    }

    private void FlushNoise(List<FramingEvent> events, bool endOfFrame)
    {
        if (_noise.Count == 0) return;
        var bytes = _noise.ToArray();
        _noise.Clear();
        events.Add(DescribeGarbage(bytes, endOfFrame));
    }

    private FramingError DescribeGarbage(byte[] bytes, bool endOfFrame)
    {
        if (bytes.Length >= 2)
        {
            var pdu = bytes.AsSpan(1);
            foreach (var res in Candidates(pdu))
            {
                if (res.Status == PduLengthStatus.Known && res.Length + 3 == bytes.Length)
                {
                    var crc = Crc16.Compute(bytes.AsSpan(0, bytes.Length - 2));
                    return new FramingError(FramingErrorKind.CrcError, bytes,
                        $"CRC mismatch on {FunctionCodeInfo.Describe(bytes[1])} from address {bytes[0]}: frame has {bytes[^2]:X2} {bytes[^1]:X2}, calculated {(byte)crc:X2} {(byte)(crc >> 8):X2}.",
                        _noiseStartUs);
                }
                if (endOfFrame && (res.Status == PduLengthStatus.NeedMore ||
                    (res.Status == PduLengthStatus.Known && res.Length + 3 > bytes.Length)))
                {
                    return new FramingError(FramingErrorKind.Incomplete, bytes,
                        $"Frame for {FunctionCodeInfo.Describe(bytes[1])} ended after {bytes.Length} bytes" +
                        (res.Status == PduLengthStatus.Known ? $"; expected {res.Length + 3}." : "."),
                        _noiseStartUs);
                }
            }
        }
        if (bytes.Length < 4 && endOfFrame)
            return new FramingError(FramingErrorKind.TooShort, bytes, $"{bytes.Length} byte(s) between silences; an RTU frame is at least 4.", _noiseStartUs);
        return new FramingError(FramingErrorKind.Noise, bytes, $"{bytes.Length} byte(s) that don't form a valid RTU frame.", _noiseStartUs);
    }

    private void Consume(int count)
    {
        _buffer.RemoveRange(0, count);
        if (_timing is not null) _bufferStartUs += (long)_timing.TransmitTimeUs(count);
    }

    private void ClearBuffer()
    {
        _buffer.Clear();
        _pendingIssues = FrameIssues.None;
    }
}
