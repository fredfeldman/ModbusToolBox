using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Protocol;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Discovery;

public sealed record SweepOptions
{
    /// <summary>502 is Modbus/TCP [MB-TCP]; 802 is Modbus/TCP Security over TLS [MB-SEC].</summary>
    public IReadOnlyList<int> Ports { get; init; } = [502, 802];
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(400);
    public int Parallelism { get; init; } = 64;

    /// <summary>Send a read on open ports to confirm Modbus is there (on 802, after a TLS handshake).</summary>
    public bool Confirm { get; init; } = true;
    public byte Unit { get; init; } = 1;
    public TimeSpan ConfirmTimeout { get; init; } = TimeSpan.FromMilliseconds(800);
}

public sealed record SweepResult(IPAddress Address, int Port, bool? IsModbus, string Detail, TimeSpan ConnectTime)
{
    public override string ToString() => $"{Address}:{Port}  {Detail} (connect {ConnectTime.TotalMilliseconds:0.#} ms)";
}

/// <summary>TCP subnet sweep for Modbus ports (PLAN.md §3.6). Only connects and, optionally, reads one register.</summary>
public static class NetworkSweep
{
    public const int MaxAddresses = 65536;
    public const int SecurePort = 802;

    /// <summary>
    /// Parses "192.168.1.0/24", "10.0.0.5-20", "10.0.0.5-10.0.0.9" or single addresses, comma separated.
    /// Network and broadcast addresses of a /0–/30 block are left out. Throws <see cref="FormatException"/>.
    /// </summary>
    public static IReadOnlyList<IPAddress> ParseTargets(string text)
    {
        var list = new List<IPAddress>();
        foreach (var part in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Contains('/'))
            {
                var slash = part.IndexOf('/');
                var net = ParseV4(part[..slash]);
                if (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) || prefix is < 16 or > 32)
                    throw new FormatException($"'{part}': use a prefix from /16 to /32.");
                var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                var first = net & mask;
                var last = first | ~mask;
                if (prefix <= 30) { first++; last--; }
                Add(first, last);
            }
            else if (part.Contains('-'))
            {
                var dash = part.IndexOf('-');
                var from = ParseV4(part[..dash]);
                var toText = part[(dash + 1)..];
                var to = toText.Contains('.') ? ParseV4(toText)
                    : byte.TryParse(toText, NumberStyles.None, CultureInfo.InvariantCulture, out var lastOctet) ? (from & 0xFFFFFF00) | lastOctet
                    : throw new FormatException($"'{part}': bad range end.");
                if (to < from) throw new FormatException($"'{part}': the range is backwards.");
                Add(from, to);
            }
            else if (IPAddress.TryParse(part, out var single))
            {
                list.Add(single);
            }
            else
            {
                throw new FormatException($"'{part}' isn't an address, range or subnet.");
            }
            if (list.Count > MaxAddresses) throw new FormatException($"More than {MaxAddresses} addresses; narrow the range.");
        }
        return list.Count > 0 ? list : throw new FormatException("Give addresses to sweep, e.g. 192.168.1.0/24.");

        void Add(uint from, uint to)
        {
            if (to - from >= MaxAddresses) throw new FormatException($"More than {MaxAddresses} addresses; narrow the range.");
            for (var a = from; ; a++)
            {
                list.Add(new IPAddress([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]));
                if (a == to) break;
            }
        }
    }

    private static uint ParseV4(string s) =>
        IPAddress.TryParse(s, out var a) && a.AddressFamily == AddressFamily.InterNetwork
            ? (uint)a.GetAddressBytes().Aggregate(0L, (acc, b) => (acc << 8) | b)
            : throw new FormatException($"'{s}' isn't an IPv4 address.");

    /// <summary>Connects to every address and port; returns the open ones, in address order.</summary>
    /// <param name="progress">Called after each address/port pair with (done, total).</param>
    public static async Task<IReadOnlyList<SweepResult>> SweepAsync(IReadOnlyList<IPAddress> addresses, SweepOptions? options = null,
        Action<SweepResult>? found = null, Action<int, int>? progress = null, CancellationToken ct = default)
    {
        options ??= new SweepOptions();
        var work = addresses.SelectMany(a => options.Ports.Select(p => (Address: a, Port: p))).ToList();
        var results = new ConcurrentBag<(int Index, SweepResult Result)>();
        var done = 0;
        await Parallel.ForEachAsync(work.Select((w, i) => (w.Address, w.Port, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallelism), CancellationToken = ct },
            async (item, token) =>
            {
                var r = await TryAsync(item.Address, item.Port, options, token).ConfigureAwait(false);
                if (r is not null)
                {
                    results.Add((item.Index, r));
                    found?.Invoke(r);
                }
                progress?.Invoke(Interlocked.Increment(ref done), work.Count);
            }).ConfigureAwait(false);
        return [.. results.OrderBy(r => r.Index).Select(r => r.Result)];
    }

    private static async Task<SweepResult?> TryAsync(IPAddress address, int port, SweepOptions options, CancellationToken ct)
    {
        var started = MonotonicClock.NowUs;
        using (var client = new TcpClient(address.AddressFamily))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.ConnectTimeout);
            try
            {
                await client.ConnectAsync(address, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            catch (SocketException) { return null; }
        }
        var connect = TimeSpan.FromMicroseconds(MonotonicClock.NowUs - started);

        if (!options.Confirm)
            return new SweepResult(address, port, null, port == SecurePort ? "Open: Modbus/TCP Security (TLS) port [MB-SEC]." : "Open.", connect);
        if (port == SecurePort)
        {
            var tls = await TlsProbe.ProbeAsync(address.ToString(), port, null, tryRead: true, options.Unit, options.ConfirmTimeout + options.ConnectTimeout, ct).ConfigureAwait(false);
            return new SweepResult(address, port, tls.ModbusReply == true ? true : null, tls.Detail, connect);
        }

        await using var master = new ModbusMaster(new TcpTransport(address.ToString(), port), FramingMode.Tcp,
            new MasterOptions { ResponseTimeout = options.ConfirmTimeout });
        var t = await master.ExecuteAsync(options.Unit, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1), ct).ConfigureAwait(false);
        var scan = UnitScanner.Classify(t);
        return scan.Status switch
        {
            UnitScanStatus.Present or UnitScanStatus.GatewayNoPath or UnitScanStatus.GatewayNoResponse =>
                new SweepResult(address, port, true, $"Modbus/TCP: unit {options.Unit} {char.ToLowerInvariant(scan.Detail[0])}{scan.Detail[1..]}", connect),
            UnitScanStatus.Absent => new SweepResult(address, port, null, $"Open, but no Modbus reply from unit {options.Unit} (try another Unit ID).", connect),
            _ => new SweepResult(address, port, false, $"Open, but not Modbus/TCP: {scan.Detail}", connect),
        };
    }
}
