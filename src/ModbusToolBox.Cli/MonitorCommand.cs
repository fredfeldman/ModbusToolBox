using System.CommandLine;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;
using ModbusToolBox.Transport.Capture;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb monitor</c> (passive serial sniffer, Npcap TCP capture, capture files) and <c>mbtb proxy</c>.</summary>
internal static class MonitorCommand
{
    /// <summary>Options shared by monitor and proxy: what to print, what to save, how long to run.</summary>
    private sealed class OutputOptions
    {
        public readonly Option<string[]> Save = new("--save", "-o")
        {
            Description = "Save the results when done, repeatable. Format by extension: .pcapng (opens in Wireshark), .csv, or .jsonl (the tool's log).",
        };
        public readonly Option<double> Duration = new("--duration") { Description = "Stop after this many seconds (0 = run until Ctrl+C)." };
        public readonly Option<bool> Quiet = new("--quiet", "-q") { Description = "Don't print each frame; only the summary." };
        public readonly Option<bool> ProblemsOnly = new("--problems") { Description = "Print only frames with problems (errors, exceptions, no reply, unmatched replies)." };
        public readonly Option<int> ReplyTimeout = new("--reply-timeout") { Description = "A request with no reply after this many ms is reported as unanswered.", DefaultValueFactory = _ => 1000 };
        public readonly LogOptions Log = new();
        public readonly Option<string?> Project = new("--project") { Description = "Project file: its log settings are used (log.monitor) unless --log is given." };
        private MonitorTrafficLog? _log;

        public void AddTo(Command c)
        {
            foreach (var o in new Option[] { Save, Duration, Quiet, ProblemsOnly, ReplyTimeout, Project }) c.Add(o);
            Log.AddTo(c);
        }

        /// <summary>Prints records as they come and issues as they're found, and starts the rolling log.</summary>
        public void Attach(ParseResult r, BusMonitor monitor, TextWriter output)
        {
            var project = r.GetValue(Project) is { } path ? ProjectOptions.LoadFile(path) : null;
            if (Log.Open(r, "monitor", project, output) is { } rolling) _log = new MonitorTrafficLog(monitor, rolling);
            if (r.GetValue(Quiet)) return;
            var problemsOnly = r.GetValue(ProblemsOnly);
            var printed = new Dictionary<long, int>();
            var gate = new object();
            monitor.RecordAdded += rec =>
            {
                lock (gate)
                {
                    if (problemsOnly && !rec.HasProblem) return;
                    output.WriteLine(Line(rec));
                    printed[rec.Sequence] = rec.Issues.Count;
                }
            };
            monitor.RecordUpdated += rec =>
            {
                lock (gate)
                {
                    var issues = rec.Issues;
                    printed.TryGetValue(rec.Sequence, out var shown);
                    if (problemsOnly && shown == 0 && issues.Count > 0) output.WriteLine(Line(rec, withIssues: false));
                    for (var i = shown; i < issues.Count; i++) output.WriteLine($"{"",17}#{rec.Sequence} ! {issues[i]}");
                    printed[rec.Sequence] = issues.Count;
                }
            };
        }

        public async Task<int> RunAndReportAsync(ParseResult r, BusMonitor monitor, Func<IReadOnlyList<CapturedPacket>> packets, Task completion,
            TextWriter output, CancellationToken ct)
        {
            var seconds = r.GetValue(Duration);
            try
            {
                await Task.WhenAny(Task.Delay(seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan, ct), completion);
            }
            catch (OperationCanceledException) { }
            return 0;
        }

        public int Finish(ParseResult r, BusMonitor monitor, IReadOnlyList<CapturedPacket> packets, TextWriter output)
        {
            if (_log is { } log)
            {
                log.Dispose();
                log.Log.Dispose();
                output.WriteLine($"Logged {log.Log.LinesWritten} record(s) to {log.Log.Options.Folder} ({log.Log.FilesStarted} file(s) started){(log.Log.Errors > 0 ? $"; {log.Log.Errors} write error(s): {log.Log.LastError}" : "")}.");
                _log = null;
            }
            output.WriteLine(monitor.Statistics.ToString());
            var records = monitor.Records;
            foreach (var path in r.GetValue(Save) ?? [])
            {
                var format = MonitorExport.Save(path, records, packets);
                output.WriteLine($"Saved {records.Count} record(s) to {path} ({format}).");
            }
            return ExitCodes.Ok;
        }
    }

    private static string Line(MonitorRecord r, bool withIssues = true)
    {
        var time = r.Time.ToLocalTime().ToString("HH:mm:ss.ffffff");
        var reply = r.ReplyTimeMs is { } ms
            ? $"  [{ms.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} ms after #{r.PairedSequence}]"
            : "";
        var text = $"{time}  #{r.Sequence,-5} {r.DirectionText} {r.Link,-24} {r.Summary}{reply}";
        if (withIssues)
            foreach (var issue in r.Issues) text += $"{Environment.NewLine}{"",17}#{r.Sequence} ! {issue}";
        return text;
    }

    // ---------------- monitor ----------------

    public static Command BuildMonitor(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var capture = new Option<string?>("--capture") { Description = "Capture Modbus/TCP with Npcap on this interface: its number from --list-interfaces, 'loopback', or part of its name." };
        var read = new Option<string?>("--read", "-r") { Description = "Analyse a pcap/pcapng file (from Wireshark, tcpdump, or saved by this tool)." };
        var ports = new Option<int[]>("--port")
        {
            Description = "Modbus/TCP server port(s) for --capture and --read, repeatable. Default 502.",
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => [TcpTransport.DefaultPort],
        };
        var list = new Option<bool>("--list-interfaces") { Description = "List the interfaces Npcap can capture on." };
        var strict = new Option<bool>("--strict-timing") { Description = "Report t1.5/t3.5 violations [MB-SL]. Only use with a low-latency serial interface; USB adapters deliver bytes in bursts." };
        var outputs = new OutputOptions();

        var cmd = new Command("monitor", "Watch Modbus traffic without taking part: a serial line through a receive-only RS-485 tap, TCP through Npcap, or a capture file. Pairs requests with replies and flags errors.");
        foreach (var o in new Option[] { conn.Serial, conn.FramingOpt, conn.Baud, conn.ParityOpt, conn.DataBits, conn.StopBits, capture, read, ports, list, strict })
            cmd.Add(o);
        outputs.AddTo(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            if (r.GetValue(list))
            {
                if (!NpcapCapture.IsAvailable(out var why)) throw new UsageException(why!);
                var all = NpcapCapture.ListInterfaces();
                for (var i = 0; i < all.Count; i++) output.WriteLine($"{i + 1,3}. {all[i]}");
                output.WriteLine($"({NpcapCapture.Version})");
                return ExitCodes.Ok;
            }

            var serial = r.GetValue(conn.Serial);
            var captureText = r.GetValue(capture);
            var file = r.GetValue(read);
            if (new[] { serial, captureText, file }.Count(x => x is not null) != 1)
                throw new UsageException("Give exactly one of --serial, --capture or --read (or --list-interfaces).");
            var serverPorts = new HashSet<int>(r.GetValue(ports) ?? [TcpTransport.DefaultPort]);
            if (serverPorts.Any(p => p is < 1 or > 65535)) throw new UsageException("--port must be 1–65535.");
            var replyTimeout = TimeSpan.FromMilliseconds(Math.Max(1, r.GetValue(outputs.ReplyTimeout)));

            if (file is not null)
            {
                if (!File.Exists(file)) throw new UsageException($"File '{file}' not found.");
                var fileMonitor = new BusMonitor(new MonitorOptions { ReplyTimeout = replyTimeout });
                outputs.Attach(r, fileMonitor, output);
                PacketAnalyzer analyzer;
                try { analyzer = PacketAnalyzer.AnalyzeFile(file, fileMonitor, serverPorts); }
                catch (InvalidDataException ex) { throw new UsageException($"'{file}': {ex.Message}"); }
                output.WriteLine($"{analyzer.Packets} packet(s), {analyzer.ModbusPackets} Modbus.");
                return outputs.Finish(r, fileMonitor, analyzer.KeptPackets, output);
            }

            if (serial is not null)
            {
                var (settings, framing) = conn.GetSerialSettings(r, serial);
                var timing = SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter);
                var monitor = new BusMonitor(new MonitorOptions
                {
                    SerialFormat = framing == FramingMode.Ascii ? FrameFormat.Ascii : FrameFormat.Rtu,
                    Timing = timing,
                    TimestampsReliable = r.GetValue(strict),
                    ReplyTimeout = replyTimeout,
                });
                outputs.Attach(r, monitor, output);
                await using var link = new SerialTransport(settings);
                await link.OpenAsync(ct);
                output.WriteLine($"Listening on {settings} ({framing}), receive only. t1.5 = {timing.T15Us:0} µs, t3.5 = {timing.T35Us:0} µs. Press Ctrl+C to stop.");
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var run = monitor.RunSerialAsync(link, stop.Token);
                await outputs.RunAndReportAsync(r, monitor, () => [], run, output, ct);
                await stop.CancelAsync();
                await run;
                return outputs.Finish(r, monitor, [], output);
            }

            // Npcap live capture
            if (!NpcapCapture.IsAvailable(out var error)) throw new UsageException(error!);
            CaptureInterface itf;
            try { itf = NpcapCapture.FindInterface(captureText!); }
            catch (InvalidOperationException ex) { throw new UsageException(ex.Message); }
            var tcpMonitor = new BusMonitor(new MonitorOptions { ReplyTimeout = replyTimeout });
            outputs.Attach(r, tcpMonitor, output);
            var packetAnalyzer = new PacketAnalyzer(tcpMonitor, serverPorts);
            var filter = string.Join(" or ", serverPorts.Select(p => $"port {p}"));
            NpcapCapture cap;
            try { cap = NpcapCapture.Open(itf, filter); }
            catch (InvalidOperationException ex) { throw new UsageException(ex.Message); }
            var failed = new TaskCompletionSource();
            cap.Packet += packetAnalyzer.Add;
            cap.Failed += msg => { output.WriteLine($"error: {msg}"); failed.TrySetResult(); };
            await using (cap)
            {
                cap.Start();
                output.WriteLine($"Capturing on {itf} with filter '{filter}'. Press Ctrl+C to stop.");
                using var idle = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var ticker = Task.Run(async () =>
                {
                    try { while (await idle.WaitForNextTickAsync(stop.Token)) tcpMonitor.CheckIdle(CaptureClock.NowUs); }
                    catch (OperationCanceledException) { }
                });
                await outputs.RunAndReportAsync(r, tcpMonitor, () => packetAnalyzer.KeptPackets, failed.Task, output, ct);
                await stop.CancelAsync();
                await ticker;
            }
            packetAnalyzer.Finish();
            output.WriteLine($"{packetAnalyzer.Packets} packet(s), {packetAnalyzer.ModbusPackets} Modbus.");
            return outputs.Finish(r, tcpMonitor, packetAnalyzer.KeptPackets, output);
        }));
        return cmd;
    }

    // ---------------- proxy ----------------

    public static Command BuildProxy(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var listen = new Option<string?>("--listen") { Description = "Accept TCP masters on [address:]port, e.g. 1502 or 127.0.0.1:502." };
        var listenSerial = new Option<string?>("--listen-serial") { Description = "Accept requests from a master on this serial port." };
        var to = new Option<string?>("--to") { Description = "Forward to a TCP device: host[:port] (502 if omitted)." };
        var toSerial = new Option<string?>("--to-serial") { Description = "Forward to devices on this serial port." };
        var listenFraming = new Option<string?>("--listen-framing") { Description = "Master side: tcp, rtu or ascii. Default tcp on TCP, rtu on serial." };
        var toFraming = new Option<string?>("--to-framing") { Description = "Device side: tcp, rtu or ascii. Default tcp on TCP, rtu on serial." };
        listenFraming.AcceptOnlyFromAmong("tcp", "rtu", "ascii");
        toFraming.AcceptOnlyFromAmong("tcp", "rtu", "ascii");
        var timeout = new Option<int>("--timeout") { Description = "Wait this many ms for the device's reply.", DefaultValueFactory = _ => 1000 };
        var faults = new Option<string[]>("--fault")
        {
            Description = "Fault to inject into replies, repeatable (same syntax as 'mbtb simulate --fault'). exception=CODE answers without forwarding.",
        };
        var outputs = new OutputOptions();

        var cmd = new Command("proxy", "Sit between a master and a device, forward everything, log both sides and optionally inject faults. Serial ports share --baud/--parity/--data-bits/--stop-bits.");
        foreach (var o in new Option[] { listen, listenSerial, to, toSerial, listenFraming, toFraming, conn.Baud, conn.ParityOpt, conn.DataBits, conn.StopBits, timeout, faults })
            cmd.Add(o);
        outputs.AddTo(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var listenText = r.GetValue(listen);
            var listenPort = r.GetValue(listenSerial);
            var toText = r.GetValue(to);
            var toPort = r.GetValue(toSerial);
            if ((listenText is null) == (listenPort is null)) throw new UsageException("Give exactly one of --listen or --listen-serial.");
            if ((toText is null) == (toPort is null)) throw new UsageException("Give exactly one of --to or --to-serial.");

            var masterFraming = Framing(r.GetValue(listenFraming), listenText is not null);
            var deviceFraming = Framing(r.GetValue(toFraming), toText is not null);
            if (listenPort is not null && masterFraming == FramingMode.Tcp) throw new UsageException("MBAP (tcp) framing isn't used on serial lines.");
            if (toPort is not null && deviceFraming == FramingMode.Tcp) throw new UsageException("MBAP (tcp) framing isn't used on serial lines.");

            ProxyTarget target;
            if (toText is not null)
            {
                var (host, port) = ConnectionOptions.ParseHostPort(toText);
                target = ProxyTarget.Tcp(host, port, deviceFraming);
            }
            else target = ProxyTarget.Serial(conn.GetSerialSettings(r, toPort!, deviceFraming), deviceFraming);

            var responseTimeout = TimeSpan.FromMilliseconds(Math.Max(1, r.GetValue(timeout)));
            var monitor = new BusMonitor(new MonitorOptions
            {
                ReplyTimeout = responseTimeout + TimeSpan.FromMilliseconds(500), // the proxy reports its own timeouts
                SerialFormat = masterFraming == FramingMode.Ascii ? FrameFormat.Ascii : FrameFormat.Rtu,
            });
            outputs.Attach(r, monitor, output);
            var proxy = new ModbusProxy(monitor) { ResponseTimeout = responseTimeout };
            foreach (var f in r.GetValue(faults) ?? [])
            {
                try { proxy.Faults.Add(FaultRule.Parse(f)); }
                catch (FormatException ex) { throw new UsageException($"--fault '{f}': {ex.Message}"); }
            }

            SimulatorEndpoint endpoint;
            try
            {
                endpoint = listenText is not null
                    ? proxy.StartTcp(SimulateCommand.ParseListen(listenText), target, masterFraming)
                    : await proxy.StartSerialAsync(conn.GetSerialSettings(r, listenPort!, masterFraming), masterFraming, target);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                throw new UsageException($"Can't listen: {ex.Message}");
            }

            await using (endpoint)
            {
                output.WriteLine($"{endpoint.Description}. Press Ctrl+C to stop.");
                foreach (var f in proxy.Faults.Rules) output.WriteLine($"Fault: {f}");
                await outputs.RunAndReportAsync(r, monitor, () => [], endpoint.Completion, output, ct);
            }
            monitor.Flush(CaptureClock.NowUs);
            return outputs.Finish(r, monitor, [], output);
        }));
        return cmd;
    }

    // ---------------- gateway ----------------

    public static Command BuildGateway(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var listen = new Option<string>("--listen") { Description = "Accept Modbus/TCP masters on [address:]port.", DefaultValueFactory = _ => "502" };
        var routes = new Option<string[]>("--route", "-r")
        {
            Description = "UNITS=TARGET, repeatable: e.g. 1-10=COM3 or 20=192.168.1.50:502. Serial targets use --baud/--parity/... and --to-framing; " +
                          "TCP targets use MBAP. Unit IDs without a route get exception 0A.",
        };
        var toFraming = new Option<string>("--to-framing") { Description = "rtu or ascii on serial routes.", DefaultValueFactory = _ => "rtu" };
        toFraming.AcceptOnlyFromAmong("rtu", "ascii");
        var timeout = new Option<int>("--timeout") { Description = "Wait this many ms for the device; then answer exception 0B.", DefaultValueFactory = _ => 1000 };
        var outputs = new OutputOptions();

        var cmd = new Command("gateway", "Modbus TCP → RTU/ASCII gateway with Unit ID routing [MB-TCP]: answers exception 0A for unknown Unit IDs and 0B when the device stays silent.");
        foreach (var o in new Option[] { listen, routes, toFraming, conn.Baud, conn.ParityOpt, conn.DataBits, conn.StopBits, timeout })
            cmd.Add(o);
        outputs.AddTo(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var serialFraming = r.GetValue(toFraming) == "ascii" ? FramingMode.Ascii : FramingMode.Rtu;
            var list = new List<GatewayRoute>();
            foreach (var text in r.GetValue(routes) ?? [])
                list.Add(ParseRoute(text, t => ProxyTarget.Serial(conn.GetSerialSettings(r, t, serialFraming), serialFraming)));
            if (list.Count == 0) throw new UsageException("Give at least one --route, e.g. --route 1-247=COM3.");

            var responseTimeout = TimeSpan.FromMilliseconds(Math.Max(1, r.GetValue(timeout)));
            var monitor = new BusMonitor(new MonitorOptions { ReplyTimeout = responseTimeout + TimeSpan.FromMilliseconds(500) });
            outputs.Attach(r, monitor, output);
            var gateway = new ModbusProxy(monitor) { ResponseTimeout = responseTimeout };
            SimulatorEndpoint endpoint;
            try
            {
                endpoint = gateway.StartGateway(SimulateCommand.ParseListen(r.GetValue(listen)!), list);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                throw new UsageException($"Can't listen: {ex.Message}");
            }
            await using (endpoint)
            {
                output.WriteLine($"{endpoint.Description}. Press Ctrl+C to stop.");
                await outputs.RunAndReportAsync(r, monitor, () => [], endpoint.Completion, output, ct);
            }
            monitor.Flush(CaptureClock.NowUs);
            return outputs.Finish(r, monitor, [], output);
        }));
        return cmd;
    }

    /// <summary>"1-10=COM3", "20=192.168.1.50:502".</summary>
    internal static GatewayRoute ParseRoute(string text, Func<string, ProxyTarget> serial)
    {
        var eq = text.IndexOf('=');
        if (eq <= 0 || eq == text.Length - 1) throw new UsageException($"--route '{text}': use UNITS=TARGET, e.g. 1-10=COM3.");
        IReadOnlyList<byte> units;
        try { units = Engine.Discovery.UnitScanner.ParseUnits(text[..eq]); }
        catch (FormatException ex) { throw new UsageException($"--route '{text}': {ex.Message}"); }
        if (units[^1] - units[0] + 1 != units.Count) throw new UsageException($"--route '{text}': give one range per route.");
        var target = text[(eq + 1)..].Trim();
        var isSerial = target.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || target.StartsWith("/dev/", StringComparison.Ordinal);
        ProxyTarget t;
        if (isSerial) t = serial(target);
        else
        {
            var (host, port) = ConnectionOptions.ParseHostPort(target);
            t = ProxyTarget.Tcp(host, port);
        }
        return new GatewayRoute(units[0], units[^1], t);
    }

    private static FramingMode Framing(string? text, bool network) => text switch
    {
        "tcp" => FramingMode.Tcp,
        "rtu" => FramingMode.Rtu,
        "ascii" => FramingMode.Ascii,
        _ => network ? FramingMode.Tcp : FramingMode.Rtu,
    };
}
