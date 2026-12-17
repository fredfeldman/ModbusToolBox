using System.Text.Json;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;

namespace ModbusToolBox.Api;

/// <summary>Settings of an <see cref="ApiWorkspace"/>.</summary>
public sealed record ApiWorkspaceOptions
{
    /// <summary>
    /// Folders whose files the API may open (<c>--api-root</c>). The folder of the project the host started with
    /// is added by <see cref="ApiWorkspace"/>. Without any, no path in a request is accepted.
    /// </summary>
    public IReadOnlyList<string> Roots { get; init; } = [];

    /// <summary>How long a link stays open without a call.</summary>
    public TimeSpan LinkIdleTime { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Where a connection comes from.</summary>
public enum ApiConnectionSource
{
    /// <summary>The open project.</summary>
    Project,
    /// <summary>Added with <c>POST /connections</c>; gone when the program stops.</summary>
    Api,
}

/// <summary>
/// What the API works on: the open project, the connections added through the API, their links and the folders
/// the API may read files from. Shared by the hosts (<c>mbtb serve</c>, the app).
/// </summary>
public sealed class ApiWorkspace : IAsyncDisposable
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ProjectConnection> _added = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _roots;
    private ProjectFile? _project;
    private string? _projectPath;

    public ApiWorkspace(ApiWorkspaceOptions? options = null, ProjectFile? project = null, string? projectPath = null)
    {
        options ??= new ApiWorkspaceOptions();
        _roots = [.. options.Roots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))];
        _project = project;
        _projectPath = projectPath is null ? null : Path.GetFullPath(projectPath);
        if (_projectPath is not null) _roots.Add(Path.GetDirectoryName(_projectPath)!);
        Links = new LinkPool(options.LinkIdleTime);
    }

    public LinkPool Links { get; }

    public IReadOnlyList<string> Roots
    {
        get { lock (_sync) return [.. _roots]; }
    }

    public (ProjectFile? Project, string? Path) Project
    {
        get { lock (_sync) return (_project, _projectPath); }
    }

    /// <summary>The open project in the shape of the API, or null.</summary>
    public ApiProject? DescribeProject()
    {
        var (project, path) = Project;
        return project is null ? null : new ApiProject(project.Name, path,
            [.. project.Connections.Select(c => c.Name)], [.. project.Devices.Select(d => d.Name)]);
    }

    /// <summary>
    /// Opens a project file, which must be under one of the <see cref="Roots"/>. Its connections replace the
    /// project's before; connections added through the API stay, unless the project has one of the same name.
    /// </summary>
    public async Task<ApiProject> OpenProjectAsync(string path)
    {
        var full = CheckPath(path, "project");
        ProjectFile project;
        try { project = ProjectFile.Load(full); }
        catch (FileNotFoundException) { throw ApiException.NotFound($"Project '{path}' not found."); }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            throw ApiException.BadRequest($"Project '{path}' can't be read.", ex.Message);
        }
        if (project.Validate() is { Count: > 0 } errors)
            throw ApiException.BadRequest($"Project '{path}' has errors.", string.Join(" ", errors));

        lock (_sync)
        {
            _project = project;
            _projectPath = full;
            _profiles.Clear();
            foreach (var c in project.Connections) _added.Remove(c.Name);
        }
        await Links.CloseAllAsync();
        return DescribeProject()!;
    }

    /// <summary>Every connection: the project's, then those added through the API.</summary>
    public IReadOnlyList<(ProjectConnection Connection, ApiConnectionSource Source)> Connections()
    {
        lock (_sync)
            return [.. (_project?.Connections ?? []).Select(c => (c, ApiConnectionSource.Project)),
                .. _added.Values.Select(c => (c, ApiConnectionSource.Api))];
    }

    /// <summary>A connection by name; <c>404</c> when there is none.</summary>
    public (ProjectConnection Connection, ApiConnectionSource Source, string? BaseDirectory) GetConnection(string name)
    {
        lock (_sync)
        {
            if (_project?.Connections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } pc)
                return (pc, ApiConnectionSource.Project, _project.BaseDirectory);
            if (_added.TryGetValue(name, out var ac)) return (ac, ApiConnectionSource.Api, _roots.FirstOrDefault());
            var names = (_project?.Connections.Select(c => c.Name) ?? []).Concat(_added.Keys).DefaultIfEmpty("none");
            throw ApiException.NotFound($"No connection '{name}'.",
                $"Connections: {string.Join(", ", names)}. Add one with POST /connections or open a project.");
        }
    }

    /// <summary>
    /// Adds a connection for this session. Certificate files of a TLS connection must be under one of the
    /// <see cref="Roots"/> (relative paths are taken from the first).
    /// </summary>
    public ProjectConnection AddConnection(ProjectConnection connection)
    {
        var name = connection.Name.Trim();
        if (name.Length == 0) throw ApiException.BadRequest("The connection needs a name.");
        if (connection.Validate($"Connection '{name}'", server: false).ToList() is { Count: > 0 } errors)
            throw ApiException.BadRequest($"Connection '{name}' isn't valid.", string.Join(" ", errors));
        if (connection.Security is { } s)
        {
            foreach (var p in new[] { s.Certificate, s.Key, s.Ca })
                if (p is not null) CheckPath(p, "certificate");
        }
        connection = connection with { Name = name };
        lock (_sync)
        {
            if (_project?.Connections.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == true)
                throw ApiException.Conflict($"The project already has a connection '{name}'.");
            if (_added.ContainsKey(name))
                throw ApiException.Conflict($"Connection '{name}' already exists.", "Remove it first with DELETE /connections/{name}.");
            _added[name] = connection;
        }
        return connection;
    }

    /// <summary>Removes a connection added through the API and closes its link.</summary>
    public async Task RemoveConnectionAsync(string name)
    {
        var (_, source, _) = GetConnection(name);
        if (source == ApiConnectionSource.Project)
            throw ApiException.Conflict($"Connection '{name}' belongs to the project.", "Only connections added through the API can be removed.");
        lock (_sync) _added.Remove(name);
        await Links.CloseAsync(name);
    }

    /// <summary>A device of the project with its connection and profile; <c>404</c> when there is none.</summary>
    public (ProjectDevice Device, ProjectConnection Connection, string? BaseDirectory, DeviceProfile Profile) GetDevice(string name)
    {
        ProjectFile project;
        lock (_sync) project = _project ?? throw ApiException.NotFound($"No device '{name}'.", "No project is open; devices come from a project.");
        ProjectDevice device;
        ProjectConnection connection;
        try
        {
            device = project.GetDevice(name);
            connection = project.ConnectionFor(device);
        }
        catch (KeyNotFoundException ex) { throw ApiException.NotFound(ex.Message); }
        if (device.Profile is null) throw ApiException.BadRequest($"Device '{device.Name}' has no profile, so it has no points.");

        lock (_sync)
            if (_profiles.TryGetValue(device.Name, out var cached)) return (device, connection, project.BaseDirectory, cached);
        DeviceProfile profile;
        try { profile = project.LoadProfile(device); }
        catch (Exception ex) when (ex is FormatException or JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            throw ApiException.BadRequest($"The profile of device '{device.Name}' can't be loaded.", ex.Message);
        }
        lock (_sync)
            if (ReferenceEquals(_project, project)) _profiles[device.Name] = profile;
        return (device, connection, project.BaseDirectory, profile);
    }

    /// <summary>The full path of a file the API may open: under one of the <see cref="Roots"/>; otherwise <c>403</c>.</summary>
    public string CheckPath(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path)) throw ApiException.BadRequest($"The {what} path is empty.");
        var roots = Roots;
        if (roots.Count == 0)
            throw ApiException.Forbidden($"The API may not open files.", "Start it with --api-root <folder> (or --project) to allow the files in that folder.");
        string full;
        try { full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(roots[0], path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ApiException.BadRequest($"Bad {what} path.", ex.Message);
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!roots.Any(r => full.StartsWith(Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar, comparison)))
            throw ApiException.Forbidden($"The {what} path is outside the folders the API may open.", $"Allowed: {string.Join(", ", roots)}.");
        return full;
    }

    public ValueTask DisposeAsync() => Links.DisposeAsync();
}
