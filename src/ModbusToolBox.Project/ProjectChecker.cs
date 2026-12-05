using System.Text.Json;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Testing;

namespace ModbusToolBox.Project;

/// <summary>One finding of <see cref="ProjectChecker"/>.</summary>
public sealed record ProjectCheckItem(bool IsError, string Message)
{
    public override string ToString() => $"{(IsError ? "error" : "ok")}: {Message}";
}

/// <summary>Checks that everything a project points to loads: profiles (and the points devices name), the plant, sequences, certificates.</summary>
public static class ProjectChecker
{
    public static IReadOnlyList<ProjectCheckItem> Check(ProjectFile project)
    {
        var items = new List<ProjectCheckItem>();
        void Try(string what, Func<string> action)
        {
            try { items.Add(new(false, $"{what}: {action()}")); }
            catch (Exception ex) when (ex is FormatException or JsonException or IOException or KeyNotFoundException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException or ArgumentException or InvalidOperationException)
            {
                items.Add(new(true, $"{what}: {ex.Message}"));
            }
        }

        foreach (var e in project.Validate()) items.Add(new(true, e));

        foreach (var c in project.Connections.Where(c => c.Tls is not null))
            Try($"Connection '{c.Name}' certificates", () =>
            {
                var options = (c.Security ?? new ProjectSecurity()).ToClientOptions(project.BaseDirectory);
                return options.ClientCertificate is { } cert ? $"loaded {cert.Subject}" : "no client certificate ([MB-SEC] servers will refuse the session)";
            });

        foreach (var d in project.Devices)
            Try($"Device '{d.Name}' profile {d.Profile}", () =>
            {
                var profile = project.LoadProfile(d);
                var map = Engine.Tags.TagMap.FromProfile(profile, d.Points);
                return $"{profile.Name}, {map.Points.Count} point(s) in {map.Blocks.Count} read(s), on {project.ConnectionFor(d).Describe()} unit {d.Unit}";
            });

        if (project.Simulator?.Profile is { } sp)
            Try($"Simulator profile {sp}", () => ProfileLibrary.Resolve(sp, project.BaseDirectory).Name);
        foreach (var v in project.Simulator?.Sources ?? [])
            Try($"Simulator source {v}", () => Engine.Simulation.SourceRule.Parse(v).Source.Kind.ToString().ToLowerInvariant());

        if (project.Emulation is { } em && (em.Plant is not null || em.Listen is not null))
            Try($"Emulation {em.Plant ?? em.Profile ?? em.Replay ?? "generic device"}", () =>
            {
                var plant = project.LoadEmulationPlant()!;
                foreach (var ep in plant.Endpoints)
                    foreach (var dev in ep.Devices.Where(x => x.Profile is not null))
                        ProfileLibrary.Resolve(dev.Profile, plant.BaseDirectory);
                return $"{plant.Endpoints.Count} endpoint(s), {plant.Endpoints.Sum(x => x.Devices.Count)} device(s)";
            });

        foreach (var s in project.Tests?.Sequences.Concat(project.Tests.Sequence is { } one ? [one] : []).Distinct() ?? [])
            Try($"Sequence {s}", () =>
            {
                var seq = TestSequence.Load(project.Resolve(s));
                return $"{seq.Name}, {seq.Steps.Count} step(s)";
            });

        if (project.Monitor?.File is { } f)
            Try($"Monitor capture file {f}", () => File.Exists(project.Resolve(f)) ? "found" : throw new FileNotFoundException("not found"));

        if (project.Log is { } log)
            Try("Log folder", () => project.Resolve(log.Folder) + (log.Master || log.Monitor ? "" : " (master and monitor logging are both off)"));

        return items;
    }
}
