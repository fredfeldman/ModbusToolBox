using System.CommandLine;
using System.Globalization;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Testing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb test run|compliance|soak|schema</c>: test automation and compliance (PLAN.md §3.8).</summary>
internal static class TestCommand
{
    public static Command Build(TextWriter output)
    {
        var cmd = new Command("test", "Run test sequences, the built-in compliance check or a soak test; write JUnit XML or HTML reports.");
        cmd.Add(BuildRun(output));
        cmd.Add(BuildCompliance(output));
        cmd.Add(BuildSoak(output));
        cmd.Add(BuildSchema(output));
        return cmd;
    }

    /// <summary>Connection options, a nullable unit and report files, shared by the three runners.</summary>
    private sealed class Common
    {
        public readonly ConnectionOptions Conn = new();
        public readonly Option<string?> Unit = new("--unit", "-u") { Description = "Slave address / Unit ID." };
        public readonly Option<string[]> Reports = new("--report", "-r")
        {
            Description = "Write the report here: .xml for JUnit (CI), .html for people. Repeat for both.",
            AllowMultipleArgumentsPerToken = false,
        };
        public readonly Option<bool> Quiet = new("--quiet", "-q") { Description = "Print only failures and the summary." };

        public void AddTo(Command cmd)
        {
            foreach (var o in new Option[] { Conn.Tcp, Conn.Udp, Conn.Serial, Conn.FramingOpt, Conn.Baud, Conn.ParityOpt, Conn.DataBits, Conn.StopBits, Unit, Conn.Timeout, Conn.Retries, Conn.Trace, Reports, Quiet })
                cmd.Add(o);
        }

        public byte? GetUnit(ParseResult r)
        {
            if (r.GetValue(Unit) is not { } text) return null;
            var v = Numbers.Parse(text, "--unit");
            return v is >= 0 and <= 255 ? (byte)v : throw new UsageException($"--unit {v} is outside 0–255.");
        }

        public string[] ReportPaths(ParseResult r)
        {
            var paths = r.GetValue(Reports) ?? [];
            foreach (var p in paths)
                if (Path.GetExtension(p).ToLowerInvariant() is not (".xml" or ".html" or ".htm"))
                    throw new UsageException($"--report {p}: use a .xml (JUnit) or .html file.");
            return paths;
        }

        public Action<TestCaseResult> Printer(ParseResult r, TextWriter output)
        {
            var quiet = r.GetValue(Quiet);
            return c =>
            {
                if (quiet && c.Status is TestStatus.Passed or TestStatus.Skipped) return;
                output.WriteLine(c.ToString() + (c.SpecRef is { } s && c.Status == TestStatus.Failed ? $" {s}" : ""));
                if (c.Status is TestStatus.Failed or TestStatus.Error)
                    foreach (var d in c.Details) output.WriteLine($"        {d}");
            };
        }

        public int Finish(ParseResult r, TextWriter output, TestReport report)
        {
            foreach (var n in report.Notes) output.WriteLine($"note: {n}");
            output.WriteLine(report.Summary);
            foreach (var p in ReportPaths(r))
            {
                report.Save(p);
                output.WriteLine($"Report written to {p}.");
            }
            return report.Success ? ExitCodes.Ok : ExitCodes.TestsFailed;
        }
    }

    // ---------------- run ----------------

    private static Command BuildRun(TextWriter output)
    {
        var c = new Common();
        var file = new Argument<string?>("sequence") { Description = "Test sequence file (.json). With --project it may be left out: the project's sequence is run.", Arity = ArgumentArity.ZeroOrOne };
        var check = new Option<bool>("--check") { Description = "Only load and check the sequence; don't connect." };
        var project = new Option<string?>("--project") { Description = "Project file: its Tests connection, unit and sequence are used unless given here." };
        var cmd = new Command("run", "Run a test sequence: steps of request → expected value, exception or time limit. Exit code 4 when a step fails.");
        cmd.Add(file);
        cmd.Add(check);
        cmd.Add(project);
        c.AddTo(cmd);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var proj = r.GetValue(project) is { } pp ? ProjectOptions.LoadFile(pp) : null;
            var path = r.GetValue(file)
                       ?? (proj?.Tests?.DefaultSequence is { } ps ? proj.Resolve(ps) : null)
                       ?? throw new UsageException(proj is null ? "Give a sequence file." : "The project has no test sequence chosen; give a sequence file.");
            var seq = LoadSequence(path);
            var steps = Count(seq.Steps);
            output.WriteLine($"{seq.Name}: {steps} request step(s){(seq.Profile is { } p ? $", profile {p}" : "")}.");
            if (r.GetValue(check)) return ExitCodes.Ok;
            c.ReportPaths(r);

            // The sequence's timeout applies unless --timeout is given.
            TimeSpan? timeout = seq.TimeoutMs is { } ms && r.GetResult(c.Conn.Timeout) is null or { Implicit: true } ? TimeSpan.FromMilliseconds(ms) : null;
            await using var master = proj is not null && !c.Conn.HasLink(r) ? ProjectMaster(proj, r, c, output, timeout) : c.Conn.CreateMaster(r, output, timeout);
            var unit = c.GetUnit(r) ?? (proj?.Tests is { } pt ? (byte)pt.Unit : null);
            output.WriteLine($"{master.Transport.Description}, {master.Framing} framing, unit {unit ?? seq.Unit}.");
            var report = await TestSequenceRunner.RunAsync(seq, master, unit, c.Printer(r, output), ct);
            return c.Finish(r, output, report);
        }));
        return cmd;

        static int Count(List<TestStep> steps) =>
            steps.Sum(s => s.Repeat is { } n ? n * Count(s.Steps ?? []) : s.Read is not null || s.Write is not null || s.Raw is not null ? 1 : 0);
    }

    /// <summary>A master on the project's Tests connection (else the master's, else the only one).</summary>
    private static ModbusMaster ProjectMaster(Project.ProjectFile project, ParseResult r, Common c, TextWriter output, TimeSpan? timeout)
    {
        var conn = ProjectOptions.Lookup(() => project.Tests?.Connection is { } name ? project.GetConnection(name)
            : project.DefaultConnection() ?? throw new KeyNotFoundException("The project names no connection for tests; give --tcp/--serial/…"));
        if (timeout is null && r.GetResult(c.Conn.Timeout) is { Implicit: false }) timeout = TimeSpan.FromMilliseconds(r.GetValue(c.Conn.Timeout));
        ModbusMaster master;
        try { master = conn.CreateMaster(project.BaseDirectory, timeout); }
        catch (Exception ex) when (ex is FormatException or IOException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            throw new UsageException($"Connection '{conn.Name}': {ex.Message}");
        }
        if (r.GetValue(c.Conn.Trace)) ConnectionOptions.AttachTrace(master, output);
        return master;
    }

    private static TestSequence LoadSequence(string path)
    {
        try
        {
            return TestSequence.Load(path);
        }
        catch (FileNotFoundException)
        {
            throw new UsageException($"Sequence file '{path}' not found.");
        }
        catch (FormatException ex)
        {
            throw new UsageException(ex.Message);
        }
    }

    // ---------------- compliance ----------------

    private static Command BuildCompliance(TextWriter output)
    {
        var c = new Common();
        var address = new Option<string>("--address", "-a") { Description = "An address the device answers (holding register unless --input).", DefaultValueFactory = _ => "0" };
        var input = new Option<bool>("--input") { Description = "The address is an input register (FC 04), for devices without holding registers." };
        var unmapped = new Option<string?>("--unmapped") { Description = "An address outside the device's map, to check exception 02." };
        var writes = new Option<bool>("--allow-writes") { Description = "Also check FC 06/16 echo and malformed writes. Writes back only the value just read." };
        var samples = new Option<int>("--samples") { Description = "Reads timed for the reply-time check.", DefaultValueFactory = _ => 20 };
        var maxReply = new Option<int?>("--max-reply") { Description = "Slowest acceptable reply in ms (default: the timeout)." };

        var cmd = new Command("compliance",
            "Check a device against the Modbus specs: exception codes for bad function/address/quantity, quantity limits, one reply per request, " +
            "silence on bad CRC/LRC and broadcast reads (serial), MBAP echo (TCP), reply time. Reads only unless --allow-writes.");
        c.AddTo(cmd);
        foreach (var o in new Option[] { address, input, unmapped, writes, samples, maxReply }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            c.ReportPaths(r);
            var options = new ComplianceOptions
            {
                Unit = c.GetUnit(r) ?? 1,
                Address = Numbers.ParseUShort(r.GetValue(address)!, "--address"),
                Table = r.GetValue(input) ? DataTable.InputRegisters : DataTable.HoldingRegisters,
                UnmappedAddress = r.GetValue(unmapped) is { } u ? Numbers.ParseUShort(u, "--unmapped") : null,
                AllowWrites = r.GetValue(writes),
                TimingSamples = Math.Max(1, r.GetValue(samples)),
                MaxReplyTime = r.GetValue(maxReply) is { } m ? TimeSpan.FromMilliseconds(m) : null,
            };
            await using var master = c.Conn.CreateMaster(r, output);
            output.WriteLine($"Compliance check on {master.Transport.Description}, {master.Framing} framing, unit {options.Unit}…");
            var report = await ComplianceCheck.RunAsync(master, options, c.Printer(r, output), ct);
            return c.Finish(r, output, report);
        }));
        return cmd;
    }

    // ---------------- soak ----------------

    private static Command BuildSoak(TextWriter output)
    {
        var c = new Common();
        var reads = new Option<string[]>("--read") { Description = "What to poll, table:address[:count] (holding, input, coils, discrete). Repeat for several; they're sent in turn. Default holding:0:10." };
        var duration = new Option<string?>("--duration", "-d") { Description = "How long, e.g. 90s, 15m, 8h or 1h30m. With neither this nor --count, runs until Ctrl+C." };
        var count = new Option<long?>("--count", "-n") { Description = "Stop after this many requests." };
        var interval = new Option<int>("--interval") { Description = "Pause between requests in ms.", DefaultValueFactory = _ => 0 };
        var minSuccess = new Option<double>("--min-success") { Description = "Pass when at least this % of requests is answered.", DefaultValueFactory = _ => 99.9 };
        var maxP99 = new Option<double?>("--max-p99") { Description = "Pass only when the 99th percentile reply time is at most this many ms." };
        var failOnExceptions = new Option<bool>("--fail-on-exceptions") { Description = "Fail on any exception response." };
        var progress = new Option<int>("--progress") { Description = "Print statistics every N seconds (0 = never).", DefaultValueFactory = _ => 10 };

        var cmd = new Command("soak", "Poll for a long time and report success rate, reply time min/avg/max/percentiles, errors by type and hints. Ctrl+C ends early with a report.");
        c.AddTo(cmd);
        foreach (var o in new Option[] { reads, duration, count, interval, minSuccess, maxP99, failOnExceptions, progress }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            c.ReportPaths(r);
            var unit = c.GetUnit(r) ?? 1;
            var texts = r.GetValue(reads) is { Length: > 0 } t ? t : ["holding:0:10"];
            List<SoakRequest> requests;
            try { requests = [.. texts.Select(x => SoakRequest.Parse(x, unit))]; }
            catch (FormatException ex) { throw new UsageException($"--read {ex.Message}"); }
            var every = r.GetValue(progress);
            var options = new SoakOptions
            {
                Requests = requests,
                Duration = r.GetValue(duration) is { } d ? ParseDuration(d) : null,
                Count = r.GetValue(count) is { } n ? n < 1 ? throw new UsageException("--count must be at least 1.") : n : null,
                Interval = TimeSpan.FromMilliseconds(Math.Max(0, r.GetValue(interval))),
                MinSuccessPercent = r.GetValue(minSuccess) is var ms and >= 0 and <= 100 ? ms : throw new UsageException("--min-success must be 0–100."),
                MaxP99Ms = r.GetValue(maxP99),
                FailOnExceptions = r.GetValue(failOnExceptions),
                ProgressInterval = every > 0 ? TimeSpan.FromSeconds(every) : TimeSpan.MaxValue,
                BaudRate = r.GetValue(c.Conn.Serial) is not null ? r.GetValue(c.Conn.Baud) : null,
            };
            await using var master = c.Conn.CreateMaster(r, output);
            output.WriteLine($"Soak test on {master.Transport.Description}, {master.Framing} framing: {string.Join("; ", requests)}" +
                $"{(options.Duration is { } dd ? $" for {dd}" : "")}{(options.Count is { } cc ? $", {cc} requests" : "")}{(options.Duration is null && options.Count is null ? " until Ctrl+C" : "")}.");
            var report = await SoakTest.RunAsync(master, options, s => output.WriteLine($"  {SoakTest.FormatDuration(s.Elapsed)}  {s}"), ct: ct);
            foreach (var section in report.Sections)
            {
                output.WriteLine($"{section.Title}:");
                foreach (var row in section.Rows) output.WriteLine($"  {string.Join("  ", row.Select((v, i) => i == 0 ? v.PadRight(28) : v))}");
            }
            foreach (var cs in report.Cases) output.WriteLine(cs.ToString());
            return c.Finish(r, output, report);
        }));
        return cmd;
    }

    /// <summary>90, 90s, 15m, 8h, 1h30m or hh:mm:ss.</summary>
    internal static TimeSpan ParseDuration(string text)
    {
        try { return SoakOptions.ParseDuration(text); }
        catch (FormatException ex) { throw new UsageException($"--duration {ex.Message}"); }
    }

    // ---------------- schema ----------------

    private static Command BuildSchema(TextWriter output)
    {
        var cmd = new Command("schema", "Print the JSON Schema for test sequence files.");
        cmd.SetAction(_ =>
        {
            output.WriteLine(ProfileSchema.TestSequence());
            return ExitCodes.Ok;
        });
        return cmd;
    }
}
