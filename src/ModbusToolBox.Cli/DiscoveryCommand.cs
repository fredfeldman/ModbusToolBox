using System.CommandLine;
using System.Globalization;
using System.Net;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb scan</c>, <c>detect</c>, <c>sweep</c> and <c>probe</c>: device discovery (PLAN.md §3.6).</summary>
internal static class DiscoveryCommand
{
    // ---------------- scan ----------------

    public static Command BuildScan(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var units = new Option<string>("--units") { Description = "Addresses to try, e.g. 1-247 or 1,2,10-20.", DefaultValueFactory = _ => "1-247" };
        var thorough = new Option<bool>("--thorough") { Description = "Also try FC 04, 01 and 17 on silent addresses (devices that don't answer unsupported codes)." };
        var all = new Option<bool>("--all") { Description = "Print every address, not only those that answered." };

        var cmd = new Command("scan", "Find which slave addresses or Unit IDs answer on a link. Reads only.");
        conn.TlsOpts.AddClientOptions(cmd);
        foreach (var o in new Option[] { conn.Tcp, conn.Udp, conn.Tls, conn.Serial, conn.FramingOpt, conn.Baud, conn.ParityOpt, conn.DataBits, conn.StopBits, conn.Timeout, conn.Retries, conn.Trace, units, thorough, all })
            cmd.Add(o);
        conn.Timeout.DefaultValueFactory = _ => 300;

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var list = ParseUnits(r.GetValue(units)!);
            await using var master = conn.CreateMaster(r, output);
            output.WriteLine($"Scanning {list.Count} address(es) on {master.Transport.Description}, {r.GetValue(conn.Timeout)} ms each…");
            var showAll = r.GetValue(all);
            var report = await UnitScanner.ScanAsync(master, list, r.GetValue(thorough) ? UnitScanner.ThoroughProbes : null,
                res => { if (showAll || res.Status != UnitScanStatus.Absent) output.WriteLine(res.ToString()); }, ct);
            foreach (var n in report.Notes) output.WriteLine(n);
            var found = report.Found.Select(f => f.Unit.ToString(CultureInfo.InvariantCulture)).ToList();
            output.WriteLine(found.Count == 0 ? "No device found." : $"Found {found.Count}: {string.Join(", ", found)}.");
            return found.Count > 0 ? ExitCodes.Ok : ExitCodes.NoValidReply;
        }));
        return cmd;
    }

    // ---------------- detect ----------------

    public static Command BuildDetect(TextWriter output)
    {
        var port = new Option<string?>("--serial", "-s") { Description = "Serial port, e.g. COM3." };
        var units = new Option<string>("--units") { Description = "Addresses to try at each setting.", DefaultValueFactory = _ => "1" };
        var bauds = new Option<string?>("--bauds") { Description = "Baud rates to try, e.g. 9600,19200. Default: " + string.Join(",", SerialAutoDetect.CommonBaudRates) + "." };
        var framing = new Option<string>("--framing") { Description = "rtu, ascii or both.", DefaultValueFactory = _ => "both" };
        framing.AcceptOnlyFromAmong("rtu", "ascii", "both");
        var turnaround = new Option<int>("--turnaround") { Description = "How long a device may take to start replying, in ms.", DefaultValueFactory = _ => 150 };
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Print every attempt." };

        var cmd = new Command("detect", "Find a serial device's baud rate, parity and RTU/ASCII framing by trying each until it answers. Reads only.");
        foreach (var o in new Option[] { port, units, bauds, framing, turnaround, verbose }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var name = r.GetValue(port) ?? throw new UsageException("Give the serial port with --serial, e.g. --serial COM3.");
            var list = ParseUnits(r.GetValue(units)!);
            if (list.Contains((byte)0)) throw new UsageException("--units: 0 is the broadcast address and never answers.");
            var rates = r.GetValue(bauds) is { } b
                ? b.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x =>
                    int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is >= 50 and <= 4_000_000 ? v : throw new UsageException($"--bauds: '{x}' isn't a baud rate.")).ToList()
                : null;
            var mode = r.GetValue(framing);
            var candidates = SerialAutoDetect.Candidates(rates, rtu: mode != "ascii", ascii: mode != "rtu");
            var showAll = r.GetValue(verbose);
            output.WriteLine($"Trying {candidates.Count} setting(s) × {list.Count} address(es) on {name}…");
            var result = await SerialAutoDetect.DetectAsync(c => new SerialTransport(c.ToSettings(name)), list, candidates,
                TimeSpan.FromMilliseconds(Math.Max(1, r.GetValue(turnaround))), progress: a =>
                {
                    if (showAll || a.Result.Status != UnitScanStatus.Absent) output.WriteLine($"  {a.Candidate,-20} unit {a.Result.Unit}: {a.Result.Status}  {a.Result.Detail}");
                }, ct: ct);
            foreach (var n in result.Notes) output.WriteLine(n);
            if (!result.Found) return ExitCodes.NoValidReply;
            var c = result.Settings!;
            output.WriteLine($"Found: unit {result.Unit} answers at {c}.");
            output.WriteLine($"Use: --serial {name} --baud {c.BaudRate} --parity {c.Parity.ToString().ToLowerInvariant()} --data-bits {c.DataBits} --framing {(c.Framing == FramingMode.Ascii ? "ascii" : "rtu")}");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    // ---------------- sweep ----------------

    public static Command BuildSweep(TextWriter output)
    {
        var targets = new Argument<string>("targets") { Description = "Addresses: 192.168.1.0/24, 10.0.0.5-20, 10.0.0.5-10.0.0.9 or single, comma separated." };
        var ports = new Option<int[]>("--port") { Description = "Ports to try, repeatable. Default 502 (Modbus/TCP) and 802 (Modbus/TCP Security).", AllowMultipleArgumentsPerToken = true };
        var unit = new Option<string>("--unit", "-u") { Description = "Unit ID for the confirming read.", DefaultValueFactory = _ => "1" };
        var timeout = new Option<int>("--timeout") { Description = "Connect timeout per address, in ms.", DefaultValueFactory = _ => 400 };
        var noConfirm = new Option<bool>("--no-confirm") { Description = "Only connect; don't send a Modbus read." };
        var parallel = new Option<int>("--parallel") { Description = "Connections at once.", DefaultValueFactory = _ => 64 };

        var cmd = new Command("sweep", "Find Modbus/TCP devices on a subnet: connects to each address on port 502/802 and confirms with one read.");
        cmd.Add(targets);
        foreach (var o in new Option[] { ports, unit, timeout, noConfirm, parallel }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            IReadOnlyList<IPAddress> addresses;
            try { addresses = NetworkSweep.ParseTargets(r.GetValue(targets)!); }
            catch (FormatException ex) { throw new UsageException(ex.Message); }
            var portList = r.GetValue(ports) is { Length: > 0 } p ? p : [502, 802];
            if (portList.Any(x => x is < 1 or > 65535)) throw new UsageException("--port must be 1–65535.");
            var u = Numbers.Parse(r.GetValue(unit)!, "--unit");
            if (u is < 0 or > 255) throw new UsageException("--unit must be 0–255.");
            var options = new SweepOptions
            {
                Ports = portList,
                Unit = (byte)u,
                ConnectTimeout = TimeSpan.FromMilliseconds(Math.Max(1, r.GetValue(timeout))),
                Confirm = !r.GetValue(noConfirm),
                Parallelism = Math.Clamp(r.GetValue(parallel), 1, 1024),
            };
            output.WriteLine($"Sweeping {addresses.Count} address(es) × port {string.Join(", ", portList)}…");
            var gate = new object();
            var results = await NetworkSweep.SweepAsync(addresses, options, found: res => { lock (gate) output.WriteLine(res.ToString()); }, ct: ct);
            output.WriteLine($"{results.Count} open, {results.Count(x => x.IsModbus == true)} confirmed Modbus/TCP.");
            return results.Count > 0 ? ExitCodes.Ok : ExitCodes.NoValidReply;
        }));
        return cmd;
    }

    // ---------------- probe ----------------

    public static Command BuildProbe(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var range = new Option<string>("--range") { Description = "Addresses to explore, e.g. 0-9999.", DefaultValueFactory = _ => "0-65535" };
        var stride = new Option<int>("--stride") { Description = "Spacing of the first pass of single reads.", DefaultValueFactory = _ => 100 };
        var max = new Option<int>("--max-requests") { Description = "Request limit per table.", DefaultValueFactory = _ => 3000 };
        var noFunctions = new Option<bool>("--no-functions") { Description = "Skip the function code tests." };
        var noRanges = new Option<bool>("--no-ranges") { Description = "Skip the address range search." };
        var noIdentity = new Option<bool>("--no-identity") { Description = "Skip FC 43/14 and FC 17." };

        var cmd = new Command("probe", "Find what a device supports: function codes, readable address ranges, FC 43/14 identity and FC 17 server ID. Never writes.");
        conn.AddTo(cmd);
        foreach (var o in new Option[] { range, stride, max, noFunctions, noRanges, noIdentity }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var unit = conn.GetUnit(r);
            var text = r.GetValue(range)!;
            var dash = text.IndexOf('-', 1);
            if (dash < 0) throw new UsageException("--range: use FIRST-LAST, e.g. 0-9999.");
            var first = Numbers.ParseUShort(text[..dash], "--range");
            var last = Numbers.ParseUShort(text[(dash + 1)..], "--range");
            if (last < first) throw new UsageException("--range: the range is backwards.");
            if (r.GetValue(stride) < 1) throw new UsageException("--stride must be at least 1.");

            await using var master = conn.CreateMaster(r, output);
            var probe = new DeviceProbe(master, new ProbeOptions
            {
                RangeStart = first,
                RangeEnd = last,
                Stride = r.GetValue(stride),
                MaxRequestsPerTable = Math.Max(10, r.GetValue(max)),
                Functions = !r.GetValue(noFunctions),
                Ranges = !r.GetValue(noRanges),
                Identity = !r.GetValue(noIdentity),
            });
            probe.Progress += m => output.WriteLine($"  {m}");
            var report = await probe.ProbeAsync(unit, ct);
            output.Write(report.Describe());
            return report.Functions.Any(f => f.Support == FunctionSupport.Supported) || report.Tables.Any(t => t.Ranges.Count > 0)
                ? ExitCodes.Ok
                : ExitCodes.NoValidReply;
        }));
        return cmd;
    }

    private static IReadOnlyList<byte> ParseUnits(string text)
    {
        try { return UnitScanner.ParseUnits(text); }
        catch (FormatException ex) { throw new UsageException($"--units: {ex.Message}"); }
    }
}
