using System.CommandLine;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Tags;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Cli;

public static class ExitCodes
{
    public const int Ok = 0;
    public const int ExceptionResponse = 1;
    public const int NoValidReply = 2;
    public const int Usage = 3;
    /// <summary>A test sequence, compliance check or soak test ran and something failed.</summary>
    public const int TestsFailed = 4;
}

/// <summary>The <c>mbtb</c> command line. Output goes to the given writer so tests can capture it.</summary>
public static class CliApp
{
    public static Task<int> RunAsync(string[] args, TextWriter output, CancellationToken ct = default)
    {
        var root = Build(output);
        var config = new InvocationConfiguration { Output = output, Error = output };
        return root.Parse(args).InvokeAsync(config, ct);
    }

    public static RootCommand Build(TextWriter output)
    {
        Scripting.CSharpDeviceScripts.Register();
        var root = new RootCommand("Modbus Tool Box: test and troubleshoot Modbus RTU, ASCII and TCP devices.");
        root.Add(BuildRead(output));
        root.Add(BuildWrite(output));
        root.Add(BuildPorts(output));
        root.Add(SimulateCommand.Build(output));
        root.Add(EmulateCommand.BuildEmulate(output));
        root.Add(EmulateCommand.BuildProfile(output));
        root.Add(EmulateCommand.BuildLearn(output));
        root.Add(EmulateCommand.BuildSunSpec(output));
        root.Add(MonitorCommand.BuildMonitor(output));
        root.Add(MonitorCommand.BuildProxy(output));
        root.Add(MonitorCommand.BuildGateway(output));
        root.Add(DiscoveryCommand.BuildScan(output));
        root.Add(DiscoveryCommand.BuildDetect(output));
        root.Add(DiscoveryCommand.BuildSweep(output));
        root.Add(DiscoveryCommand.BuildProbe(output));
        root.Add(TestCommand.Build(output));
        root.Add(CertCommand.Build(output));
        root.Add(ProjectCommand.BuildPoll(output));
        root.Add(ProjectCommand.BuildProject(output));
        root.Add(ProjectCommand.BuildMap(output));
        root.Add(ServeCommand.BuildServe(output));
        root.Add(ServeCommand.BuildApi(output));
        return root;
    }

    /// <summary>Profile scripts run in-process with the user's permissions, so they need this flag.</summary>
    internal static Option<bool> AllowScriptsOption() => new("--allow-scripts")
    {
        Description = "Run the C# scripts of profiles. A script can do anything you can; read it first, and don't allow scripts from files you were sent.",
    };

    // ---------------- read ----------------

    private static Command BuildRead(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var type = new Option<string>("--type", "-t") { Description = "holding, input, coils or discrete.", DefaultValueFactory = _ => "holding" };
        type.AcceptOnlyFromAmong("holding", "input", "coils", "discrete");
        var address = new Option<string>("--address", "-a") { Description = "First address, 0-based protocol address (register 40001 is address 0).", DefaultValueFactory = _ => "0" };
        var count = new Option<int>("--count", "-c") { Description = "Number of values (registers for ascii; bits for coils/discrete).", DefaultValueFactory = _ => 1 };
        var format = new Option<string>("--format", "-f") { Description = "Register value format: " + string.Join(", ", ValueFormats.Names) + ".", DefaultValueFactory = _ => "u16" };
        format.AcceptOnlyFromAmong(ValueFormats.Names);
        var order = new Option<string>("--word-order", "-w") { Description = "Register order for 32/64-bit values: abcd (big-endian), cdab, badc, dcba.", DefaultValueFactory = _ => "abcd" };
        order.AcceptOnlyFromAmong(ValueFormats.WordOrderNames);
        var poll = new Option<int>("--poll", "-p") { Description = "Repeat every N ms until Ctrl+C (0 = read once)." };
        var times = new Option<int>("--times") { Description = "Stop polling after this many reads (0 = no limit)." };
        var proj = new ProjectOptions();
        var log = new LogOptions();
        var point = new Option<string[]>("--point") { Description = "Read profile points by name instead of an address (repeatable): scaled, typed, with units and enum labels. Needs --profile or a --device with a profile.", AllowMultipleArgumentsPerToken = false };
        var profile = new Option<string?>("--profile", "-P") { Description = "Profile for --point (library:id or a file). Default: the --device's." };

        var cmd = new Command("read", "Read coils, discrete inputs or registers, or profile points by name.");
        conn.AddTo(cmd);
        proj.AddTo(cmd);
        log.AddTo(cmd);
        foreach (var o in new Option[] { type, address, count, format, order, poll, times, point, profile }) cmd.Add(o);

        cmd.SetAction((r, ct) => Guard(output, async () =>
        {
            if (r.GetValue(point) is { Length: > 0 } names) return await ReadPointsAsync(r, conn, proj, log, profile, names, poll, times, output, ct);
            var start = Numbers.ParseUShort(r.GetValue(address)!, "--address");
            var n = r.GetValue(count);
            if (n < 1) throw new UsageException("--count must be at least 1.");
            var fmt = ValueFormats.Parse(r.GetValue(format)!);
            var wordOrder = ValueFormats.ParseWordOrder(r.GetValue(order)!);
            var kind = r.GetValue(type)!;
            var bits = kind is "coils" or "discrete";
            var quantity = bits || fmt == ValueFormat.Ascii ? n : n * ValueFormats.Width(fmt);
            if (quantity > ushort.MaxValue) throw new UsageException("Too many values.");

            ModbusRequest request = kind switch
            {
                "coils" => new ReadBitsRequest(FunctionCode.ReadCoils, start, (ushort)quantity),
                "discrete" => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, start, (ushort)quantity),
                "input" => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, start, (ushort)quantity),
                _ => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, start, (ushort)quantity),
            };
            WarnIfInvalid(output, request);

            await using var target = MasterTarget.Open(r, conn, proj, log, output);
            var (master, unit) = (target.Master, target.Unit);
            output.WriteLine($"{master.Transport.Description}, {master.Framing} framing, unit {unit}: {FunctionCodeInfo.Describe((byte)request.Function)} from {start}, quantity {quantity}");

            var interval = r.GetValue(poll);
            var limit = r.GetValue(times);
            var exit = ExitCodes.Ok;
            for (var i = 1; ; i++)
            {
                var t = await master.ExecuteAsync(unit, request, ct);
                exit = Report(output, t, master);
                if (t.Response is ReadBitsResponse b) PrintBits(output, start, b.Values);
                else if (t.Response is ReadRegistersResponse rr) PrintRegisters(output, start, rr.Values, fmt, wordOrder);

                if (interval <= 0 || (limit > 0 && i >= limit) || ct.IsCancellationRequested) break;
                try { await Task.Delay(interval, ct); } catch (OperationCanceledException) { break; }
            }
            return exit;
        }));
        return cmd;
    }

    // ---------------- write ----------------

    private static Command BuildWrite(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var type = new Option<string>("--type", "-t") { Description = "coil or register.", DefaultValueFactory = _ => "register" };
        type.AcceptOnlyFromAmong("coil", "register");
        var address = new Option<string>("--address", "-a") { Description = "First address, 0-based.", DefaultValueFactory = _ => "0" };
        var format = new Option<string>("--format", "-f") { Description = "How register values are given: " + string.Join(", ", ValueFormats.Names) + ".", DefaultValueFactory = _ => "u16" };
        format.AcceptOnlyFromAmong(ValueFormats.Names);
        var order = new Option<string>("--word-order", "-w") { Description = "Register order for 32/64-bit values.", DefaultValueFactory = _ => "abcd" };
        order.AcceptOnlyFromAmong(ValueFormats.WordOrderNames);
        var multiple = new Option<bool>("--multiple", "-m") { Description = "Always use FC 15/16, even for one coil or register." };
        var values = new Argument<string[]>("values") { Description = "Values to write (registers: decimal or 0x hex; coils: 1/0/on/off; a point: its value in engineering units, an enum label or text).", Arity = ArgumentArity.OneOrMore };
        var proj = new ProjectOptions();
        var log = new LogOptions();
        var point = new Option<string?>("--point") { Description = "Write a profile point by name: the value is scaled and encoded by the point's type. Needs --profile or a --device with a profile." };
        var profile = new Option<string?>("--profile", "-P") { Description = "Profile for --point (library:id or a file). Default: the --device's." };

        var cmd = new Command("write", "Write coils or holding registers, or a profile point by name.");
        conn.AddTo(cmd);
        proj.AddTo(cmd);
        log.AddTo(cmd);
        foreach (var o in new Option[] { type, address, format, order, multiple, point, profile }) cmd.Add(o);
        cmd.Add(values);

        cmd.SetAction((r, ct) => Guard(output, async () =>
        {
            var start = Numbers.ParseUShort(r.GetValue(address)!, "--address");
            var texts = r.GetValue(values)!;
            var forceMultiple = r.GetValue(multiple);

            ModbusRequest request;
            MasterTarget? opened = null;
            if (r.GetValue(point) is { } pointName)
            {
                if (texts.Length != 1) throw new UsageException("--point takes one value (quote text with spaces).");
                opened = MasterTarget.Open(r, conn, proj, log, output);
                var p = FindPoint(opened.LoadProfile(r.GetValue(profile)), pointName);
                try { request = TagMap.BuildWrite(p, texts[0], forceMultiple); }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException)
                {
                    await opened.DisposeAsync();
                    throw new UsageException(ex.Message);
                }
                start = p.Address;
                output.WriteLine($"{p.Name} = {texts[0]} → {p.Table} {p.Address}{(p.Width > 1 ? $"–{p.Address + p.Width - 1}" : "")}");
            }
            else if (r.GetValue(type) == "coil")
            {
                var coils = texts.Select(CliValues.ParseCoil).ToArray();
                request = coils.Length == 1 && !forceMultiple
                    ? WriteSingleCoilRequest.Create(start, coils[0])
                    : new WriteMultipleCoilsRequest(start, coils);
            }
            else
            {
                var fmt = ValueFormats.Parse(r.GetValue(format)!);
                var wordOrder = ValueFormats.ParseWordOrder(r.GetValue(order)!);
                var regs = texts.SelectMany(t => CliValues.Encode(t, fmt, wordOrder)).ToArray();
                request = regs.Length == 1 && !forceMultiple
                    ? new WriteSingleRegisterRequest(start, regs[0])
                    : new WriteMultipleRegistersRequest(start, regs);
            }
            WarnIfInvalid(output, request);

            await using var target = opened ?? MasterTarget.Open(r, conn, proj, log, output);
            var (master, unit) = (target.Master, target.Unit);
            output.WriteLine($"{master.Transport.Description}, {master.Framing} framing, unit {unit}: {FunctionCodeInfo.Describe((byte)request.Function)} at {start}");
            var t = await master.ExecuteAsync(unit, request, ct);
            var exit = Report(output, t, master);
            if (t.IsSuccess) output.WriteLine("Write confirmed.");
            return exit;
        }));
        return cmd;
    }

    /// <summary>read --point: reads the named points through a tag map and prints them.</summary>
    private static async Task<int> ReadPointsAsync(ParseResult r, ConnectionOptions conn, ProjectOptions proj, LogOptions log, Option<string?> profile,
        string[] names, Option<int> poll, Option<int> times, TextWriter output, CancellationToken ct)
    {
        await using var target = MasterTarget.Open(r, conn, proj, log, output);
        var p = target.LoadProfile(r.GetValue(profile)) ?? throw new UsageException("--point needs --profile or a --device with a profile.");
        var map = ProjectOptions.Lookup(() => TagMap.FromProfile(p, names));
        var master = target.Master;
        output.WriteLine($"{master.Transport.Description}, {master.Framing} framing, unit {target.Unit}: {map.Points.Count} point(s) of {p.Name} in {map.Blocks.Count} read(s)");
        var interval = r.GetValue(poll);
        var limit = r.GetValue(times);
        var exit = ExitCodes.Ok;
        for (var i = 1; ; i++)
        {
            exit = ExitCodes.Ok;
            foreach (var v in await map.ReadAsync(master, target.Unit, ct))
            {
                if (!v.IsOk) exit = Math.Max(exit, v.Error!.StartsWith("Exception", StringComparison.Ordinal) ? ExitCodes.ExceptionResponse : ExitCodes.NoValidReply);
                output.WriteLine($"{v.Point.Name,-28} {(v.IsOk ? v.Display : "! " + v.Error),-30} {(v.IsOk ? v.RawText : "")}");
            }
            if (interval <= 0 || (limit > 0 && i >= limit) || ct.IsCancellationRequested) break;
            try { await Task.Delay(interval, ct); } catch (OperationCanceledException) { break; }
        }
        return exit;
    }

    private static Engine.Emulation.PointDefinition FindPoint(Engine.Simulation.DeviceProfile? profile, string name)
    {
        if (profile is null) throw new UsageException("--point needs --profile or a --device with a profile.");
        return profile.Points.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"No point '{name}' in {profile.Name}. It has: {string.Join(", ", profile.Points.Select(p => p.Name).Take(20))}{(profile.Points.Count > 20 ? ", …" : "")}.");
    }

    // ---------------- ports ----------------

    private static Command BuildPorts(TextWriter output)
    {
        var cmd = new Command("ports", "List serial ports on this computer.");
        cmd.SetAction(_ =>
        {
            var ports = SerialTransport.AvailablePorts();
            if (ports.Length == 0) output.WriteLine("No serial ports found.");
            foreach (var p in ports) output.WriteLine(p);
            return ExitCodes.Ok;
        });
        return cmd;
    }

    // ---------------- shared ----------------

    internal static async Task<int> Guard(TextWriter output, Func<Task<int>> body)
    {
        try
        {
            return await body();
        }
        catch (UsageException ex)
        {
            output.WriteLine($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or System.Net.Sockets.SocketException or ArgumentException
            or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            output.WriteLine($"error: {ex.Message}");
            return ExitCodes.NoValidReply;
        }
    }

    private static void WarnIfInvalid(TextWriter output, ModbusRequest request)
    {
        if (request.Validate() is { } v)
            output.WriteLine($"warning: request breaks a spec limit, sending anyway: {v.Message}");
    }

    /// <summary>Prints the outcome line plus any stray frames or framing errors; returns the exit code.</summary>
    private static int Report(TextWriter output, ModbusTransaction t, ModbusMaster master)
    {
        foreach (var e in t.OtherEvents)
        {
            output.WriteLine(e switch
            {
                FramingError err => $"  ! {err.Kind}: {err.Message} [{Convert.ToHexString(err.Bytes)}]",
                FrameReceived f => $"  ! Ignored frame from unit {f.Frame.UnitId}" +
                                   (f.Frame.TransactionId is { } tid ? $" (transaction {tid})" : "") +
                                   $": {FunctionCodeInfo.Describe(f.Frame.FunctionCode)} [{Convert.ToHexString(f.Frame.Raw)}]",
                _ => $"  ! {e}",
            });
        }

        var rtt = t.RoundTrip is { } d ? $" in {d.TotalMilliseconds:0.0} ms" : "";
        var attempts = t.Attempts > 1 ? $" (attempt {t.Attempts})" : "";
        switch (t.Outcome)
        {
            case TransactionOutcome.Success:
                output.WriteLine($"OK{rtt}{attempts}");
                return ExitCodes.Ok;
            case TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse ex:
                var secure = master.Transport is TcpTransport { Tls: not null } && ex.Code == ExceptionCode.IllegalFunction
                    ? " On a [MB-SEC] link it can also mean our certificate's role isn't allowed this function." : "";
                output.WriteLine($"Exception 0x{(byte)ex.Code:X2} {ex.Code}{rtt}{attempts}: {ExplainException(ex.Code)}{secure}");
                return ExitCodes.ExceptionResponse;
            case TransactionOutcome.NoResponseExpected:
                output.WriteLine("Sent; no reply is expected (broadcast or listen-only).");
                return ExitCodes.Ok;
            default:
                output.WriteLine($"{t.Outcome}{attempts}: {t.Error}");
                return ExitCodes.NoValidReply;
        }
    }

    private static string ExplainException(ExceptionCode code) => code switch
    {
        ExceptionCode.IllegalFunction => "the device doesn't support this function.",
        ExceptionCode.IllegalDataAddress => "an address in the range doesn't exist on the device.",
        ExceptionCode.IllegalDataValue => "a value or quantity in the request isn't acceptable.",
        ExceptionCode.ServerDeviceFailure => "the device failed while performing the action.",
        ExceptionCode.Acknowledge => "accepted; the device needs more time to finish.",
        ExceptionCode.ServerDeviceBusy => "the device is busy; retry later.",
        ExceptionCode.MemoryParityError => "the device found a memory parity error in a file record.",
        ExceptionCode.GatewayPathUnavailable => "the gateway has no path to this unit.",
        ExceptionCode.GatewayTargetDeviceFailedToRespond => "the gateway got no reply from the target device.",
        _ => "non-standard exception code.",
    };

    private static void PrintBits(TextWriter output, ushort start, bool[] values)
    {
        for (var i = 0; i < values.Length; i++)
            output.WriteLine($"{start + i,7}  {(values[i] ? 1 : 0)}");
    }

    private static void PrintRegisters(TextWriter output, ushort start, ushort[] regs, ValueFormat fmt, Protocol.Data.WordOrder order)
    {
        if (fmt == ValueFormat.Ascii)
        {
            output.WriteLine($"{start,7}  {HexRegs(regs)}  {ValueFormats.Format(regs, fmt, order)}");
            return;
        }
        var width = ValueFormats.Width(fmt);
        for (var i = 0; i + width <= regs.Length; i += width)
        {
            var slice = regs.AsSpan(i, width);
            output.WriteLine($"{start + i,7}  {HexRegs(slice),-19}  {ValueFormats.Format(slice, fmt, order)}");
        }
    }

    private static string HexRegs(ReadOnlySpan<ushort> regs)
    {
        var parts = new string[regs.Length];
        for (var i = 0; i < regs.Length; i++) parts[i] = regs[i].ToString("X4");
        return string.Join(' ', parts);
    }
}
