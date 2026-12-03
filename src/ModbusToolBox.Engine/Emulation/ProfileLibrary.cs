using System.Reflection;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>An entry in the profile library.</summary>
public sealed record LibraryProfile(string Id, string Name, string? Description, string? Source, bool BuiltIn, string? Path);

/// <summary>
/// The shipped device profiles (embedded in the engine, from the repository's <c>profiles/</c> folder)
/// plus any in a user folder. Profiles are referred to as <c>library:id</c> in plant files and on the
/// command line, where the id is the file name without .json.
/// </summary>
public static class ProfileLibrary
{
    private const string Prefix = "profiles/";
    public const string Scheme = "library:";

    /// <summary>Extra folder searched after the built-in profiles (e.g. the user's own library).</summary>
    public static string? UserFolder { get; set; } = Environment.GetEnvironmentVariable("MBTB_PROFILES");

    private static Assembly Assembly => typeof(ProfileLibrary).Assembly;

    public static IReadOnlyList<LibraryProfile> List()
    {
        var list = new List<LibraryProfile>();
        foreach (var resource in Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order())
        {
            var id = System.IO.Path.GetFileNameWithoutExtension(resource[Prefix.Length..]);
            var p = DeviceProfile.FromJson(ReadResource(resource));
            list.Add(new(id, p.Name, p.Description, p.Source, true, null));
        }
        if (UserFolder is { } folder && Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order())
            {
                var id = System.IO.Path.GetFileNameWithoutExtension(file);
                if (list.Any(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    var p = DeviceProfile.Load(file);
                    list.Add(new(id, p.Name, p.Description, p.Source, false, file));
                }
                catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or IOException)
                {
                    list.Add(new(id, id, $"Doesn't load: {ex.Message}", null, false, file));
                }
            }
        }
        return list;
    }

    /// <summary>The JSON text of a library profile.</summary>
    public static string ReadJson(string id)
    {
        id = Strip(id);
        var resource = Prefix + id + ".json";
        if (Assembly.GetManifestResourceNames().Contains(resource)) return ReadResource(resource);
        if (UserFolder is { } folder && File.Exists(System.IO.Path.Combine(folder, id + ".json")))
            return File.ReadAllText(System.IO.Path.Combine(folder, id + ".json"));
        throw new FileNotFoundException($"No profile '{id}' in the library. Known: {string.Join(", ", List().Select(l => l.Id))}.");
    }

    public static DeviceProfile Get(string id)
    {
        id = Strip(id);
        if (UserFolder is { } folder && !Assembly.GetManifestResourceNames().Contains(Prefix + id + ".json")
            && File.Exists(System.IO.Path.Combine(folder, id + ".json")))
            return DeviceProfile.Load(System.IO.Path.Combine(folder, id + ".json"));
        return DeviceProfile.FromJson(ReadJson(id));
    }

    public static bool Exists(string id) => List().Any(l => l.Id.Equals(Strip(id), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Loads a profile reference: <c>library:id</c>, a file path (relative to <paramref name="baseDirectory"/>),
    /// a bare library id, or null/"generic" for the generic device.
    /// </summary>
    public static DeviceProfile Resolve(string? reference, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Equals("generic", StringComparison.OrdinalIgnoreCase))
            return DeviceProfile.Generic();
        if (reference.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) return Get(reference);
        var path = System.IO.Path.IsPathRooted(reference) || baseDirectory is null ? reference : System.IO.Path.Combine(baseDirectory, reference);
        if (File.Exists(path)) return DeviceProfile.Load(path);
        if (!reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Exists(reference)) return Get(reference);
        throw new FileNotFoundException($"Profile '{reference}' not found (as a file{(baseDirectory is null ? "" : $" in {baseDirectory}")} or in the library).", path);
    }

    private static string Strip(string id) => id.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? id[Scheme.Length..] : id;

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
