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
        var proj = new ProjectOptions();

        var cmd = new Command("serve", "Run the integration API (HTTP + JSON on localhost) until Ctrl+C, without the app.");
        cmd.Add(port);
        cmd.Add(tokenFile);
        proj.AddTo(cmd, master: false);

        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            if (r.GetValue(port) is < 0 or > 65535) throw new UsageException("--port must be 0–65535.");
            var project = proj.Load(r);
            var tokenPath = Path.GetFullPath(r.GetValue(tokenFile) ?? ApiToken.DefaultPath);
            string token;
            try { token = ApiToken.LoadOrCreate(tokenPath); }
            catch (FormatException ex) { throw new UsageException(ex.Message); }

            var host = new ServeHost(project, r.GetValue(proj.Project));
            await using var server = await ApiServer.StartAsync(host, new ApiServerOptions { Port = r.GetValue(port), Token = token, TokenPath = tokenPath }, ct);
            var api = new Uri(server.BaseAddress, ApiServer.BasePath);
            output.WriteLine($"Modbus Tool Box API on {api} (this PC only).");
            if (project is not null) output.WriteLine($"Project: {project.Name}");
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

/// <summary>The API host of <c>mbtb serve</c>: the engine, no app.</summary>
internal sealed class ServeHost(ProjectFile? project, string? projectPath) : IApiHost
{
    public string Kind => ApiHostKinds.Serve;

    public ApiStatus GetStatus() => new(
        ApiServer.ProductVersion, ApiServer.ApiVersion, Kind,
        project is null ? null : new ApiProject(project.Name, projectPath is null ? null : Path.GetFullPath(projectPath),
            [.. project.Connections.Select(c => c.Name)], [.. project.Devices.Select(d => d.Name)]),
        []);
}
