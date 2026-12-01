using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

/// <summary>
/// Streaming ASCII frame splitter [MB-SL] (ASCII framing). A ':' always starts a new frame;
/// CR + line feed ends it. Gaps up to <see cref="InterCharacterTimeoutUs"/> (1 s by default) are allowed.
/// </summary>
public sealed class AsciiStreamParser(FrameDirection expect = FrameDirection.Unknown) : IFrameParser
{
    private readonly List<byte> _chars = new(ModbusLimits.MaxAsciiFrameChars);
    private readonly List<byte> _noise = [];
    private bool _inFrame;
    private bool _sawCr;
    private long _frameStartUs;
    private long _noiseStartUs;
    private long _lastByteUs;

    /// <summary>End-of-frame character after CR; FC 08 sub-function 3 can change it from LF.</summary>
    public byte LineFeed { get; set; } = AsciiAdu.DefaultLineFeed;

    /// <summary>Longest silence allowed inside a frame; 0 disables the check. [MB-SL] default is 1 s.</summary>
    public long InterCharacterTimeoutUs { get; set; } = 1_000_000;

    public IReadOnlyList<FramingEvent> Feed(ReadOnlySpan<byte> data, long timestampUs)
    {
        var events = new List<FramingEvent>();
        if (data.IsEmpty) return events;

        if (_inFrame && InterCharacterTimeoutUs > 0 && timestampUs - _lastByteUs > InterCharacterTimeoutUs)
            AbortFrame(events, FramingErrorKind.Incomplete, "Inter-character timeout inside an ASCII frame.");
        _lastByteUs = timestampUs;

        foreach (var c in data)
        {
            if (c == AsciiAdu.Start)
            {
                if (_inFrame)
                    AbortFrame(events, FramingErrorKind.Incomplete, "New ':' before the previous frame ended.");
                FlushNoise(events);
                _inFrame = true;
                _sawCr = false;
                _chars.Clear();
                _frameStartUs = timestampUs;
            }
            else if (!_inFrame)
            {
                if (_noise.Count == 0) _noiseStartUs = timestampUs;
                _noise.Add(c);
                if (_noise.Count >= ModbusLimits.MaxAsciiFrameChars) FlushNoise(events);
            }
            else if (!_sawCr)
            {
                if (c == AsciiAdu.CarriageReturn)
                {
                    _sawCr = true;
                }
                else
                {
                    _chars.Add(c);
                    if (_chars.Count + 3 > ModbusLimits.MaxAsciiFrameChars)
                        AbortFrame(events, FramingErrorKind.TooLong, $"ASCII frame longer than {ModbusLimits.MaxAsciiFrameChars} characters.");
                }
            }
            else if (c == LineFeed)
            {
                Complete(events);
            }
            else
            {
                _chars.Add(AsciiAdu.CarriageReturn);
                _chars.Add(c);
                AbortFrame(events, FramingErrorKind.InvalidCharacter, $"Expected line feed 0x{LineFeed:X2} after CR, got 0x{c:X2}.");
            }
        }
        return events;
    }

    public IReadOnlyList<FramingEvent> Flush(long timestampUs)
    {
        var events = new List<FramingEvent>();
        if (_inFrame) AbortFrame(events, FramingErrorKind.Incomplete, "Stream ended inside an ASCII frame.");
        FlushNoise(events);
        return events;
    }

    public void Reset()
    {
        _chars.Clear();
        _noise.Clear();
        _inFrame = false;
        _sawCr = false;
    }

    private void Complete(List<FramingEvent> events)
    {
        var raw = RawFrame(withEnd: true);
        var decoded = AsciiAdu.TryDecodeHex(_chars.ToArray(), out var lowercase, out var error);
        _inFrame = false;
        _sawCr = false;
        if (decoded is not { } d)
        {
            var kind = error!.StartsWith("LRC", StringComparison.Ordinal) ? FramingErrorKind.LrcError
                : error.StartsWith("Frame holds", StringComparison.Ordinal) ? FramingErrorKind.TooShort
                : FramingErrorKind.InvalidCharacter;
            events.Add(new FramingError(kind, raw, error, _frameStartUs));
            return;
        }

        var direction = DirectionClassifier.Classify(d.Pdu, expect, out var ambiguous);
        var issues = FrameIssues.None;
        if (lowercase) issues |= FrameIssues.LowercaseHex;
        if (ambiguous) issues |= FrameIssues.AmbiguousDirection;
        if (d.Address > ModbusLimits.MaxUnicastAddress) issues |= FrameIssues.ReservedAddress;
        events.Add(new FrameReceived(new ModbusFrame(FrameFormat.Ascii, d.Address, d.Pdu, raw, _frameStartUs)
        {
            Direction = direction,
            Issues = issues,
        }));
    }

    private void AbortFrame(List<FramingEvent> events, FramingErrorKind kind, string message)
    {
        events.Add(new FramingError(kind, RawFrame(withEnd: false), message, _frameStartUs));
        _inFrame = false;
        _sawCr = false;
        _chars.Clear();
    }

    private byte[] RawFrame(bool withEnd)
    {
        var raw = new List<byte>(_chars.Count + 3) { AsciiAdu.Start };
        raw.AddRange(_chars);
        if (withEnd) { raw.Add(AsciiAdu.CarriageReturn); raw.Add(LineFeed); }
        else if (_sawCr) raw.Add(AsciiAdu.CarriageReturn);
        return raw.ToArray();
    }

    private void FlushNoise(List<FramingEvent> events)
    {
        if (_noise.Count == 0) return;
        events.Add(new FramingError(FramingErrorKind.Noise, _noise.ToArray(), $"{_noise.Count} character(s) outside any ASCII frame.", _noiseStartUs));
        _noise.Clear();
    }
}
