using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

/// <summary>
/// Splits a Modbus TCP byte stream into ADUs using the MBAP Length field [MB-TCP]. A TCP stream can
/// carry several ADUs in one segment or one ADU across several segments.
/// A Length outside 2–254 means the stream is out of step and can't be recovered, so the buffer is dropped.
/// </summary>
public sealed class MbapStreamParser(FrameDirection expect = FrameDirection.Unknown) : IFrameParser
{
    private const int MinLength = 2;                               // Unit ID + function code
    private const int MaxLength = ModbusLimits.MaxPduLength + 1;   // Unit ID + PDU
    private readonly List<byte> _buffer = new(ModbusLimits.MaxTcpAduLength * 2);
    private long _bufferStartUs;

    public IReadOnlyList<FramingEvent> Feed(ReadOnlySpan<byte> data, long timestampUs)
    {
        var events = new List<FramingEvent>();
        if (_buffer.Count == 0) _bufferStartUs = timestampUs;
        foreach (var b in data) _buffer.Add(b);

        while (_buffer.Count >= MbapHeader.Size)
        {
            var header = MbapHeader.Read(_buffer.GetRange(0, MbapHeader.Size).ToArray());
            if (header.Length is < MinLength or > MaxLength)
            {
                events.Add(new FramingError(FramingErrorKind.BadMbapLength, _buffer.ToArray(),
                    $"MBAP Length {header.Length} is outside {MinLength}–{MaxLength}; stream is out of step, {_buffer.Count} byte(s) dropped.", _bufferStartUs));
                _buffer.Clear();
                break;
            }

            var total = MbapHeader.Size - 1 + header.Length;
            if (_buffer.Count < total) break;

            var raw = _buffer.GetRange(0, total).ToArray();
            _buffer.RemoveRange(0, total);
            var start = _bufferStartUs;
            _bufferStartUs = timestampUs;

            if (header.ProtocolId != MbapHeader.ModbusProtocolId)
            {
                events.Add(new FramingError(FramingErrorKind.NonModbusProtocolId, raw,
                    $"Protocol ID {header.ProtocolId} is not Modbus (0) [MB-TCP].", start));
                continue;
            }

            var pdu = raw[MbapHeader.Size..];
            var direction = DirectionClassifier.Classify(pdu, expect, out var ambiguous);
            events.Add(new FrameReceived(new ModbusFrame(FrameFormat.Tcp, header.UnitId, pdu, raw, start)
            {
                TransactionId = header.TransactionId,
                Direction = direction,
                Issues = ambiguous ? FrameIssues.AmbiguousDirection : FrameIssues.None,
            }));
        }
        return events;
    }

    public IReadOnlyList<FramingEvent> Flush(long timestampUs)
    {
        var events = new List<FramingEvent>();
        if (_buffer.Count > 0)
        {
            events.Add(new FramingError(FramingErrorKind.Incomplete, _buffer.ToArray(),
                $"Stream ended with {_buffer.Count} byte(s) of an incomplete ADU.", _bufferStartUs));
            _buffer.Clear();
        }
        return events;
    }

    public void Reset() => _buffer.Clear();
}
