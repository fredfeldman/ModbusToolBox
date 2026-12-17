namespace ModbusToolBox.Api;

/// <summary>
/// What the integration API acts on. The app implements it over its view models (so API actions show on the
/// tabs), <c>mbtb serve</c> over the engine directly. The routes, contracts and token check are shared.
/// </summary>
public interface IApiHost
{
    /// <summary><see cref="ApiHostKinds.App"/> or <see cref="ApiHostKinds.Serve"/>.</summary>
    string Kind { get; }

    ApiStatus GetStatus();

    /// <summary>The project, connections and links the master routes use.</summary>
    ApiWorkspace Workspace { get; }
}

public static class ApiHostKinds
{
    public const string App = "app";
    public const string Serve = "serve";
}

/// <summary>Reply of <c>GET /api/v1/status</c>.</summary>
/// <param name="Version">Product version, as <c>mbtb --version</c> shows it.</param>
/// <param name="ApiVersion">Version of the routes and contracts (the <c>/api/v1</c> part).</param>
/// <param name="Host">Which program answers: "app" or "serve".</param>
/// <param name="Project">The open project, if any.</param>
/// <param name="Running">What the host is running (emulators, monitors, jobs), as short descriptions.</param>
public sealed record ApiStatus(string Version, string ApiVersion, string Host, ApiProject? Project, IReadOnlyList<string> Running);

/// <summary>The open project: its connections and devices can be named in later calls.</summary>
public sealed record ApiProject(string Name, string? Path, IReadOnlyList<string> Connections, IReadOnlyList<string> Devices);
