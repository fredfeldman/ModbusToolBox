using System.CommandLine;
using ModbusToolBox.Api;
using ModbusToolBox.Project;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb serve</c> (the integration API without the app) and <c>mbtb api schema</c>.</summary>
public static class ServeCommand
{
    public static Command BuildServe(TextWriter output)
    {
        var port = new Option<int>("--port") { Description = $"Loopback port (0 picks a free one).", DefaultValueFactory = _ => ApiServer.DefaultPort };
        var tokenFile = new Option<string?>("--api-token-file") { Description = $"Token file; made if it doesn't exist. Default: {ApiToken.DefaultPath}." };
        var roots = new Option<string[]>("--api-root") { Description = "A folder whose files API calls may open (projects, certificates); repeatable. The --project's folder is always allowed.", AllowMultipleArgumentsPerToken = false };
        var proj = new ProjectOptions();
        var allowScripts = CliApp.AllowScriptsOption();

        var cmd = new Command("serve", "Run the integration API (HTTP + JSON on localhost) until Ctrl+C, without the app.");
        cmd.Add(port);
        cmd.Add(tokenFile);
        cmd.Add(roots);
        cmd.Add(allowScripts);
        proj.AddTo(cmd, master: false);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            if (r.GetValue(port) is < 0 or > 65535) throw new UsageException("--port must be 0–65535.");
            var project = proj.Load(r);
            var tokenPath = Path.GetFullPath(r.GetValue(tokenFile) ?? ApiToken.DefaultPath);
            string token;
            try { token = ApiToken.LoadOrCreate(tokenPath); }
            catch (FormatException ex) { throw new UsageException(ex.Message); }

            var rootList = r.GetValue(roots) ?? [];
            foreach (var root in rootList)
                if (!Directory.Exists(root)) throw new UsageException($"--api-root '{root}' is not a folder.");

            Engine.Emulation.DeviceScripts.TrustAll = r.GetValue(allowScripts);
            await using var host = new ServeHost(new ApiWorkspace(new ApiWorkspaceOptions { Roots = rootList }, project, r.GetValue(proj.Project)));
            await using var server = await ApiServer.StartAsync(host, new ApiServerOptions { Port = r.GetValue(port), Token = token, TokenPath = tokenPath }, ct);
            var api = new Uri(server.BaseAddress, ApiServer.BasePath);
            output.WriteLine($"Modbus Tool Box API on {api} (this PC only).");
            if (project is not null) output.WriteLine($"Project: {project.Name}");
            var writable = project?.Connections.Where(c => c.AllowWrites).Select(c => c.Name).ToList() ?? [];
            output.WriteLine(writable.Count > 0 ? $"Writes allowed on: {string.Join(", ", writable)}." : "Writes: no connection allows them (set \"allowWrites\" on a connection).");
            if (host.Workspace.Roots.Count > 0) output.WriteLine($"Files may be opened from: {string.Join(", ", host.Workspace.Roots)}");
            if (r.GetValue(allowScripts)) output.WriteLine("Profile scripts: allowed (--allow-scripts).");
            output.WriteLine($"Token: in {tokenPath}; send it as 'Authorization: Bearer <token>'.");
            output.WriteLine($"OpenAPI: {new Uri(server.BaseAddress, ApiServer.OpenApiPath)}");
            output.WriteLine("Press Ctrl+C to stop.");
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            output.WriteLine("Stopped.");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    public static Command BuildApi(TextWriter output)
    {
        var cmd = new Command("api", "The integration API's description.");
        var schemaOut = new Option<string?>("--output", "-o") { Description = "Write to this file instead of the screen." };
        var schema = new Command("schema", "Print the OpenAPI document of the integration API.") { schemaOut };
        schema.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var json = await ApiDocument.GenerateAsync(ct);
            if (r.GetValue(schemaOut) is { } path)
            {
                await File.WriteAllTextAsync(path, json, ct);
                output.WriteLine($"Wrote {path}.");
            }
            else output.Write(json);
            return ExitCodes.Ok;
        }));
        cmd.Add(schema);
        return cmd;
    }
}

/// <summary>The API host of <c>mbtb serve</c>: the engine, no app. Disposing closes every link.</summary>
internal sealed class ServeHost(ApiWorkspace workspace) : IApiHost, IAsyncDisposable
{
    public string Kind => ApiHostKinds.Serve;

    public ApiWorkspace Workspace { get; } = workspace;

    public ApiStatus GetStatus() => new(
        ApiServer.ProductVersion, ApiServer.ApiVersion, Kind, Workspace.DescribeProject(), Workspace.Running());

    public ValueTask DisposeAsync() => Workspace.DisposeAsync();
}
