using System.Globalization;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Testing;

public enum HintSeverity { Info, Warning, Problem }

/// <summary>A plain-language reading of the statistics (PLAN.md §3.9).</summary>
public sealed record FaultHint(HintSeverity Severity, string Title, string Advice, string? SpecRef = null)
{
    public override string ToString() => $"{Severity}: {Title} → {Advice}{(SpecRef is null ? "" : " " + SpecRef)}";
}

/// <summary>What the link is, so the hints can talk about wiring on serial lines and about ports and Unit IDs on networks.</summary>
public sealed record LinkContext(bool Serial, int? BaudRate = null, TimeSpan? ResponseTimeout = null)
{
    public static LinkContext For(ModbusMaster master, int? baudRate = null) =>
        new(master.Framing != FramingMode.Tcp && master.Transport is not (TcpTransport or UdpTransport),
            baudRate ?? (master.Transport as SerialTransport)?.Settings.BaudRate, master.Options.ResponseTimeout);
}

/// <summary>
/// Turns link statistics into the advice an experienced engineer would give. Rules need a minimum
/// number of requests before they speak, so the first few polls don't produce noise.
/// </summary>
public static class FaultHints
{
    public const int MinimumRequests = 10;

    public static IReadOnlyList<FaultHint> Analyse(LinkStatisticsSnapshot s, LinkContext link)
    {
        var hints = new List<FaultHint>();
        if (s.Expected < MinimumRequests) return hints;
        double Pct(long n) => s.Percent(n);
        var answered = s.Replies;

        if (answered == 0 && s.ChecksumErrors == 0 && s.FramingErrors == 0 && s.TransportErrors == 0)
        {
            hints.Add(link.Serial
                ? new FaultHint(HintSeverity.Problem, "No reply from any request, and nothing at all on the line",
                    "Check the slave address, baud rate and parity (try 'mbtb detect'), that A/B (D+/D−) aren't swapped, " +
                    "and that the adapter's direction control works. One wrong setting gives total silence.", "[MB-SL] §2.5, [TIA-485]")
                : new FaultHint(HintSeverity.Problem, "Connected, but nothing ever answers",
                    "Check the Unit ID: a gateway passes it on as the serial address, and some devices only answer 1 or 255. " +
                    "Try 'mbtb scan' over the unit range.", "[MB-TCP] §4.4"));
        }
        else if (answered == 0 && s.TransportErrors > 0)
        {
            hints.Add(new FaultHint(HintSeverity.Problem, "The link can't be opened or keeps failing",
                link.Serial ? "Check the port name and that no other program has it open." :
                "Check the address and port (502 by default), firewalls, and how many connections the device allows."));
        }

        if (link.Serial && s.ChecksumErrors > 0 && Pct(s.ChecksumErrors) >= 1)
        {
            var some = s.Successes > 0;
            hints.Add(new FaultHint(some ? HintSeverity.Warning : HintSeverity.Problem,
                string.Create(CultureInfo.InvariantCulture, $"CRC/LRC errors on {Pct(s.ChecksumErrors):0.#}% of requests{(some ? " while other replies are fine" : "")}"),
                some
                    ? "Noise or reflections: check 120 Ω termination at both ends only, fail-safe biasing, the common (0 V) wire and shielding" +
                      (link.BaudRate is > 19200 ? $"; if errors stop at a lower baud rate than {link.BaudRate}, the cable is too long or unterminated for this speed." : ".")
                    : "Every reply is corrupted: check parity and data bits/stop bits match the device ([MB-SL] default is 8E1), then the wiring.",
                "[MB-SL] §3.3, [TIA-485]"));
        }

        if (!link.Serial && s.ChecksumErrors > 0)
            hints.Add(new FaultHint(HintSeverity.Warning, "Checksum errors on a network link",
                "This is RTU or ASCII over TCP: a serial converter is passing on line noise. Look at the serial side of the converter."));

        if (s.FramingErrors > 0 && Pct(s.FramingErrors) >= 1)
            hints.Add(new FaultHint(HintSeverity.Warning, "Broken or incomplete frames",
                link.Serial
                    ? "Gaps inside replies or partial frames: a USB adapter with a long latency timer, or a device pausing mid-frame (over t1.5). " +
                      "Set the adapter's latency timer to 1 ms."
                    : "Bad MBAP headers or partial frames: the device or a gateway is sending a wrong length field.",
                link.Serial ? "[MB-SL] §2.5.1.1" : "[MB-TCP] §3.1.3"));

        if (s.UnexpectedFrames > 0 && Pct(s.UnexpectedFrames) >= 1)
            hints.Add(new FaultHint(HintSeverity.Warning, "Replies arrive that don't match the request",
                link.Serial
                    ? "Late replies to earlier requests (raise the timeout or the delay between requests), two devices with the same address, or a second master on the bus."
                    : "Late replies with an old transaction ID (raise the timeout), or a gateway answering with the wrong ID."));

        if (s.Timeouts > 0 && answered > 0)
        {
            var pct = Pct(s.Timeouts);
            var near = link.ResponseTimeout is { } to && s.P99Ms is { } p99 && p99 > to.TotalMilliseconds * 0.7;
            if (near)
                hints.Add(new FaultHint(HintSeverity.Warning,
                    string.Create(CultureInfo.InvariantCulture, $"Timeouts on {pct:0.#}% of requests, and the slowest replies are close to the {link.ResponseTimeout!.Value.TotalMilliseconds:0} ms timeout"),
                    "The device is slow rather than absent: raise the response timeout, poll less often, or read smaller blocks."));
            else if (pct >= 1)
                hints.Add(new FaultHint(HintSeverity.Warning, string.Create(CultureInfo.InvariantCulture, $"Intermittent timeouts ({pct:0.#}%)"),
                    link.Serial
                        ? "Replies are sometimes lost: noise (see CRC errors), a device busy with other work, or polling faster than the turnaround delay."
                        : "Replies sometimes don't come: a busy device or gateway, network loss, or a serial device behind a gateway timing out."));
        }

        foreach (var (code, n) in s.Exceptions.Where(e => e.Value > 0).OrderByDescending(e => e.Value))
        {
            var advice = code switch
            {
                ExceptionCode.IllegalFunction => ("The device doesn't support this function code", "Many meters only answer FC 04 (input registers) or only FC 03; try the other. 'mbtb probe' lists what it supports."),
                ExceptionCode.IllegalDataAddress => ("Address not in the device's map", "Off by one? Register 40001 is protocol address 0. Also check the block doesn't run into a gap in the map."),
                ExceptionCode.IllegalDataValue => ("Quantity or value refused", "Read smaller blocks (some devices allow far fewer than 125 registers), or check the written value is in range."),
                ExceptionCode.ServerDeviceFailure => ("The device reports an internal failure", "Check the device's own diagnostics; the request itself was understood."),
                ExceptionCode.Acknowledge or ExceptionCode.ServerDeviceBusy => ("The device is busy", "Poll less often or wait for long operations to finish before the next request."),
                ExceptionCode.GatewayPathUnavailable => ("Gateway has no route to that Unit ID", "Check the gateway's routing table: the Unit ID must map to a serial port or device."),
                ExceptionCode.GatewayTargetDeviceFailedToRespond => ("Gateway got no answer from the serial device", "The problem is on the serial side: address, baud rate, wiring, or the gateway's serial timeout."),
                _ => ($"Exception {(byte)code:X2}", "See the device manual for this code."),
            };
            hints.Add(new FaultHint(n == s.Expected ? HintSeverity.Problem : HintSeverity.Info,
                string.Create(CultureInfo.InvariantCulture, $"{advice.Item1}: exception {(byte)code:X2} {code} ×{n}"), advice.Item2, "[MB-AP] §7"));
        }

        if (s.Retries > 0 && Pct(s.Retries) >= 5)
            hints.Add(new FaultHint(HintSeverity.Info, string.Create(CultureInfo.InvariantCulture, $"Retries hide {Pct(s.Retries):0.#}% failed attempts"),
                "The link works only because of retries; fix the cause above before it gets worse."));

        if (s.TransportErrors > 0 && answered > 0)
            hints.Add(new FaultHint(HintSeverity.Warning, $"The link dropped {s.TransportErrors} time(s)",
                link.Serial ? "The serial port went away: a loose USB adapter or power saving on the USB hub."
                            : "The device or a firewall closes idle or extra connections; poll more often than its idle timeout, and use one connection."));

        if (hints.Count == 0 && s.SuccessRate >= 99.9)
            hints.Add(new FaultHint(HintSeverity.Info, "Link healthy", string.Create(CultureInfo.InvariantCulture, $"{s.SuccessRate:0.###}% of requests answered; {s.LatencyText}.")));
        return hints;
    }
}
