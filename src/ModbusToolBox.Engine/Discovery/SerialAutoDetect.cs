using System.IO.Ports;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Discovery;

/// <summary>One combination of line settings and framing to try.</summary>
public sealed record SerialCandidate(int BaudRate, Parity Parity, int DataBits, StopBits StopBits, FramingMode Framing)
{
    public SerialSettings ToSettings(string portName) => new(portName, BaudRate, Parity, DataBits, StopBits);

    /// <summary>E.g. "19200 8E1 RTU".</summary>
    public override string ToString() =>
        $"{BaudRate} {DataBits}{Parity.ToString()[0]}{(StopBits == StopBits.Two ? 2 : 1)} {(Framing == FramingMode.Ascii ? "ASCII" : "RTU")}";
}

public sealed record AutoDetectAttempt(SerialCandidate Candidate, UnitScanResult Result);

public sealed record AutoDetectResult(SerialCandidate? Settings, byte? Unit, IReadOnlyList<AutoDetectAttempt> Attempts, IReadOnlyList<string> Notes)
{
    public bool Found => Settings is not null;
}

/// <summary>
/// Serial settings auto-detect (PLAN.md §3.6): tries baud rates, parity and RTU/ASCII until a device answers. The
/// common settings come first: 8E1 RTU is the [MB-SL] default, 7E1 the usual ASCII setting. With no parity, two stop
/// bits are sent as [MB-SL] requires; devices set to one stop bit still read them correctly.
/// </summary>
public static class SerialAutoDetect
{
    /// <summary>Most common first; 19200 is the [MB-SL] default.</summary>
    public static IReadOnlyList<int> CommonBaudRates { get; } = [19200, 9600, 38400, 57600, 115200, 4800, 2400, 1200];

    public static IReadOnlyList<SerialCandidate> Candidates(IEnumerable<int>? baudRates = null, bool rtu = true, bool ascii = true)
    {
        var bauds = (baudRates ?? CommonBaudRates).Distinct().ToList();
        var list = new List<SerialCandidate>();
        if (rtu)
            foreach (var b in bauds)
            {
                list.Add(new(b, Parity.Even, 8, StopBits.One, FramingMode.Rtu));
                list.Add(new(b, Parity.None, 8, StopBits.Two, FramingMode.Rtu));
                list.Add(new(b, Parity.Odd, 8, StopBits.One, FramingMode.Rtu));
            }
        if (ascii)
            foreach (var b in bauds)
            {
                list.Add(new(b, Parity.Even, 7, StopBits.One, FramingMode.Ascii));
                list.Add(new(b, Parity.None, 7, StopBits.Two, FramingMode.Ascii));
                list.Add(new(b, Parity.Odd, 7, StopBits.One, FramingMode.Ascii));
            }
        return list;
    }

    /// <summary>Long enough for a short reply at this baud rate, plus device turnaround.</summary>
    public static TimeSpan TimeoutFor(SerialCandidate c, TimeSpan turnaround)
    {
        var timing = SerialTiming.ForBaudRate(c.BaudRate, 1 + c.DataBits + (c.Parity == Parity.None ? 0 : 1) + (c.StopBits == StopBits.Two ? 2 : 1));
        // Request (≤ 17 characters as ASCII) + reply (≤ 17) at this speed.
        return turnaround + TimeSpan.FromMicroseconds(timing.TransmitTimeUs(40));
    }

    /// <param name="open">Makes the link for a candidate (a <see cref="SerialTransport"/>; tests substitute their own).</param>
    /// <param name="units">Addresses to try at each setting. With several, the first that answers ends the search.</param>
    /// <param name="turnaround">How long a device may take to start replying.</param>
    public static async Task<AutoDetectResult> DetectAsync(Func<SerialCandidate, IModbusTransport> open, IReadOnlyList<byte> units,
        IReadOnlyList<SerialCandidate>? candidates = null, TimeSpan? turnaround = null, IReadOnlyList<ModbusRequest>? probes = null,
        Action<AutoDetectAttempt>? progress = null, CancellationToken ct = default)
    {
        if (units.Count == 0 || units.Contains(ModbusLimits.BroadcastAddress))
            throw new ArgumentException("Give one or more unit addresses 1–247; 0 is broadcast and never answers.", nameof(units));
        candidates ??= Candidates();
        probes ??= UnitScanner.DefaultProbes;
        var wait = turnaround ?? TimeSpan.FromMilliseconds(150);
        var attempts = new List<AutoDetectAttempt>();
        var notes = new List<string>();

        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            await using var link = open(c);
            await using var master = new ModbusMaster(link, c.Framing, new MasterOptions
            {
                ResponseTimeout = TimeoutFor(c, wait),
                SerialTiming = SerialTiming.ForBaudRate(c.BaudRate, 1 + c.DataBits + (c.Parity == Parity.None ? 0 : 1) + (c.StopBits == StopBits.Two ? 2 : 1)),
            });
            foreach (var unit in units)
            {
                var result = await UnitScanner.ProbeUnitAsync(master, unit, probes, ct).ConfigureAwait(false);
                var attempt = new AutoDetectAttempt(c, result);
                attempts.Add(attempt);
                progress?.Invoke(attempt);
                switch (result.Status)
                {
                    case UnitScanStatus.Present:
                        return new AutoDetectResult(c, unit, attempts, notes);
                    case UnitScanStatus.LinkError:
                        notes.Add(result.Detail);
                        return new AutoDetectResult(null, null, attempts, notes);
                }
            }
        }

        var garbled = attempts.Where(a => a.Result.Status == UnitScanStatus.Garbled).Select(a => a.Candidate).Distinct().ToList();
        if (garbled.Count > 0)
            notes.Add($"Garbled replies at {string.Join(", ", garbled.Take(5))}: something is answering, but not cleanly. Check termination and biasing [TIA-485], or try other addresses.");
        else
            notes.Add("Nothing answered at any setting. Check the A/B wiring and the address; the device may also need a different turnaround.");
        return new AutoDetectResult(null, null, attempts, notes);
    }
}
