using System.Globalization;
using System.Net;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Engine.Monitoring;

public sealed record MonitorOptions
{
    /// <summary>Framing on serial links: RTU or ASCII [MB-SL].</summary>
    public FrameFormat SerialFormat { get; init; } = FrameFormat.Rtu;

    /// <summary>Serial character timing: splits RTU frames on t3.5 silences and measures gaps. Null without timing.</summary>
    public SerialTiming? Timing { get; init; }

    /// <summary>
    /// Report t1.5/t3.5 violations [MB-SL]. Only meaningful with a low-latency interface: USB adapters deliver
    /// bytes in bursts (often 1–16 ms apart), which looks like gaps that weren't on the wire (PLAN.md §6).
    /// </summary>
    public bool TimestampsReliable { get; init; }

    /// <summary>A request with no reply after this long is reported as unanswered.</summary>
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Oldest records are dropped beyond this many.</summary>
    public int MaxRecords { get; init; } = 1_000_000;
}

/// <summary>
/// Passive bus monitor (PLAN.md §3.4). Splits byte streams into frames, pairs each request with its
/// response (by address and function code on serial links [MB-SL], by transaction ID on TCP [MB-TCP]),
/// measures reply times and flags problems: CRC/LRC errors, unanswered requests, replies nobody asked for,
/// replies to broadcasts, replies to an earlier request (a master that gave up too soon, or two masters),
/// and timing violations. Thread-safe; events are raised on the caller's thread.
/// </summary>
public sealed class BusMonitor(MonitorOptions? options = null)
{
    private readonly object _gate = new();
    private readonly List<MonitorRecord> _records = [];
    private readonly Dictionary<string, Conversation> _conversations = [];
    private long _sequence;
    private long _frames, _requests, _responses, _exceptions, _noReply, _late, _orphans, _framingErrors, _checksumErrors, _broadcasts, _gaps;
    private double _replySum;
    private long _replyCount;
    private double? _replyMin, _replyMax;

    public MonitorOptions Options { get; } = options ?? new MonitorOptions();

    public event Action<MonitorRecord>? RecordAdded;
    public event Action<MonitorRecord>? RecordUpdated;

    public IReadOnlyList<MonitorRecord> Records
    {
        get { lock (_gate) return _records.ToArray(); }
    }

    public MonitorStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new MonitorStatistics
                {
                    Frames = _frames, Requests = _requests, Responses = _responses, Exceptions = _exceptions,
                    NoReply = _noReply, LateReplies = _late, Orphans = _orphans, FramingErrors = _framingErrors,
                    ChecksumErrors = _checksumErrors, Broadcasts = _broadcasts, Gaps = _gaps,
                    MinReplyMs = _replyMin, MaxReplyMs = _replyMax,
                    AverageReplyMs = _replyCount > 0 ? _replySum / _replyCount : null,
                };
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            _conversations.Clear();
            _frames = _requests = _responses = _exceptions = _noReply = _late = _orphans = _framingErrors = _checksumErrors = _broadcasts = _gaps = 0;
            _replySum = 0;
            _replyCount = 0;
            _replyMin = _replyMax = null;
        }
    }

    // ---------------- conversations ----------------

    /// <summary>
    /// Requests and replies that belong together: one serial line, one TCP connection, or one proxied link.
    /// Serial lines have one outstanding request at a time; TCP can have several, told apart by transaction ID.
    /// </summary>
    private sealed class Conversation(string key, bool multiplexed)
    {
        public readonly string Key = key;
        public readonly bool Multiplexed = multiplexed;
        public readonly List<MonitorRecord> Outstanding = [];
        public readonly List<(MonitorRecord Request, bool Superseded)> Unanswered = [];
        public IFrameParser? Parser;
        public IFrameParser? ClientParser;
        public IFrameParser? ServerParser;
        public long? LastFrameEndUs;
        public IPEndPoint? Client;
        public IPEndPoint? Server;
    }

    private Conversation Get(string key, bool multiplexed)
    {
        if (!_conversations.TryGetValue(key, out var c))
            _conversations[key] = c = new Conversation(key, multiplexed);
        return c;
    }

    // ---------------- serial lines ----------------

    /// <summary>Bytes seen on a serial line (both directions mixed, as on a passive RS-485 tap).</summary>
    public void FeedSerial(string link, ReadOnlySpan<byte> data, long timestampUs) =>
        FeedSerialAs(link, Options.SerialFormat, data, timestampUs);

    /// <summary>Like <see cref="FeedSerial"/> with the framing given per link (files can hold RTU and ASCII lines).</summary>
    public void FeedSerialAs(string link, FrameFormat format, ReadOnlySpan<byte> data, long timestampUs)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            var conv = Get(link, multiplexed: false);
            conv.Parser ??= NewSerialParser(format);
            CheckTimeouts(timestampUs, pending);
            foreach (var ev in conv.Parser.Feed(data, timestampUs)) HandleSerialEvent(conv, link, ev, pending);
        }
        Raise(pending);
    }

    /// <summary>Call while the line is quiet: ends a frame after t3.5 of silence and reports unanswered requests.</summary>
    public void CheckIdle(long nowUs)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            foreach (var conv in _conversations.Values)
                if (conv.Parser is RtuStreamParser rtu)
                    foreach (var ev in rtu.CheckIdle(nowUs)) HandleSerialEvent(conv, conv.Key, ev, pending);
            CheckTimeouts(nowUs, pending);
        }
        Raise(pending);
    }

    /// <summary>End of input: completes partial frames and closes out every outstanding request.</summary>
    public void Flush(long nowUs)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            foreach (var conv in _conversations.Values.ToArray())
            {
                if (conv.Parser is { } p)
                    foreach (var ev in p.Flush(nowUs)) HandleSerialEvent(conv, conv.Key, ev, pending);
                foreach (var (parser, fromClient) in new[] { (conv.ClientParser, true), (conv.ServerParser, false) })
                    if (parser is not null)
                        foreach (var ev in parser.Flush(nowUs)) HandleStreamEvent(conv, fromClient, ev, false, pending);
                ExpireAll(conv, "No reply before the end of the capture.", nowUs, pending);
            }
        }
        Raise(pending);
    }

    // Silences only end frames when timestamps are trustworthy. A USB adapter can deliver one frame in two bursts
    // milliseconds apart, which would look like a t3.5 gap and cut the frame in two; content splitting (length
    // prediction + CRC) gets those right. Timing is still used for reply times and gap figures.
    private IFrameParser NewSerialParser(FrameFormat format) => format == FrameFormat.Ascii
        ? new AsciiStreamParser()
        : new RtuStreamParser(Options.Timing, Options.TimestampsReliable || Options.Timing is null ? RtuSplitMode.Content : RtuSplitMode.ContentOnly);

    private void HandleSerialEvent(Conversation conv, string link, FramingEvent ev, List<Action> pending)
    {
        long? gap = conv.LastFrameEndUs is { } last ? ev.TimestampUs - last : null;
        if (ev is FrameReceived { Frame: var frame })
        {
            var rec = AddFrameLocked(conv, link, frame, frame.Direction, null, null, false, gap, pending);
            if (Options.TimestampsReliable && Options.Timing is { } t)
            {
                if (frame.Issues.HasFlag(FrameIssues.InterCharacterGap))
                    rec.AddIssue($"Silence longer than t1.5 ({t.T15Us:0} µs) inside the frame; [MB-SL] says the receiver must discard it.");
                if (gap is { } g && g >= 0 && g < t.T35Us * 0.9)
                    rec.AddIssue($"Only {g} µs of silence before this frame; [MB-SL] needs at least t3.5 = {t.T35Us:0} µs between frames.");
            }
            conv.LastFrameEndUs = frame.TimestampUs + (long)(Options.Timing?.TransmitTimeUs(frame.Raw.Length) ?? 0);
        }
        else if (ev is FramingError err)
        {
            AddErrorLocked(conv, link, err, conv.Parser is AsciiStreamParser ? FrameFormat.Ascii : FrameFormat.Rtu, null, null, false, pending);
            conv.LastFrameEndUs = err.TimestampUs + (long)(Options.Timing?.TransmitTimeUs(err.Bytes.Length) ?? 0);
        }
    }

    // ---------------- TCP streams ----------------

    private static string Key(TcpConnectionId id) => id.ToString();

    /// <summary>Reassembled TCP payload from a Modbus connection.</summary>
    public void FeedTcp(TcpConnectionId id, bool fromClient, ReadOnlySpan<byte> data, long timestampUs, bool fromCapturedPacket = true)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            var conv = TcpConversation(id);
            CheckTimeouts(timestampUs, pending);
            var parser = fromClient
                ? conv.ClientParser ??= new MbapStreamParser(FrameDirection.Request)
                : conv.ServerParser ??= new MbapStreamParser(FrameDirection.Response);
            foreach (var ev in parser.Feed(data, timestampUs)) HandleStreamEvent(conv, fromClient, ev, fromCapturedPacket, pending);
        }
        Raise(pending);
    }

    private Conversation TcpConversation(TcpConnectionId id)
    {
        var conv = Get(Key(id), multiplexed: true);
        conv.Client ??= id.Client;
        conv.Server ??= id.Server;
        return conv;
    }

    /// <summary>One Modbus/UDP datagram (MBAP framing, one ADU per datagram).</summary>
    public void FeedDatagram(IPEndPoint source, IPEndPoint destination, bool toServer, ReadOnlySpan<byte> payload, long timestampUs, bool fromCapturedPacket = true)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            var id = toServer ? new TcpConnectionId(source, destination) : new TcpConnectionId(destination, source);
            var conv = Get("UDP " + Key(id), multiplexed: true);
            conv.Client ??= id.Client;
            conv.Server ??= id.Server;
            CheckTimeouts(timestampUs, pending);
            var parser = new MbapStreamParser(toServer ? FrameDirection.Request : FrameDirection.Response);
            var events = parser.Feed(payload, timestampUs).Concat(parser.Flush(timestampUs));
            foreach (var ev in events) HandleStreamEvent(conv, toServer, ev, fromCapturedPacket, pending);
        }
        Raise(pending);
    }

    private void HandleStreamEvent(Conversation conv, bool fromClient, FramingEvent ev, bool fromPacket, List<Action> pending)
    {
        var src = fromClient ? conv.Client : conv.Server;
        var dst = fromClient ? conv.Server : conv.Client;
        var link = $"{src} → {dst}";
        if (ev is FrameReceived { Frame: var frame })
            AddFrameLocked(conv, link, frame, fromClient ? FrameDirection.Request : FrameDirection.Response, src, dst, fromPacket, null, pending);
        else if (ev is FramingError err)
            AddErrorLocked(conv, link, err, FrameFormat.Tcp, src, dst, fromPacket, pending);
    }

    public void TcpOpened(TcpConnectionId id, long timestampUs, bool fromCapturedPacket = true) =>
        AddEvent(Key(id), $"Connection opened {id}", timestampUs, id.Client, id.Server, fromCapturedPacket);

    public void TcpClosed(TcpConnectionId id, string reason, long timestampUs, bool fromCapturedPacket = true)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            if (_conversations.TryGetValue(Key(id), out var conv))
            {
                foreach (var (parser, fromClient) in new[] { (conv.ClientParser, true), (conv.ServerParser, false) })
                    if (parser is not null)
                        foreach (var ev in parser.Flush(timestampUs)) HandleStreamEvent(conv, fromClient, ev, fromCapturedPacket, pending);
                ExpireAll(conv, $"No reply before the connection was {reason}.", timestampUs, pending);
                _conversations.Remove(Key(id));
            }
            var rec = NewRecord(Key(id), MonitorRecordKind.Event, timestampUs).Build($"Connection {reason} ({id})", id.Client, id.Server, fromCapturedPacket);
            Store(rec, pending);
        }
        Raise(pending);
    }

    /// <summary>The capture missed bytes of a TCP stream; frames around the gap can't be trusted.</summary>
    public void TcpGap(TcpConnectionId id, bool fromClient, long missingBytes, long timestampUs, bool fromCapturedPacket = true)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            _gaps++;
            var conv = TcpConversation(id);
            // The parser for that direction is out of step after a gap.
            if (fromClient) conv.ClientParser?.Reset(); else conv.ServerParser?.Reset();
            var rec = NewRecord(Key(id), MonitorRecordKind.Event, timestampUs).Build($"{missingBytes} byte(s) from the {(fromClient ? "client" : "server")} weren't captured", id.Client, id.Server, fromCapturedPacket);
            rec.AddIssue("Capture gap: packets were lost (capture overload, or the capture started mid-transfer).");
            Store(rec, pending);
        }
        Raise(pending);
    }

    // ---------------- frames from other components (proxy) ----------------

    /// <summary>
    /// Adds a frame whose direction is already known, e.g. from the proxy. Frames with the same
    /// <paramref name="conversation"/> are paired with each other.
    /// </summary>
    public MonitorRecord AddFrame(string conversation, string link, ModbusFrame frame, FrameDirection direction,
        bool multiplexed, IPEndPoint? source = null, IPEndPoint? destination = null)
    {
        var pending = new List<Action>();
        MonitorRecord rec;
        lock (_gate)
        {
            var conv = Get(conversation, multiplexed);
            CheckTimeouts(frame.TimestampUs, pending);
            rec = AddFrameLocked(conv, link, frame, direction, source, destination, false, null, pending);
        }
        Raise(pending);
        return rec;
    }

    public MonitorRecord AddFramingError(string conversation, string link, FramingError error, FrameFormat format,
        IPEndPoint? source = null, IPEndPoint? destination = null)
    {
        var pending = new List<Action>();
        MonitorRecord rec;
        lock (_gate) rec = AddErrorLocked(Get(conversation, false), link, error, format, source, destination, false, pending);
        Raise(pending);
        return rec;
    }

    public MonitorRecord AddEvent(string link, string text, long timestampUs, IPEndPoint? source = null, IPEndPoint? destination = null, bool fromCapturedPacket = false)
    {
        var pending = new List<Action>();
        MonitorRecord rec;
        lock (_gate)
        {
            rec = NewRecord(link, MonitorRecordKind.Event, timestampUs).Build(text, source, destination, fromCapturedPacket);
            Store(rec, pending);
        }
        Raise(pending);
        return rec;
    }

    /// <summary>Adds an issue to an existing record (e.g. the proxy noting an injected fault).</summary>
    public void AddIssue(MonitorRecord record, string issue)
    {
        record.AddIssue(issue);
        RecordUpdated?.Invoke(record);
    }

    /// <summary>Marks a request as unanswered now (the proxy knows when the device didn't reply).</summary>
    public void ExpireRequest(string conversation, MonitorRecord request, string reason, long timestampUs)
    {
        var pending = new List<Action>();
        lock (_gate)
        {
            if (_conversations.TryGetValue(conversation, out var conv) && conv.Outstanding.Remove(request))
                Expire(conv, request, reason, superseded: false, timestampUs, pending);
        }
        Raise(pending);
    }

    // ---------------- core ----------------

    private MonitorRecord AddFrameLocked(Conversation conv, string link, ModbusFrame frame, FrameDirection direction,
        IPEndPoint? src, IPEndPoint? dst, bool fromPacket, long? gapBefore, List<Action> pending)
    {
        var fc = (byte)(frame.FunctionCode & 0x7F);
        if (direction == FrameDirection.Unknown)
        {
            // Ambiguous (FC 05/06/08 echoes) or unknown function: it's a reply if it answers what's outstanding.
            direction = conv.Outstanding.Any(r => r.UnitId == frame.UnitId && (r.FunctionCode & 0x7F) == fc)
                ? FrameDirection.Response
                : FrameDirection.Request;
        }

        _frames++;
        var serialFraming = frame.Format != FrameFormat.Tcp;
        if (direction == FrameDirection.Request)
        {
            _requests++;
            var broadcast = serialFraming && frame.UnitId == ModbusLimits.BroadcastAddress;
            var listenOnly = fc == (byte)Protocol.FunctionCode.Diagnostics && frame.Pdu.Length >= 3 && frame.Pdu[1] == 0 && frame.Pdu[2] == 4;
            var summary = FrameSummary.DescribeRequest(frame.Pdu);
            if (broadcast) { _broadcasts++; summary = "Broadcast: " + summary + " (no reply expected [MB-SL])"; }
            if (listenOnly) summary += " (no reply expected [MB-SL])";

            var rec = NewFrameRecord(link, frame, direction, summary, src, dst, fromPacket, gapBefore);
            if (!conv.Multiplexed)
            {
                foreach (var old in conv.Outstanding.ToArray())
                {
                    conv.Outstanding.Remove(old);
                    Expire(conv, old, $"No reply before the next request (#{rec.Sequence}).", superseded: true, frame.TimestampUs, pending);
                }
            }
            else if (frame.TransactionId is { } tid && conv.Outstanding.FirstOrDefault(r => r.TransactionId == tid) is { } dup)
            {
                conv.Outstanding.Remove(dup);
                rec.AddIssue($"Transaction ID {tid} reused while request #{dup.Sequence} is still unanswered [MB-TCP].");
                Expire(conv, dup, $"No reply before transaction ID {tid} was reused by #{rec.Sequence}.", superseded: true, frame.TimestampUs, pending);
            }
            if (frame.Issues.HasFlag(FrameIssues.ReservedAddress))
                rec.AddIssue($"Address {frame.UnitId} is reserved; [MB-SL] slave addresses are 1–247.");
            if (frame.Issues.HasFlag(FrameIssues.LowercaseHex))
                rec.AddIssue("Lowercase hex digits; [MB-SL] ASCII mode uses uppercase.");
            if (!broadcast && !listenOnly) conv.Outstanding.Add(rec);
            Store(rec, pending);
            return rec;
        }

        // Response
        _responses++;
        if (FunctionCodeInfo.IsException(frame.FunctionCode)) _exceptions++;

        MonitorRecord? request = null;
        string? pairingIssue = null;
        if (conv.Multiplexed && frame.TransactionId is { } rtid)
        {
            request = conv.Outstanding.FirstOrDefault(r => r.TransactionId == rtid);
            if (request is not null && (request.UnitId != frame.UnitId || (request.FunctionCode & 0x7F) != fc))
                pairingIssue = $"Transaction ID {rtid} matches request #{request.Sequence}, but it was for unit {request.UnitId} FC {request.FunctionCode:D2}.";
        }
        request ??= conv.Outstanding.FirstOrDefault(r => r.UnitId == frame.UnitId && (r.FunctionCode & 0x7F) == fc &&
                                                       (!conv.Multiplexed || r.TransactionId is null || frame.TransactionId is null));
        if (request is not null)
        {
            conv.Outstanding.Remove(request);
        }
        else
        {
            var match = conv.Unanswered.FindLastIndex(u => u.Request.UnitId == frame.UnitId && (u.Request.FunctionCode & 0x7F) == fc &&
                (frame.TransactionId is null || u.Request.TransactionId is null || u.Request.TransactionId == frame.TransactionId));
            if (match >= 0)
            {
                var (req, superseded) = conv.Unanswered[match];
                conv.Unanswered.RemoveAt(match);
                request = req;
                _noReply--;
                _late++;
                req.RemoveIssue(i => i.StartsWith("No reply", StringComparison.Ordinal));
                pairingIssue = superseded
                    ? $"Reply to request #{req.Sequence}, which the master had already given up on: the master's timeout is too short, or two masters share the bus."
                    : $"Late reply: arrived after the {Options.ReplyTimeout.TotalMilliseconds:0} ms reply timeout.";
            }
        }

        var reqPdu = request?.Frame?.Pdu;
        var rec2 = NewFrameRecord(link, frame, FrameDirection.Response, FrameSummary.DescribeResponse(frame.Pdu, reqPdu), src, dst, fromPacket, gapBefore);
        if (request is not null)
        {
            var startUs = request.TimestampUs;
            if (serialFraming && Options.Timing is { } t) startUs += (long)t.TransmitTimeUs(request.Bytes.Length);
            var ms = (frame.TimestampUs - startUs) / 1000.0;
            rec2.ReplyTimeMs = ms;
            rec2.PairedSequence = request.Sequence;
            request.PairedSequence = rec2.Sequence;
            if (pairingIssue is not null) { rec2.AddIssue(pairingIssue); request.AddIssue(pairingIssue); }
            _replySum += ms;
            _replyCount++;
            _replyMin = _replyMin is { } mn ? Math.Min(mn, ms) : ms;
            _replyMax = _replyMax is { } mx ? Math.Max(mx, ms) : ms;
            pending.Add(() => RecordUpdated?.Invoke(request));
        }
        else
        {
            _orphans++;
            if (serialFraming && frame.UnitId == ModbusLimits.BroadcastAddress)
                rec2.AddIssue("Reply from address 0: slaves must never answer a broadcast [MB-SL].");
            else if (conv.Outstanding.FirstOrDefault() is { } waiting)
                rec2.AddIssue($"Reply doesn't match the outstanding request #{waiting.Sequence} (unit {waiting.UnitId}, FC {waiting.FunctionCode:D2}).");
            else
                rec2.AddIssue("Reply without a matching request (the request wasn't seen, or the device answered twice).");
        }
        if (frame.Issues.HasFlag(FrameIssues.LowercaseHex))
            rec2.AddIssue("Lowercase hex digits; [MB-SL] ASCII mode uses uppercase.");
        Store(rec2, pending);
        return rec2;
    }

    private MonitorRecord AddErrorLocked(Conversation conv, string link, FramingError err, FrameFormat format,
        IPEndPoint? src, IPEndPoint? dst, bool fromPacket, List<Action> pending)
    {
        _framingErrors++;
        if (err.Kind is FramingErrorKind.CrcError or FramingErrorKind.LrcError) _checksumErrors++;
        var rec = new MonitorRecord
        {
            Sequence = ++_sequence,
            TimestampUs = err.TimestampUs,
            Link = link,
            Kind = MonitorRecordKind.FramingError,
            Format = format,
            Bytes = err.Bytes,
            ErrorKind = err.Kind,
            Summary = $"{err.Kind}: {err.Message}",
            Source = src,
            Destination = dst,
            FromCapturedPacket = fromPacket,
        };
        if (!conv.Multiplexed && conv.Outstanding.FirstOrDefault() is { } waiting)
            rec.AddIssue($"Garbled data while waiting for the reply to #{waiting.Sequence}: line noise, a collision (two devices sending at once), or wrong baud rate/parity.");
        Store(rec, pending);
        return rec;
    }

    private MonitorRecord NewFrameRecord(string link, ModbusFrame frame, FrameDirection direction, string summary,
        IPEndPoint? src, IPEndPoint? dst, bool fromPacket, long? gapBefore) => new()
    {
        Sequence = ++_sequence,
        TimestampUs = frame.TimestampUs,
        Link = link,
        Kind = MonitorRecordKind.Frame,
        Format = frame.Format,
        Direction = direction,
        Bytes = frame.Raw,
        Frame = frame,
        Summary = summary,
        Source = src,
        Destination = dst,
        FromCapturedPacket = fromPacket,
        GapBeforeUs = gapBefore,
    };

    private RecordDraft NewRecord(string link, MonitorRecordKind kind, long timestampUs) => new(this, link, kind, timestampUs);

    /// <summary>Small builder so event records read naturally: <c>NewRecord(...).Build(...)</c>.</summary>
    private readonly record struct RecordDraft(BusMonitor Owner, string Link, MonitorRecordKind Kind, long TimestampUs)
    {
        public MonitorRecord Build(string summary, IPEndPoint? src, IPEndPoint? dst, bool fromPacket) => new()
        {
            Sequence = ++Owner._sequence,
            TimestampUs = TimestampUs,
            Link = Link,
            Kind = Kind,
            Summary = summary,
            Source = src,
            Destination = dst,
            FromCapturedPacket = fromPacket,
        };
    }

    private void CheckTimeouts(long nowUs, List<Action> pending)
    {
        var limit = (long)Options.ReplyTimeout.TotalMicroseconds;
        foreach (var conv in _conversations.Values)
        {
            foreach (var req in conv.Outstanding.ToArray())
            {
                if (nowUs - req.TimestampUs <= limit) continue;
                conv.Outstanding.Remove(req);
                Expire(conv, req, $"No reply within the {Options.ReplyTimeout.TotalMilliseconds:0} ms reply timeout.", superseded: false, nowUs, pending);
            }
        }
    }

    private void ExpireAll(Conversation conv, string reason, long nowUs, List<Action> pending)
    {
        foreach (var req in conv.Outstanding.ToArray())
        {
            conv.Outstanding.Remove(req);
            Expire(conv, req, reason, superseded: false, nowUs, pending);
        }
    }

    private void Expire(Conversation conv, MonitorRecord request, string reason, bool superseded, long nowUs, List<Action> pending)
    {
        _noReply++;
        request.AddIssue(reason);
        conv.Unanswered.Add((request, superseded));
        if (conv.Unanswered.Count > 16) conv.Unanswered.RemoveAt(0);
        pending.Add(() => RecordUpdated?.Invoke(request));
    }

    private void Store(MonitorRecord rec, List<Action> pending)
    {
        _records.Add(rec);
        if (_records.Count > Options.MaxRecords) _records.RemoveRange(0, _records.Count - Options.MaxRecords);
        pending.Add(() => RecordAdded?.Invoke(rec));
    }

    private static void Raise(List<Action> pending)
    {
        foreach (var a in pending) a();
    }

    // ---------------- running a serial sniffer ----------------

    /// <summary>
    /// Listens on a receive-only link (an RS-485 tap) until cancelled or the link closes. Never transmits.
    /// </summary>
    public async Task RunSerialAsync(IModbusTransport link, CancellationToken ct = default)
    {
        if (!link.IsOpen) await link.OpenAsync(ct).ConfigureAwait(false);
        var name = link is SerialTransport s ? s.Settings.PortName : link.Description;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromMilliseconds(20));
                try
                {
                    var chunk = await link.ReceiveAsync(idle.Token).ConfigureAwait(false);
                    FeedSerial(name, chunk.Data, CaptureClock.FromMonotonic(chunk.TimestampUs));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    CheckIdle(CaptureClock.NowUs);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (TransportClosedException ex)
        {
            AddEvent(name, ex.Message, CaptureClock.NowUs);
        }
        finally
        {
            Flush(CaptureClock.NowUs);
        }
    }
}
