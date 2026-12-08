using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Logging;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Tags;
using ModbusToolBox.Project;

namespace ModbusToolBox.Cli;

/// <summary>--project, --connection and --device: take a master's link, unit and profile from a project file.</summary>
internal sealed class ProjectOptions
{
    public readonly Option<string?> Project = new("--project") { Description = "Project file: the connection, unit and profile come from it unless given here." };
    public readonly Option<string?> Connection = new("--connection") { Description = "Connection of the project (default: the device's, the master's, or the only one)." };
    public readonly Option<string?> Device = new("--device", "-d") { Description = "Device of the project: its connection, unit and profile (tag map)." };

    public void AddTo(Command c, bool master = true)
    {
        c.Add(Project);
        if (!master) return;
        c.Add(Connection);
        c.Add(Device);
    }

    public ProjectFile? Load(ParseResult r)
    {
        if (r.GetValue(Project) is not { } path)
        {
            if (r.GetValue(Connection) is not null || r.GetValue(Device) is not null)
                throw new UsageException("--connection and --device need --project.");
            return null;
        }
        return LoadFile(path);
    }

    public static ProjectFile LoadFile(string path)
    {
        try { return ProjectFile.Load(path); }
        catch (FileNotFoundException) { throw new UsageException($"Project '{path}' not found."); }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException)
        {
            throw new UsageException($"Project '{path}': {ex.Message}");
        }
    }

    /// <summary>--device, else (without a link option of its own) the device the project's Master tab shows, or its only device.</summary>
    public ProjectDevice? GetDevice(ParseResult r, ProjectFile? project, bool linkGiven = false)
    {
        if (r.GetValue(Device) is { } name) return Lookup(() => project!.GetDevice(name));
        if (project is null || linkGiven || r.GetValue(Connection) is not null) return null;
        return project.Master?.Device is { } d ? Lookup(() => project.GetDevice(d)) : project.Devices.Count == 1 ? project.Devices[0] : null;
    }

    public static T Lookup<T>(Func<T> f)
    {
        try { return f(); }
        catch (KeyNotFoundException ex) { throw new UsageException(ex.Message); }
    }
}

/// <summary>--log, --log-size, --log-files: a rolling traffic log on disk (PLAN.md §3.10).</summary>
internal sealed class LogOptions
{
    public readonly Option<string?> Folder = new("--log") { Description = "Write a rolling traffic log (JSON lines, like the monitor's .jsonl) to this folder. Default with --project: its log settings." };
    public readonly Option<double> SizeMb = new("--log-size") { Description = "Start a new log file at this size, in MB.", DefaultValueFactory = _ => 10 };
    public readonly Option<int> Files = new("--log-files") { Description = "Keep at most this many log files; the oldest are deleted.", DefaultValueFactory = _ => RollingLogOptions.DefaultMaxFiles };

    public void AddTo(Command c)
    {
        foreach (var o in new Option[] { Folder, SizeMb, Files }) c.Add(o);
    }

    /// <summary>The log for <paramref name="prefix"/> ("master" or "monitor"), or null when none is asked for.</summary>
    public RollingLog? Open(ParseResult r, string prefix, ProjectFile? project, TextWriter output)
    {
        RollingLogOptions? options = r.GetValue(Folder) is { } folder ? new RollingLogOptions { Folder = folder, Prefix = prefix } : project?.LogOptions(prefix);
        if (options is null) return null;
        if (r.GetResult(SizeMb) is { Implicit: false } || r.GetValue(Folder) is not null)
            options = options with { MaxFileBytes = (long)(r.GetValue(SizeMb) * 1024 * 1024) };
        if (r.GetResult(Files) is { Implicit: false } || r.GetValue(Folder) is not null)
            options = options with { MaxFiles = r.GetValue(Files) };
        if (options.MaxFileBytes < 1024) throw new UsageException("--log-size must be at least 0.001 MB (1 KB).");
        if (options.MaxFiles < 1) throw new UsageException("--log-files must be at least 1.");
        try
        {
            var log = new RollingLog(options);
            output.WriteLine($"Logging traffic to {options.Describe()}.");
            return log;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UsageException($"Can't log to {options.Folder}: {ex.Message}");
        }
    }
}

/// <summary>A master ready to use, with where its settings came from. Disposing closes the link and the log.</summary>
internal sealed class MasterTarget : IAsyncDisposable
{
    public required ModbusMaster Master { get; init; }
    public required byte Unit { get; init; }
    public ProjectFile? Project { get; init; }
    public ProjectDevice? Device { get; init; }
    public RollingLog? Log { get; init; }
    public MasterTrafficLog? Logger { get; init; }

    /// <summary>
    /// The master from --tcp/--udp/--tls/--serial when given, else from the project (the device's connection, --connection,
    /// the master's or the only one). --unit wins over the device's unit; --timeout over the connection's.
    /// </summary>
    public static MasterTarget Open(ParseResult r, ConnectionOptions conn, ProjectOptions proj, LogOptions? log, TextWriter output, TimeSpan? timeoutOverride = null)
    {
        var project = proj.Load(r);
        var device = proj.GetDevice(r, project, conn.HasLink(r));
        ModbusMaster master;
        string link;
        if (conn.HasLink(r) || project is null)
        {
            master = conn.CreateMaster(r, output, timeoutOverride);
            link = master.Transport.Description;
        }
        else
        {
            var c = ProjectOptions.Lookup(() => r.GetValue(proj.Connection) is { } name ? project.GetConnection(name)
                : device is not null ? project.ConnectionFor(device)
                : project.DefaultConnection() ?? throw new KeyNotFoundException($"The project has {project.Connections.Count} connections; choose one with --connection or --device."));
            var timeout = timeoutOverride ?? (r.GetResult(conn.Timeout) is { Implicit: false } ? TimeSpan.FromMilliseconds(r.GetValue(conn.Timeout)) : null);
            try { master = c.CreateMaster(project.BaseDirectory, timeout); }
            catch (Exception ex) when (ex is FormatException or IOException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
            {
                throw new UsageException($"Connection '{c.Name}': {ex.Message}");
            }
            if (r.GetValue(conn.Trace)) ConnectionOptions.AttachTrace(master, output);
            link = c.Name;
        }
        var unit = r.GetResult(conn.Unit) is { Implicit: false } || device is null ? conn.GetUnit(r) : (byte)device.Unit;
        var rolling = log?.Open(r, "master", project, output);
        return new MasterTarget
        {
            Master = master,
            Unit = unit,
            Project = project,
            Device = device,
            Log = rolling,
            Logger = rolling is null ? null : new MasterTrafficLog(master, rolling, link),
        };
    }

    /// <summary>The profile for point names: --profile, else the device's.</summary>
    public DeviceProfile? LoadProfile(string? reference) => ProjectCommand.ResolveProfile(reference, Project, Device);

    public async ValueTask DisposeAsync()
    {
        Logger?.Dispose();
        await Master.DisposeAsync();
        Log?.Dispose();
    }
}

/// <summary><c>mbtb project</c>, <c>mbtb map</c> and <c>mbtb poll</c> (PLAN.md §3.10).</summary>
internal static class ProjectCommand
{
    public static DeviceProfile? ResolveProfile(string? reference, ProjectFile? project, ProjectDevice? device)
    {
        try
        {
            if (reference is not null) return ProfileLibrary.Resolve(reference, project?.BaseDirectory ?? Directory.GetCurrentDirectory());
            return device is null ? null : project!.LoadProfile(device);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException)
        {
            throw new UsageException($"Profile: {ex.Message}");
        }
    }

    // ---------------- project ----------------

    public static Command BuildProject(TextWriter output)
    {
        var cmd = new Command("project", "Project files: connections, devices with tag maps, poll groups and setups for every tab, in one JSON file.");

        var newPath = new Argument<string>("file") { Description = "Project file to create." };
        var name = new Option<string?>("--name") { Description = "Project name (default: the file name)." };
        var conn = new ConnectionOptions();
        var profile = new Option<string?>("--profile", "-P") { Description = "Add a device with this profile (library:id or a file) as its tag map." };
        var force = new Option<bool>("--force") { Description = "Overwrite an existing file." };
        var create = new Command("new", "Start a project: one connection (from --tcp/--udp/--tls/--serial, default TCP 127.0.0.1:502), optionally a device, and log settings.")
            { newPath, name, profile, force, conn.Tcp, conn.Udp, conn.Tls, conn.Serial, conn.FramingOpt, conn.Baud, conn.ParityOpt, conn.Unit };
        create.SetAction(r => Sync(output, () =>
        {
            var path = r.GetValue(newPath)!;
            if (File.Exists(path) && !r.GetValue(force)) throw new UsageException($"'{path}' exists; use --force to overwrite.");
            var c = new ProjectConnection
            {
                Name = "device",
                Tcp = r.GetValue(conn.Tcp) ?? (new[] { r.GetValue(conn.Udp), r.GetValue(conn.Tls), r.GetValue(conn.Serial) }.All(x => x is null) ? "127.0.0.1:502" : null),
                Udp = r.GetValue(conn.Udp),
                Tls = r.GetValue(conn.Tls),
                Security = r.GetValue(conn.Tls) is null ? null : new ProjectSecurity { Certificate = "client.pfx", Ca = "ca.pem" },
                Serial = r.GetValue(conn.Serial),
                BaudRate = r.GetValue(conn.Baud),
                Parity = r.GetValue(conn.ParityOpt)!,
                Framing = r.GetValue(conn.FramingOpt),
            };
            var device = r.GetValue(profile) is { } p ? new ProjectDevice { Name = "device", Connection = c.Name, Unit = conn.GetUnit(r), Profile = p } : null;
            var project = new ProjectFile
            {
                Name = r.GetValue(name) ?? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)),
                Connections = [c],
                Devices = device is null ? [] : [device],
                Master = new ProjectMaster { Connection = c.Name, Device = device?.Name, PollGroups = [new ProjectPollGroup { Name = "Group 1", Unit = conn.GetUnit(r) }] },
                Log = new ProjectLog(),
            };
            var errors = project.Validate();
            if (errors.Count > 0) throw new UsageException(string.Join(Environment.NewLine, errors));
            project.Save(path);
            output.WriteLine($"Wrote {path}: connection '{c.Name}' ({c.Describe()}){(device is null ? "" : $", device '{device.Name}' with {device.Profile}")}.");
            return ExitCodes.Ok;
        }));
        cmd.Add(create);

        var showPath = new Argument<string>("file") { Description = "Project file." };
        var show = new Command("show", "Summarise a project.") { showPath };
        show.SetAction(r => Sync(output, () =>
        {
            var project = ProjectOptions.LoadFile(r.GetValue(showPath)!);
            output.WriteLine($"{project.Name}{(project.Description is { } about ? $" — {about}" : "")}");
            output.WriteLine($"Connections ({project.Connections.Count}):");
            foreach (var c in project.Connections) output.WriteLine($"  {c.Name}: {c.Describe()}, timeout {c.TimeoutMs} ms{(c.Retries > 0 ? $", {c.Retries} retries" : "")}");
            output.WriteLine($"Devices ({project.Devices.Count}):");
            foreach (var d in project.Devices)
                output.WriteLine($"  {d.Name}: unit {d.Unit} on {d.Connection ?? project.DefaultConnection()?.Name ?? "?"}, profile {d.Profile}{(d.Points is { Count: > 0 } pts ? $" ({pts.Count} points)" : "")}, every {d.IntervalMs} ms");
            if (project.Master is { } m)
                output.WriteLine($"Master: connection {m.Connection ?? "-"}, tag map {m.Device ?? "-"}, {m.PollGroups.Count} poll group(s)");
            if (project.Simulator is { } s) output.WriteLine($"Simulator: {s.Listen?.Describe() ?? "-"}, units {s.Units}, profile {s.Profile ?? "generic"}{(s.Faults is { Count: > 0 } f ? $", {f.Count} fault(s)" : "")}");
            if (project.Emulation is { } e) output.WriteLine($"Emulation: {(e.Plant is { } pl ? $"plant {pl}" : $"{e.Profile ?? e.Replay ?? "generic"} on {e.Listen?.Describe() ?? "-"}, units {e.Units}")}");
            if (project.Tests is { } t) output.WriteLine($"Tests: connection {t.Connection ?? "-"}, unit {t.Unit}, sequences {string.Join(", ", t.Sequences.DefaultIfEmpty(t.Sequence ?? "-"))}");
            if (project.Monitor is { } mon) output.WriteLine($"Monitor: {mon.Mode}");
            if (project.Log is { } l)
                output.WriteLine($"Log: {project.Resolve(l.Folder)}, {l.MaxFileMb:0.###} MB × {l.MaxFiles}; master {(l.Master ? "on" : "off")}, monitor {(l.Monitor ? "on" : "off")}");
            return ExitCodes.Ok;
        }));
        cmd.Add(show);

        var checkPath = new Argument<string>("file") { Description = "Project file." };
        var check = new Command("check", "Check a project and everything it refers to (profiles, points, plant, sequences, certificates). Exit code 4 on problems.") { checkPath };
        check.SetAction(r => Sync(output, () =>
        {
            ProjectFile project;
            try { project = ProjectFile.FromJson(File.ReadAllText(r.GetValue(checkPath)!)) with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(r.GetValue(checkPath)!)) }; }
            catch (FileNotFoundException) { throw new UsageException($"Project '{r.GetValue(checkPath)}' not found."); }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                output.WriteLine($"error: {ex.Message}");
                return ExitCodes.TestsFailed;
            }
            var items = ProjectChecker.Check(project);
            foreach (var i in items) output.WriteLine(i.ToString());
            var bad = items.Count(i => i.IsError);
            output.WriteLine(bad == 0 ? $"{project.Name}: OK." : $"{project.Name}: {bad} problem(s).");
            return bad == 0 ? ExitCodes.Ok : ExitCodes.TestsFailed;
        }));
        cmd.Add(check);

        var schemaOut = new Option<string?>("--output", "-o") { Description = "Write to this file instead of the console." };
        var schema = new Command("schema", "Print the JSON Schema for project files.") { schemaOut };
        schema.SetAction(r => Sync(output, () => WriteText(output, r.GetValue(schemaOut), ProjectSchema.Project())));
        cmd.Add(schema);
        return cmd;
    }

    // ---------------- map ----------------

    public static Command BuildMap(TextWriter output)
    {
        var cmd = new Command("map", "Register maps as CSV or Excel ⇄ profile points (name, table, address, type, order, scale, offset, unit, access, size, description, enum).");

        var csv = new Argument<string>("file") { Description = "CSV file (comma, semicolon or tab separated) or Excel workbook (.xlsx, .xlsm) with a header row." };
        var sheet = new Option<string?>("--sheet") { Description = "Worksheet of a workbook, by name or number (default: the first with a header row)." };
        var into = new Option<string?>("--into") { Description = "Add the points to this profile (replacing points with the same name) instead of making a new one." };
        var outFile = new Option<string?>("--output", "-o") { Description = "Profile file to write (default: print it)." };
        var name = new Option<string?>("--name") { Description = "Name of a new profile (default: the CSV file name)." };
        var oneBased = new Option<bool>("--one-based") { Description = "Addresses are register numbers counted from 1 (address = number − 1)." };
        var table = new Option<string>("--table") { Description = "Table for rows without one: holding, input, coils or discrete.", DefaultValueFactory = _ => "holding" };
        table.AcceptOnlyFromAmong("holding", "input", "coils", "discrete");
        var column = new Option<string[]>("--column", "-c")
        {
            Description = "Choose the column for a field, overriding the header: FIELD=COLUMN, where COLUMN is the header text, a letter (A, B …) or #N; FIELD= leaves the field out. Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var headerLine = new Option<int?>("--header-line") { Description = "Line of the header row (default: the first of the first 30 rows with a name and an address column)." };

        var modicon = new Option<bool>("--modicon") { Description = "Read 5- and 6-digit addresses as Modicon references (30001 = input register 0) even with a table column; the reference must match the row's table." };

        CsvImportOptions ImportOptions(ParseResult r) => new()
        {
            OneBased = r.GetValue(oneBased),
            Modicon = r.GetValue(modicon) ? true : null,
            DefaultTable = RegisterMapCsv.ParseTable(r.GetValue(table)!),
            Columns = ParseColumns(r.GetValue(column) ?? []),
            HeaderLine = r.GetValue(headerLine),
            Sheet = r.GetValue(sheet),
        };

        var import = new Command("import", "Read a register map (CSV or Excel workbook) into profile points. Addresses are 0-based unless --one-based; a Modicon reference (40001, 300010) without a table works too. " +
            "Vendor sheets: title rows above the header, heading and reserved rows, address ranges, function codes as the table and names with spaces are handled; use 'map columns' to see how the columns are read.")
            { csv, into, outFile, name, oneBased, modicon, table, column, headerLine, sheet };
        import.SetAction(r => Sync(output, () =>
        {
            var path = r.GetValue(csv)!;
            if (!File.Exists(path)) throw new UsageException($"'{path}' not found.");
            var result = RegisterMapCsv.Load(path, ImportOptions(r));
            foreach (var w in result.Warnings) output.WriteLine($"warning: {w}");
            foreach (var e in result.Errors) output.WriteLine($"error: {e}");
            if (!result.Success) return ExitCodes.Usage;

            DeviceProfile profile;
            if (r.GetValue(into) is { } existing)
            {
                var basis = ResolveProfile(existing, null, null)!;
                var names = result.Points.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                profile = basis with { Points = [.. basis.Points.Where(p => !names.Contains(p.Name)), .. result.Points] };
            }
            else profile = RegisterMapCsv.ToProfile(result.Points, r.GetValue(name) ?? Path.GetFileNameWithoutExtension(path), $"register map {Path.GetFileName(path)}");

            var errors = ProfileValidator.Validate(profile);
            foreach (var e in errors) output.WriteLine($"error: {e}");
            if (errors.Count > 0) return ExitCodes.Usage;
            if (r.GetValue(outFile) is { } target)
            {
                profile.Save(target);
                output.WriteLine($"Wrote {result.Points.Count} point(s) to {target} ({profile.Points.Count} in the profile).");
            }
            else output.WriteLine(profile.ToJson());
            return ExitCodes.Ok;
        }));
        cmd.Add(import);

        var columnsCsv = new Argument<string>("file") { Description = "CSV file or Excel workbook to look at." };
        var columns = new Command("columns", "Show the header row 'map import' would use and which field each column fills, with a sample value. Takes the same --column, --header-line and --sheet.")
            { columnsCsv, column, headerLine, sheet };
        columns.SetAction(r => Sync(output, () =>
        {
            var path = r.GetValue(columnsCsv)!;
            if (!File.Exists(path)) throw new UsageException($"'{path}' not found.");
            var options = new CsvImportOptions { Columns = ParseColumns(r.GetValue(column) ?? []), HeaderLine = r.GetValue(headerLine), Sheet = r.GetValue(sheet) };
            var map = RegisterMapCsv.ReadFile(path, options);
            if (map.Name is not null)
                output.WriteLine(map.Sheets.Count > 1 ? $"Sheet '{map.Name}' (the workbook has {string.Join(", ", map.Sheets.Select(s => $"'{s}'"))})." : $"Sheet '{map.Name}'.");
            var layout = RegisterMapCsv.Inspect(map, options);
            if (layout is null)
            {
                output.WriteLine(map.Name is null ? "error: the file has no rows." : $"error: sheet '{map.Name}' has no rows.");
                return ExitCodes.Usage;
            }
            output.WriteLine($"Header on line {layout.HeaderLine}:");
            var width = Math.Min(30, layout.Headers.Select(h => h.Length).DefaultIfEmpty(0).Max());
            for (var i = 0; i < layout.Headers.Count; i++)
            {
                var header = layout.Headers[i].Length > 30 ? layout.Headers[i][..29] + "…" : layout.Headers[i];
                var sample = layout.Samples[i].ReplaceLineEndings(" ");
                if (sample.Length > 30) sample = sample[..29] + "…";
                output.WriteLine($"  {RegisterMapCsv.ColumnLetter(i),-3} {header.PadRight(width)}  → {layout.Fields[i] ?? "(not used)",-12} e.g. {sample}");
            }
            if (layout.Error is not null)
            {
                output.WriteLine($"error: {layout.Error}");
                return ExitCodes.Usage;
            }
            return ExitCodes.Ok;
        }));
        cmd.Add(columns);

        var source = new Argument<string>("profile") { Description = "library:id or a profile file." };
        var csvOut = new Option<string?>("--output", "-o") { Description = "CSV file to write (default: print it)." };
        var semicolon = new Option<bool>("--semicolon") { Description = "Separate with ';' (for spreadsheets that use a decimal comma)." };
        var export = new Command("export", "Write a profile's points as a register map CSV.") { source, csvOut, semicolon };
        export.SetAction(r => Sync(output, () =>
        {
            var profile = ResolveProfile(r.GetValue(source)!, null, null)!;
            var sep = r.GetValue(semicolon) ? ';' : ',';
            if (r.GetValue(csvOut) is { } target)
            {
                RegisterMapCsv.Save(target, profile.Points, sep);
                output.WriteLine($"Wrote {profile.Points.Count} point(s) of {profile.Name} to {target}.");
            }
            else RegisterMapCsv.Write(output, profile.Points, sep);
            return ExitCodes.Ok;
        }));
        cmd.Add(export);
        return cmd;
    }

    /// <summary>--column FIELD=COLUMN values; FIELD must be one of the CSV fields.</summary>
    internal static Dictionary<string, string>? ParseColumns(string[] values)
    {
        if (values.Length == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values)
        {
            var i = v.IndexOf('=');
            var field = i > 0 ? v[..i].Trim().ToLowerInvariant() : "";
            if (!RegisterMapCsv.Columns.Contains(field))
                throw new UsageException($"--column '{v}': use FIELD=COLUMN with FIELD one of {string.Join(", ", RegisterMapCsv.Columns)}.");
            result[field] = v[(i + 1)..].Trim();
        }
        return result;
    }

    // ---------------- poll ----------------

    public static Command BuildPoll(TextWriter output)
    {
        var conn = new ConnectionOptions();
        var proj = new ProjectOptions();
        var log = new LogOptions();
        var profile = new Option<string?>("--profile", "-P") { Description = "Profile used as the tag map (library:id or a file). Default: the device's in the project." };
        var points = new Option<string[]>("--point") { Description = "Only these points (repeatable). Default: every readable point.", AllowMultipleArgumentsPerToken = false };
        var interval = new Option<int?>("--interval", "-i") { Description = "Poll every N ms (default: the device's interval, else 1000)." };
        var times = new Option<int>("--times") { Description = "Stop after this many rounds (0 = until Ctrl+C).", DefaultValueFactory = _ => 0 };
        var groups = new Option<bool>("--groups") { Description = "Also poll the project's master poll groups." };
        var changes = new Option<bool>("--changes") { Description = "After the first round, print only values that changed." };

        var cmd = new Command("poll", "Poll a device through its profile as a tag map: named, scaled, typed values with units and enum labels. " +
                                      "With --project and no --device, polls every device of the project.");
        conn.AddTo(cmd);
        proj.AddTo(cmd);
        log.AddTo(cmd);
        foreach (var o in new Option[] { profile, points, interval, times, groups, changes }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var project = proj.Load(r);
            var only = r.GetValue(points) ?? [];

            // Which devices: the one given (by link options or --device), or every device of the project.
            var targets = new List<(MasterTarget Target, string Title, TagMap? Map, List<PollGroup> Groups, TimeSpan Interval)>();
            var allDevices = project is not null && !conn.HasLink(r) && r.GetValue(proj.Device) is null && r.GetValue(profile) is null && project.Devices.Count > 0;
            RollingLog? shared = null;
            var pending = new List<ModbusMaster>();
            // A master on a project connection; disposed with the targets, or on its own if no target got it.
            ModbusMaster OpenConnection(ProjectConnection c)
            {
                ModbusMaster master;
                try { master = c.CreateMaster(project!.BaseDirectory, r.GetResult(conn.Timeout) is { Implicit: false } ? TimeSpan.FromMilliseconds(r.GetValue(conn.Timeout)) : null); }
                catch (Exception ex) when (ex is FormatException or IOException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
                {
                    throw new UsageException($"Connection '{c.Name}': {ex.Message}");
                }
                pending.Add(master);
                if (r.GetValue(conn.Trace)) ConnectionOptions.AttachTrace(master, output);
                return master;
            }
            var connectionOf = new Dictionary<ModbusMaster, string>();
            try
            {
                if (allDevices)
                {
                    shared = log.Open(r, "master", project, output);
                    foreach (var byConnection in project!.Devices.GroupBy(d => ProjectOptions.Lookup(() => project.ConnectionFor(d)).Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var c = project.GetConnection(byConnection.Key);
                        var master = OpenConnection(c);
                        connectionOf[master] = c.Name;
                        var first = true;
                        foreach (var d in byConnection)
                        {
                            var map = ProjectOptions.Lookup(() => TagMap.FromProfile(project.LoadProfile(d), only.Length > 0 ? only : d.Points));
                            var target = new MasterTarget { Master = master, Unit = (byte)d.Unit, Project = project, Device = d, Logger = first && shared is not null ? new MasterTrafficLog(master, shared, c.Name) : null };
                            targets.Add((target, $"{d.Name} (unit {d.Unit}, {c.Describe()})", map, [], TimeSpan.FromMilliseconds(d.IntervalMs)));
                            first = false;
                        }
                    }
                }
                else
                {
                    var target = MasterTarget.Open(r, conn, proj, log, output);
                    var p = target.LoadProfile(r.GetValue(profile));
                    var map = p is null ? null : ProjectOptions.Lookup(() => TagMap.FromProfile(p, only.Length > 0 ? only : target.Device?.Points));
                    var title = $"{target.Device?.Name ?? p?.Name ?? "Device"} (unit {target.Unit}, {target.Master.Transport.Description})";
                    targets.Add((target, title, map, [], TimeSpan.FromMilliseconds(target.Device?.IntervalMs ?? 1000)));
                }

                if (r.GetValue(groups))
                {
                    if (project?.Master is not { PollGroups.Count: > 0 } m) throw new UsageException("--groups needs a project with master poll groups.");
                    var groupList = m.PollGroups.Where(g => g.Enabled).Select(g => g.ToPollGroup()).ToList();
                    var index = 0;
                    if (allDevices)
                    {
                        // The poll groups belong to the master's connection, which may not be any device's; without one,
                        // the master's tag-map device's, as in the app.
                        var mc = ProjectOptions.Lookup(() => m.Connection is { } n ? project.GetConnection(n)
                                : m.Device is { } md && project.GetDevice(md).Connection is { } dc ? project.GetConnection(dc)
                                : project.DefaultConnection())
                            ?? throw new UsageException($"The project has {project.Connections.Count} connections and the master names none, so --groups doesn't know where to poll.");
                        index = targets.FindIndex(t => connectionOf.TryGetValue(t.Target.Master, out var cn) && cn.Equals(mc.Name, StringComparison.OrdinalIgnoreCase));
                        if (index < 0)
                        {
                            var master = OpenConnection(mc);
                            var target = new MasterTarget { Master = master, Unit = 1, Project = project, Logger = shared is null ? null : new MasterTrafficLog(master, shared, mc.Name) };
                            targets.Add((target, $"Poll groups ({mc.Describe()})", null, [], groupList.Count > 0 ? groupList.Min(g => g.Interval) : TimeSpan.FromSeconds(1)));
                            index = targets.Count - 1;
                        }
                    }
                    targets[index].Groups.AddRange(groupList);
                }
                if (targets.All(t => t.Map is null && t.Groups.Count == 0))
                    throw new UsageException("Nothing to poll: give --profile, a --device with a profile, or --groups.");

                foreach (var t in targets.Where(t => t.Map is not null))
                    output.WriteLine($"{t.Title}: {t.Map!.Points.Count} point(s) in {t.Map.Blocks.Count} read(s).");

                var every = r.GetValue(interval) is { } ms ? TimeSpan.FromMilliseconds(Math.Max(10, ms)) : targets.Min(t => t.Interval);
                var limit = r.GetValue(times);
                var onlyChanges = r.GetValue(changes);
                var last = new Dictionary<(int, string), string>();
                var exit = ExitCodes.Ok;
                for (var round = 1; ; round++)
                {
                    output.WriteLine($"--- {DateTime.Now:HH:mm:ss.fff}");
                    exit = ExitCodes.Ok;
                    for (var i = 0; i < targets.Count; i++)
                    {
                        var t = targets[i];
                        if (t.Map is { } map)
                        {
                            var values = await map.ReadAsync(t.Target.Master, t.Target.Unit, ct);
                            if (targets.Count > 1) output.WriteLine(t.Title);
                            foreach (var v in values)
                            {
                                if (!v.IsOk) exit = Math.Max(exit, v.Error!.StartsWith("Exception", StringComparison.Ordinal) ? ExitCodes.ExceptionResponse : ExitCodes.NoValidReply);
                                var shown = v.IsOk ? v.Display : $"! {v.Error}";
                                if (onlyChanges && round > 1 && last.TryGetValue((i, v.Point.Name), out var prev) && prev == shown) continue;
                                last[(i, v.Point.Name)] = shown;
                                output.WriteLine($"  {v.Point.Name,-28} {shown,-30} {(v.IsOk ? v.RawText : "")}");
                            }
                        }
                        foreach (var g in t.Groups)
                        {
                            var tr = await t.Target.Master.ExecuteAsync(g.UnitId, g.ToRequest(), ct);
                            var text = tr.Response switch
                            {
                                Protocol.ReadRegistersResponse rr => string.Join(" ", rr.Values),
                                Protocol.ReadBitsResponse rb => string.Concat(rb.Values.Select(b => b ? '1' : '0')),
                                Protocol.ExceptionResponse e => $"! Exception {(byte)e.Code:X2} {e.Code}",
                                _ => $"! {tr.Outcome}: {tr.Error}",
                            };
                            if (!tr.IsSuccess) exit = Math.Max(exit, tr.Response is Protocol.ExceptionResponse ? ExitCodes.ExceptionResponse : ExitCodes.NoValidReply);
                            output.WriteLine($"  [{g.Name}] unit {g.UnitId} {ProjectPollGroup.TableName(g.Function)} {g.Start} +{g.Count}: {text}");
                        }
                    }
                    if ((limit > 0 && round >= limit) || ct.IsCancellationRequested) break;
                    try { await Task.Delay(every, ct); } catch (OperationCanceledException) { break; }
                }
                return exit;
            }
            finally
            {
                foreach (var master in targets.Select(t => t.Target.Master).Concat(pending).Distinct())
                    await master.DisposeAsync();
                foreach (var t in targets) { t.Target.Logger?.Dispose(); t.Target.Log?.Dispose(); }
                shared?.Dispose();
            }
        }));
        return cmd;
    }

    // ---------------- shared ----------------

    internal static int Sync(TextWriter output, Func<int> body)
    {
        try { return body(); }
        catch (UsageException ex)
        {
            output.WriteLine($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or JsonException or KeyNotFoundException)
        {
            output.WriteLine($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
    }

    private static int WriteText(TextWriter output, string? path, string text)
    {
        if (path is null) output.WriteLine(text);
        else
        {
            File.WriteAllText(path, text);
            output.WriteLine($"Wrote {path}.");
        }
        return ExitCodes.Ok;
    }

    internal static string Invariant(double v) => v.ToString(CultureInfo.InvariantCulture);
}
