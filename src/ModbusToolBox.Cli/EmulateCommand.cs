using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Cli;

/// <summary>
/// Device emulation (PLAN.md §3.3): <c>mbtb emulate</c> (plant files, or one profile on one link, or a replay),
/// <c>mbtb profile</c> (library, checking, JSON Schema), <c>mbtb learn</c> and <c>mbtb sunspec</c>.
/// </summary>
internal static class EmulateCommand
{
    // ---------------- emulate ----------------

    public static Command BuildEmulate(TextWriter output)
    {
        var plantArg = new Argument<string?>("plant") { Description = "Plant file (JSON). Or leave it out and use --profile with --tcp/--udp/--serial.", Arity = ArgumentArity.ZeroOrOne };
        var serial = new ConnectionOptions();
        var tcp = new Option<string?>("--tcp") { Description = "Without a plant file: listen for TCP masters on [address:]port." };
        var udp = new Option<string?>("--udp") { Description = "Without a plant file: listen for UDP requests on [address:]port." };
        var tls = new Option<string?>("--tls") { Description = "Without a plant file: listen for Modbus/TCP Security [MB-SEC] masters on [address:]port (normally 802). Needs --cert." };
        var tlsOpts = new TlsOptions();
        var profile = new Option<string?>("--profile", "-P") { Description = "Without a plant file: library:ID or a profile file (default: generic device)." };
        var units = new Option<string[]>("--unit", "-u")
        {
            Description = "Without a plant file: unit addresses (5, 1-4, 1,2,7). Default: the profile's own address, else 1.",
            AllowMultipleArgumentsPerToken = true,
        };
        var replay = new Option<string?>("--replay") { Description = "Without a plant file: replay the device side of this capture (pcap/pcapng) instead of running a profile." };
        var replayUnit = new Option<int?>("--replay-unit") { Description = "Unit in the capture to replay (default: the busiest)." };
        var fallback = new Option<bool>("--replay-fallback") { Description = "Answer requests the capture doesn't have from the profile instead of staying silent." };
        var faults = new Option<string[]>("--fault") { Description = "Fault to inject on top (same syntax as 'mbtb simulate'). Repeatable." };
        var duration = new Option<double>("--duration") { Description = "Stop after this many seconds (0 = run until Ctrl+C)." };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Don't log each request." };
        var status = new Option<double>("--status") { Description = "Print every device's state and point values this often (seconds)." };
        var project = new Option<string?>("--project") { Description = "Run the project's emulation (its plant file, or its profile on its listener)." };
        var allowScripts = CliApp.AllowScriptsOption();

        var cmd = new Command("emulate", "Run emulated devices from a plant file or a profile: points, state machines, write rules, quirks, scripts, replays.");
        cmd.Add(plantArg);
        foreach (var o in new Option[] { tcp, udp, serial.Serial, serial.FramingOpt, serial.Baud, serial.ParityOpt, serial.DataBits, serial.StopBits,
                     profile, units, replay, replayUnit, fallback, faults, duration, quiet, status, tls, project, allowScripts })
            cmd.Add(o);
        tlsOpts.AddServerOptions(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            PlantFile plant;
            if (r.GetValue(project) is { } projectPath)
            {
                if (r.GetValue(plantArg) is not null || r.GetValue(tcp) is not null || r.GetValue(udp) is not null || r.GetValue(tls) is not null || r.GetValue(serial.Serial) is not null || r.GetValue(profile) is not null)
                    throw new UsageException("Give --project, a plant file or --profile/--tcp/--udp/--tls/--serial, not more than one.");
                var proj = ProjectOptions.LoadFile(projectPath);
                try { plant = proj.LoadEmulationPlant() ?? throw new UsageException($"Project '{projectPath}' has no emulation setup (a plant, or a profile with listen settings)."); }
                catch (Exception ex) when (ex is FormatException or JsonException or IOException)
                {
                    throw new UsageException($"Project emulation: {ex.Message}");
                }
            }
            else if (r.GetValue(plantArg) is { } path)
            {
                if (r.GetValue(tcp) is not null || r.GetValue(udp) is not null || r.GetValue(tls) is not null || r.GetValue(serial.Serial) is not null || r.GetValue(profile) is not null)
                    throw new UsageException("Give a plant file or --profile/--tcp/--udp/--tls/--serial, not both.");
                try { plant = PlantFile.Load(path); }
                catch (Exception ex) when (ex is FormatException or JsonException or IOException)
                {
                    throw new UsageException($"Plant '{path}': {ex.Message}");
                }
            }
            else plant = QuickPlant(r, serial, tcp, udp, tls, tlsOpts, profile, units, replay, replayUnit, fallback);

            if (r.GetValue(faults) is { Length: > 0 } extra)
                plant = plant with { Endpoints = [.. plant.Endpoints.Select(e => e with { Faults = [.. e.Faults ?? [], .. extra] })] };

            PlantRunner runner;
            DeviceScripts.TrustAll = r.GetValue(allowScripts);
            try { runner = await PlantRunner.StartAsync(plant); }
            catch (Exception ex) when (ex is FormatException or JsonException or FileNotFoundException or InvalidDataException)
            {
                throw new UsageException(ex.Message);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                throw new UsageException($"Can't listen: {ex.Message}");
            }

            var gate = new object();
            var requests = 0;
            if (!r.GetValue(quiet))
                runner.Activity += (e, a) => { lock (gate) output.WriteLine(SimulateCommand.Describe(a, runner.Endpoints.Count > 1 ? e.Name : null)); };
            runner.Activity += (_, a) => { if (a.Kind == ActivityKind.Request) Interlocked.Increment(ref requests); };

            await using (runner)
            {
                lock (gate)
                {
                    output.WriteLine($"Plant: {plant.Name}");
                    foreach (var e in runner.Endpoints)
                    {
                        output.WriteLine($"  {e.Endpoint.Description}");
                        foreach (var (def, device) in e.Devices)
                        {
                            var what = device.Replay is { } rs ? $"replay of {def.Replay} ({rs.Exchanges.Count} exchanges)" : device.Profile.Name;
                            output.WriteLine($"    unit {device.UnitId}: {def.Name ?? what}{(def.Name is null ? "" : $" — {what}")}");
                            if (device.Runtime?.Script is { } script) output.WriteLine($"      script {script.ScriptPath}");
                            foreach (var q in device.Profile.Quirks) output.WriteLine($"      quirk {q}: {q.Breaks}");
                            if (device.Profile.Draft) output.WriteLine("      draft profile: not yet verified against the real device.");
                        }
                    }
                    var seconds = r.GetValue(duration);
                    output.WriteLine(seconds > 0 ? $"Running for {seconds} s." : "Press Ctrl+C to stop.");
                }

                using var statusTimer = r.GetValue(status) is > 0 and var every
                    ? new Timer(_ => { lock (gate) PrintStatus(output, runner); }, null, TimeSpan.FromSeconds(every), TimeSpan.FromSeconds(every))
                    : null;
                try
                {
                    var seconds = r.GetValue(duration);
                    await Task.WhenAny(
                        Task.Delay(seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan, ct),
                        Task.WhenAll(runner.Endpoints.Select(e => e.Endpoint.Completion)));
                }
                catch (OperationCanceledException) { }
            }

            lock (gate)
            {
                output.WriteLine($"Stopped after {requests} request(s).");
                foreach (var (_, device) in runner.Endpoints.SelectMany(e => e.Devices))
                    if (device.Replay is { } rs)
                        output.WriteLine($"  unit {device.UnitId}: replayed {rs.Played}, unmatched {rs.Misses}.");
            }
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    private static PlantFile QuickPlant(ParseResult r, ConnectionOptions serial, Option<string?> tcp, Option<string?> udp, Option<string?> tls, TlsOptions tlsOpts,
        Option<string?> profile, Option<string[]> units, Option<string?> replay, Option<int?> replayUnit, Option<bool> fallback)
    {
        var tcpText = r.GetValue(tcp);
        var udpText = r.GetValue(udp);
        var tlsText = r.GetValue(tls);
        var port = r.GetValue(serial.Serial);
        if (new[] { tcpText, udpText, tlsText, port }.Count(x => x is not null) != 1)
            throw new UsageException("Give a plant file, or exactly one of --tcp, --udp, --tls or --serial (with --profile or --replay).");
        if (tlsText is not null && r.GetValue(tlsOpts.Cert) is null)
            throw new UsageException("--tls needs --cert (make test certificates with 'mbtb cert make').");
        _ = tlsOpts.GetRoles(r); // bad role rules are usage errors

        var profileRef = r.GetValue(profile);
        DeviceProfile resolved;
        try { resolved = ProfileLibrary.Resolve(profileRef, Directory.GetCurrentDirectory()); }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException)
        {
            throw new UsageException($"--profile '{profileRef}': {ex.Message}");
        }
        var unitList = r.GetValue(units) is { Length: > 0 } texts
            ? SimulateCommand.ParseUnits(texts).ToList()
            : [resolved.Link.DefaultUnitId ?? 1];
        if (r.GetValue(replay) is not null && unitList.Count != 1) throw new UsageException("--replay emulates one unit.");
        if (r.GetValue(replayUnit) is { } ru && ru is < 1 or > 255) throw new UsageException("--replay-unit: 1–255.");

        var parity = r.GetValue(serial.ParityOpt) ?? "even";
        var endpoint = new PlantEndpoint
        {
            Tcp = tcpText,
            Udp = udpText,
            Tls = tlsText,
            Security = tlsText is null ? null : new PlantSecurity
            {
                Certificate = r.GetValue(tlsOpts.Cert),
                Key = r.GetValue(tlsOpts.Key),
                Password = r.GetValue(tlsOpts.Password),
                ClientCa = r.GetValue(tlsOpts.Ca),
                RequireClientCertificate = !r.GetValue(tlsOpts.NoClientCert),
                Roles = r.GetValue(tlsOpts.Roles) is { Length: > 0 } rules ? [.. rules] : null,
            },
            Serial = port,
            BaudRate = r.GetValue(serial.Baud),
            Parity = parity,
            DataBits = r.GetValue(serial.DataBits),
            StopBits = r.GetValue(serial.StopBits),
            Framing = r.GetValue(serial.FramingOpt),
            Devices = [.. unitList.Select(u => new PlantDevice
            {
                Unit = u,
                Profile = profileRef,
                Replay = r.GetValue(replay),
                ReplayUnit = (byte?)r.GetValue(replayUnit),
                ReplayFallback = r.GetValue(fallback),
            })],
        };
        var plant = new PlantFile { Name = resolved.Name, Endpoints = [endpoint], BaseDirectory = Directory.GetCurrentDirectory() };
        if (plant.Validate() is { Count: > 0 } errors) throw new UsageException(string.Join(" ", errors));
        return plant;
    }

    private static void PrintStatus(TextWriter output, PlantRunner runner)
    {
        output.WriteLine($"--- {DateTime.Now:HH:mm:ss}");
        foreach (var e in runner.Endpoints)
        {
            foreach (var (_, device) in e.Devices)
            {
                if (device.Runtime is not { } rt) continue;
                rt.Refresh();
                output.WriteLine($"unit {device.UnitId}{(rt.State.Length > 0 ? $" [{rt.State}]" : "")}: " +
                                 string.Join(", ", rt.Snapshot().Take(12).Select(s => $"{s.Point.Name}={s.Value}")) +
                                 (rt.Points.Count > 12 ? $", … ({rt.Points.Count} points)" : ""));
            }
        }
    }

    // ---------------- profile ----------------

    public static Command BuildProfile(TextWriter output)
    {
        var outputFile = new Option<string?>("--output", "-o") { Description = "Write to this file instead of the console." };
        var cmd = new Command("profile", "Device profiles: without a subcommand, print the generic device profile as a starting point.");
        cmd.Add(outputFile);
        cmd.SetAction(r => Write(output, r.GetValue(outputFile), DeviceProfile.Generic().ToJson()));

        var list = new Command("list", "List the profile library (built in, plus the folder in MBTB_PROFILES).");
        list.SetAction(_ =>
        {
            foreach (var p in ProfileLibrary.List())
            {
                output.WriteLine($"library:{p.Id,-34} {p.Name}{(p.BuiltIn ? "" : $"  ({p.Path})")}");
                if (p.Description is { } d) output.WriteLine($"    {d}");
            }
            return ExitCodes.Ok;
        });
        cmd.Add(list);

        var showArg = new Argument<string>("profile") { Description = "library:ID, a library ID or a profile file." };
        var showOut = new Option<string?>("--output", "-o") { Description = "Write to this file instead of the console." };
        var show = new Command("show", "Print a profile as JSON (e.g. to copy a library profile and change it).") { showArg, showOut };
        show.SetAction(r => CliApp.Guard(output, () =>
        {
            var reference = r.GetValue(showArg)!;
            string json;
            if (File.Exists(reference)) json = File.ReadAllText(reference);
            else
            {
                try { json = ProfileLibrary.ReadJson(reference); }
                catch (FileNotFoundException ex) { throw new UsageException(ex.Message); }
            }
            return Task.FromResult(Write(output, r.GetValue(showOut), json));
        }));
        cmd.Add(show);

        var files = new Argument<string[]>("files") { Description = "Profile files (or library:ID) to check.", Arity = ArgumentArity.OneOrMore };
        var check = new Command("check", "Load and check profiles; print what each one emulates.") { files };
        check.SetAction(r =>
        {
            var failed = 0;
            foreach (var f in r.GetValue(files)!)
            {
                try
                {
                    var p = ProfileLibrary.Resolve(f, Directory.GetCurrentDirectory());
                    DeviceScripts.Check(p); // compiles only; nothing in the script runs
                    output.WriteLine($"{f}: OK — {Summarise(p)}");
                    if (DeviceScripts.PathOf(p) is { } script) output.WriteLine($"  script {script} compiles; it runs only with --allow-scripts.");
                    foreach (var q in p.Quirks) output.WriteLine($"  quirk {q}: {q.Breaks}");
                    if (p.Draft) output.WriteLine("  draft: not yet verified against the real device.");
                }
                catch (Exception ex) when (ex is FormatException or JsonException or IOException)
                {
                    failed++;
                    output.WriteLine($"{f}: {ex.Message}");
                }
            }
            return failed == 0 ? ExitCodes.Ok : ExitCodes.Usage;
        });
        cmd.Add(check);

        var plantSchema = new Option<bool>("--plant") { Description = "The plant file schema instead of the profile schema." };
        var schemaOut = new Option<string?>("--output", "-o") { Description = "Write to this file instead of the console." };
        var schema = new Command("schema", "Print the JSON Schema for profiles (or plant files), for editors that check JSON.") { plantSchema, schemaOut };
        schema.SetAction(r => Write(output, r.GetValue(schemaOut), r.GetValue(plantSchema) ? ProfileSchema.Plant() : ProfileSchema.DeviceProfile()));
        cmd.Add(schema);
        return cmd;
    }

    internal static string Summarise(DeviceProfile p)
    {
        var parts = new List<string> { p.Name, $"{p.Points.Count} point(s)", $"{p.Blocks.Count} block(s)" };
        if (p.StateMachine is { } sm) parts.Add($"states {string.Join("/", sm.States.Select(s => s.Name))}");
        if (p.OnWrite.Count > 0) parts.Add($"{p.OnWrite.Count} write rule(s)");
        if (p.Quirks.Count > 0) parts.Add($"{p.Quirks.Count} quirk(s)");
        if (p.Link.SupportedFunctions is { } fcs) parts.Add("FC " + string.Join(",", fcs.Select(f => f.ToString("X2", CultureInfo.InvariantCulture))));
        return string.Join("; ", parts);
    }

    private static int Write(TextWriter output, string? path, string text)
    {
        if (path is null)
        {
            output.WriteLine(text);
            return ExitCodes.Ok;
        }
        File.WriteAllText(path, text);
        output.WriteLine($"Wrote {path}.");
        return ExitCodes.Ok;
    }

    // ---------------- learn ----------------

    public static Command BuildLearn(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var capture = new Option<string?>("--capture") { Description = "Learn from a capture (pcap/pcapng, e.g. saved from the proxy) instead of a live device." };
        var range = new Option<string>("--range") { Description = "Live: addresses to explore, e.g. 0-9999.", DefaultValueFactory = _ => "0-65535" };
        var stride = new Option<int>("--stride") { Description = "Live: spacing of the first pass of single reads.", DefaultValueFactory = _ => 100 };
        var max = new Option<int>("--max-requests") { Description = "Live: request limit per table.", DefaultValueFactory = _ => 3000 };
        var noValues = new Option<bool>("--no-values") { Description = "Live: don't read the current values." };
        var name = new Option<string?>("--name") { Description = "Profile name (default: from the device identity)." };
        var outputFile = new Option<string>("--output", "-o") { Description = "Profile file to write.", Required = true };

        var cmd = new Command("learn", "Build a draft profile from a real device (discovery probe + values) or from a capture of its traffic. Live learning never writes.");
        conn.AddTo(cmd);
        foreach (var o in new Option[] { capture, range, stride, max, noValues, name, outputFile }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            DeviceProfile profile;
            var unit = conn.GetUnit(r);
            if (r.GetValue(capture) is { } file)
            {
                if (!File.Exists(file)) throw new UsageException($"Capture '{file}' not found.");
                var monitor = new Engine.Monitoring.BusMonitor();
                try { Engine.Monitoring.PacketAnalyzer.AnalyzeFile(file, monitor); }
                catch (InvalidDataException ex) { throw new UsageException($"Capture '{file}': {ex.Message}"); }
                var units = ReplayScript.Units(monitor.Records);
                if (!units.Contains(unit))
                    throw new UsageException($"The capture has no requests for unit {unit}{(units.Count > 0 ? $"; it has {string.Join(", ", units)}" : "")}. Use --unit.");
                profile = ProfileLearner.FromRecords(monitor.Records, unit, r.GetValue(name));
            }
            else
            {
                var text = r.GetValue(range)!;
                var dash = text.IndexOf('-', 1);
                if (dash < 0) throw new UsageException("--range: use FIRST-LAST, e.g. 0-9999.");
                var first = Numbers.ParseUShort(text[..dash], "--range");
                var last = Numbers.ParseUShort(text[(dash + 1)..], "--range");
                if (last < first) throw new UsageException("--range: the range is backwards.");
                await using var master = conn.CreateMaster(r, output);
                profile = await ProfileLearner.LearnAsync(master, unit, new LearnOptions
                {
                    Name = r.GetValue(name),
                    ReadValues = !r.GetValue(noValues),
                    Probe = new ProbeOptions { RangeStart = first, RangeEnd = last, Stride = Math.Max(1, r.GetValue(stride)), MaxRequestsPerTable = Math.Max(10, r.GetValue(max)) },
                }, m => output.WriteLine($"  {m}"), ct);
                if (profile.Blocks.Count == 0 && profile.Link.SupportedFunctions is null)
                {
                    output.WriteLine("Nothing answered; no profile written.");
                    return ExitCodes.NoValidReply;
                }
            }
            var path = r.GetValue(outputFile)!;
            profile.Save(path);
            output.WriteLine($"Wrote {path}: {Summarise(profile)}. It's a draft: name the points and check it against the device.");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    // ---------------- sunspec ----------------

    public static Command BuildSunSpec(TextWriter output)
    {
        var models = new Option<string[]>("--model", "-m")
        {
            Description = "Model number (built in: see --list) or a model JSON file from the SunSpec models repository, in chain order. Model 1 is added first if missing.",
            AllowMultipleArgumentsPerToken = true,
        };
        var baseAddress = new Option<int>("--base") { Description = "Base address of the \"SunS\" marker: 40000 (usual), 0 or 50000.", DefaultValueFactory = _ => 40000 };
        var set = new Option<string[]>("--set")
        {
            Description = "Start value: MODEL.POINT=VALUE, e.g. 1.Mn=Acme or 103.W_SF=-1 103.W=2500 (engineering units). Repeatable.",
            AllowMultipleArgumentsPerToken = true,
        };
        var name = new Option<string?>("--name") { Description = "Profile name." };
        var list = new Option<bool>("--list") { Description = "List the built-in model definitions." };
        var outputFile = new Option<string?>("--output", "-o") { Description = "Profile file to write (default: print)." };

        var cmd = new Command("sunspec", "Build a profile for a SunSpec device (inverter, meter, battery) from SunSpec model definitions.");
        foreach (var o in new Option[] { models, baseAddress, set, name, list, outputFile }) cmd.Add(o);
        cmd.SetAction(r => CliApp.Guard(output, () =>
        {
            if (r.GetValue(list))
            {
                foreach (var id in SunSpec.BuiltInModels)
                {
                    var m = SunSpec.BuiltIn(id);
                    output.WriteLine($"{id,5}  {m.Label ?? m.Name}  (length {m.Length()})");
                }
                return Task.FromResult(ExitCodes.Ok);
            }
            var specs = r.GetValue(models) ?? [];
            if (specs.Length == 0) throw new UsageException("Give at least one --model (e.g. --model 103), or --list.");
            if (r.GetValue(baseAddress) is < 0 or > 65533) throw new UsageException("--base must be 0–65533.");

            var loaded = new List<SunSpecModel>();
            foreach (var s in specs)
            {
                try { loaded.Add(SunSpec.Load(s)); }
                catch (Exception ex) when (ex is FormatException or JsonException or IOException)
                {
                    throw new UsageException($"--model {s}: {ex.Message}");
                }
            }
            if (loaded[0].Id != 1) loaded.Insert(0, SunSpec.BuiltIn(1));

            var values = loaded.ToDictionary(m => m.Id, _ => new Dictionary<string, string>());
            foreach (var item in r.GetValue(set) ?? [])
            {
                var eq = item.IndexOf('=');
                var dot = item.IndexOf('.');
                if (eq < 0 || dot < 0 || dot > eq)
                    throw new UsageException($"--set '{item}': use MODEL.POINT=VALUE, e.g. 103.W=2500.");
                var modelText = item[..dot].TrimStart('M', 'm');
                if (!int.TryParse(modelText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var modelId) || !values.TryGetValue(modelId, out var map))
                    throw new UsageException($"--set '{item}': model {item[..dot]} isn't in the chain.");
                map[item[(dot + 1)..eq]] = item[(eq + 1)..];
            }

            DeviceProfile profile;
            try
            {
                profile = SunSpec.BuildProfile(r.GetValue(name) ?? $"SunSpec device (models {string.Join(", ", loaded.Select(m => m.Id))})",
                    [.. loaded.Select(m => new SunSpecModelInstance(m) { Values = values[m.Id] })], (ushort)r.GetValue(baseAddress));
                profile = DeviceProfile.FromJson(profile.ToJson()); // check it the way files are checked
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                throw new UsageException(ex.Message);
            }
            return Task.FromResult(Write(output, r.GetValue(outputFile), profile.ToJson()));
        }));
        return cmd;
    }
}
