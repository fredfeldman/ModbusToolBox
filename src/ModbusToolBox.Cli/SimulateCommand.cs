using System.CommandLine;
using System.Net;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb simulate</c> (slave simulator with fault injection) and <c>mbtb profile</c>.</summary>
internal static class SimulateCommand
{
    public static Command Build(TextWriter output)
    {
        var serial = new ConnectionOptions();
        var tcp = new Option<string?>("--tcp") { Description = "Listen for TCP masters: [address:]port, e.g. 502 or 127.0.0.1:1502." };
        var udp = new Option<string?>("--udp") { Description = "Listen for UDP requests: [address:]port." };
        var tls = new Option<string?>("--tls") { Description = "Listen for Modbus/TCP Security [MB-SEC] masters: [address:]port, normally 802. Needs --cert; --ca names the CA client certificates must chain to." };
        var tlsOpts = new TlsOptions();
        var units = new Option<string[]>("--unit", "-u")
        {
            Description = "Unit addresses to simulate: 5, 1-4 or 1,2,7. Repeatable. Default 1.",
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => ["1"],
        };
        var profile = new Option<string?>("--profile", "-P") { Description = "Device profile for every unit: a JSON file or library:ID (default: generic device). See 'mbtb profile list'." };
        var faults = new Option<string[]>("--fault")
        {
            Description = "Fault to inject, repeatable: kind[=value][,unit=N][,fc=N][,address=A[-B]][,every=N][,percent=P][,times=N]. " +
                          "Kinds: exception=CODE, delay=MS, drop, twice, crc, wrong-unit, byte-count, truncate[=N], gap[=MS], mbap-length[=N], tid, close.",
        };
        var sources = new Option<string[]>("--source")
        {
            Description = "Make addresses follow a function or formula, repeatable: TABLE:ADDRESS[-END]=SOURCE with table hr, ir, coil or di. " +
                          "SOURCE is counter|ramp|sine|random[,min=N][,max=N][,period=MS], or a formula with t, value, hr(n), ir(n), coil(n), di(n), s16(), rand() …, " +
                          "e.g. \"hr:0=sine,max=1000,period=5000\" or \"hr:1=hr(0) / 10\".",
        };
        var unknown = new Option<string>("--unknown-unit") { Description = "MBAP requests for units not simulated: ignore, 0a or 0b (gateway exceptions).", DefaultValueFactory = _ => "ignore" };
        unknown.AcceptOnlyFromAmong("ignore", "0a", "0b");
        var duration = new Option<double>("--duration") { Description = "Stop after this many seconds (0 = run until Ctrl+C)." };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Don't log each request." };
        var allowScripts = CliApp.AllowScriptsOption();

        var cmd = new Command("simulate", "Simulate one or more slave devices (all function codes, FC 08 counters, event log) with optional fault injection.");
        foreach (var o in new Option[] { tcp, udp, tls, serial.Serial, serial.FramingOpt, serial.Baud, serial.ParityOpt, serial.DataBits, serial.StopBits, units, profile, faults, sources, unknown, duration, quiet, allowScripts })
            cmd.Add(o);
        tlsOpts.AddServerOptions(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var tcpText = r.GetValue(tcp);
            var udpText = r.GetValue(udp);
            var tlsText = r.GetValue(tls);
            var port = r.GetValue(serial.Serial);
            if (tcpText is null && udpText is null && tlsText is null && port is null)
                throw new UsageException("Give at least one of --tcp, --udp, --tls or --serial.");
            var roles = tlsOpts.GetRoles(r);
            var tlsServer = tlsText is null ? null : tlsOpts.GetServerOptions(r);

            DeviceProfile? deviceProfile = null;
            if (r.GetValue(profile) is { } path)
            {
                try { deviceProfile = Engine.Emulation.ProfileLibrary.Resolve(path, Directory.GetCurrentDirectory()); }
                catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or IOException)
                {
                    throw new UsageException($"Profile '{path}': {ex.Message}");
                }
            }

            var sim = new ModbusSimulator
            {
                UnknownUnit = r.GetValue(unknown) switch
                {
                    "0a" => UnknownUnitPolicy.GatewayPathUnavailable,
                    "0b" => UnknownUnitPolicy.GatewayTargetFailedToRespond,
                    _ => UnknownUnitPolicy.Ignore,
                },
                Roles = roles,
            };
            DeviceScripts.TrustAll = r.GetValue(allowScripts);
            try
            {
                foreach (var u in ParseUnits(r.GetValue(units)!)) sim.AddDevice(u, deviceProfile);
            }
            catch (DeviceScriptException ex) { throw new UsageException(ex.Message); }
            foreach (var f in r.GetValue(faults) ?? [])
            {
                try { sim.Faults.Add(FaultRule.Parse(f)); }
                catch (FormatException ex) { throw new UsageException($"--fault '{f}': {ex.Message}"); }
            }
            var sourceRules = new List<SourceRule>();
            foreach (var s in r.GetValue(sources) ?? [])
            {
                try { sourceRules.Add(SourceRule.Parse(s)); }
                catch (FormatException ex) { throw new UsageException($"--source '{s}': {ex.Message}"); }
            }
            foreach (var device in sim.Devices.Values)
                foreach (var rule in sourceRules) rule.ApplyTo(device.Data);

            var gate = new object();
            var requests = 0;
            if (!r.GetValue(quiet))
                sim.Activity += a => { lock (gate) output.WriteLine(Describe(a)); };
            sim.Activity += a => { if (a.Kind == ActivityKind.Request) Interlocked.Increment(ref requests); };

            var endpoints = new List<SimulatorEndpoint>();
            try
            {
                if (tcpText is not null)
                    endpoints.Add(sim.StartTcp(ParseListen(tcpText), ConnectionOptions.NetworkFraming(r.GetValue(serial.FramingOpt))));
                if (udpText is not null)
                    endpoints.Add(sim.StartUdp(ParseListen(udpText), ConnectionOptions.NetworkFraming(r.GetValue(serial.FramingOpt))));
                if (tlsText is not null)
                    endpoints.Add(sim.StartTls(ParseListen(tlsText), tlsServer!, ConnectionOptions.NetworkFraming(r.GetValue(serial.FramingOpt))));
                if (port is not null)
                {
                    var (settings, framing) = serial.GetSerialSettings(r, port);
                    endpoints.Add(await sim.StartSerialAsync(settings, framing));
                }

                lock (gate)
                {
                    output.WriteLine($"Simulating unit(s) {string.Join(", ", sim.Devices.Keys.Order())}: {deviceProfile?.Name ?? "generic device"}.");
                    foreach (var e in endpoints) output.WriteLine($"Listening: {e.Description}");
                    foreach (var f in sim.Faults.Rules) output.WriteLine($"Fault: {f}");
                    foreach (var s in sourceRules) output.WriteLine($"Source: {s}");
                    if (tlsServer is not null)
                    {
                        output.WriteLine($"TLS certificate: {tlsServer.Certificate.Subject}, client certificate {(tlsServer.RequireClientCertificate ? "required" : "optional")}.");
                        output.WriteLine(sim.Roles is { } rules ? $"Roles: {rules}" : "Roles: none set; any trusted client may do anything.");
                    }
                    output.WriteLine(r.GetValue(duration) > 0 ? $"Running for {r.GetValue(duration)} s." : "Press Ctrl+C to stop.");
                }

                var seconds = r.GetValue(duration);
                try
                {
                    await Task.WhenAny(
                        Task.Delay(seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan, ct),
                        Task.WhenAll(endpoints.Select(e => e.Completion)));
                }
                catch (OperationCanceledException) { }
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                throw new UsageException($"Can't listen: {ex.Message}");
            }
            finally
            {
                foreach (var e in endpoints) await e.StopAsync();
            }

            lock (gate) output.WriteLine($"Stopped after {requests} request(s).");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    internal static IEnumerable<byte> ParseUnits(IEnumerable<string> texts)
    {
        var seen = new SortedSet<byte>();
        foreach (var part in texts.SelectMany(t => t.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            var dash = part.IndexOf('-', 1);
            var from = Numbers.Parse(dash < 0 ? part : part[..dash], "--unit");
            var to = dash < 0 ? from : Numbers.Parse(part[(dash + 1)..], "--unit");
            if (from < 1 || to > 255 || to < from)
                throw new UsageException($"--unit '{part}': units are 1–255 (0 is broadcast; serial addresses are 1–247).");
            for (var u = from; u <= to; u++) seen.Add((byte)u);
        }
        return seen;
    }

    internal static IPEndPoint ParseListen(string text)
    {
        if (int.TryParse(text, out var onlyPort))
        {
            if (onlyPort is < 0 or > 65535) throw new UsageException($"Bad port '{text}'.");
            return new IPEndPoint(IPAddress.Any, onlyPort);
        }
        var (host, port) = ConnectionOptions.ParseHostPort(text);
        var address = host switch
        {
            "*" => IPAddress.Any,
            "localhost" => IPAddress.Loopback,
            _ => IPAddress.TryParse(host, out var a) ? a : throw new UsageException($"'{host}' is not an IP address of this computer."),
        };
        return new IPEndPoint(address, port);
    }

    internal static string Describe(SimulatorActivity a, string? endpoint = null)
    {
        var time = DateTime.Now.ToString("HH:mm:ss.fff") + (endpoint is null ? "" : $"  [{endpoint}]");
        switch (a.Kind)
        {
            case ActivityKind.Connected: return $"{time}  {a.Link} connected{(a.Note is null ? "" : $" ({a.Note})")}";
            case ActivityKind.Disconnected: return $"{time}  {a.Link} disconnected{(a.Note is null ? "" : $" ({a.Note})")}";
            case ActivityKind.FramingError: return $"{time}  {a.Link}  ! {a.Note} [{Convert.ToHexString(a.RequestAdu ?? [])}]";
        }

        var fc = a.RequestAdu is not null && a.Request is null ? "malformed request" : DescribeRequest(a.Request);
        var reply = a.ResponsePdu switch
        {
            null => "no reply",
            [var f, var code] when (f & FunctionCodeInfo.ExceptionFlag) != 0 => $"exception {code:X2} {(ExceptionCode)code}",
            _ => "OK",
        };
        if (a.ResponsePdu is not null && a.ResponseAdu is null) reply += " (not sent)";
        var faults = a.Faults.Count > 0 ? $"  [fault: {string.Join("; ", a.Faults)}]" : "";
        var note = a.Note is not null ? $"  ({a.Note})" : "";
        return $"{time}  {a.Link}  unit {a.UnitId}{(a.Broadcast ? " (broadcast)" : "")}  {fc} -> {reply}{faults}{note}";
    }

    private static string DescribeRequest(ModbusRequest? request)
    {
        if (request is null) return "?";
        var text = FunctionCodeInfo.Describe((byte)request.Function);
        var ranges = FaultInjector.AddressRanges(request).ToArray();
        if (ranges.Length > 0) text += " " + string.Join(", ", ranges.Select(r => r.Count == 1 ? $"@{r.Start}" : $"@{r.Start}+{r.Count}"));
        if (request is DiagnosticsRequest d) text += $" sub 0x{(ushort)d.SubFunction:X4} {d.SubFunction}";
        return text;
    }
}
