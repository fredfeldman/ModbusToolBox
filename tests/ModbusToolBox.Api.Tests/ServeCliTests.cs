using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModbusToolBox.Api;
using ModbusToolBox.Cli;
using ModbusToolBox.Project;

namespace ModbusToolBox.Api.Tests;

/// <summary><c>mbtb serve</c> and <c>mbtb api schema</c> on a real loopback socket.</summary>
public sealed partial class ServeCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbtb-serve-" + Guid.NewGuid().ToString("N"));

    public ServeCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [GeneratedRegex(@"API on (http://localhost:\d+/)api/v1")]
    private static partial Regex ListeningLine();

    private static async Task<Uri> WaitForAddress(StringWriter text, Task<int> run)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (run.IsCompleted) Assert.Fail("serve stopped early: " + text);
            lock (text) if (ListeningLine().Match(text.ToString()) is { Success: true } m) return new Uri(m.Groups[1].Value);
            await Task.Delay(50);
        }
        Assert.Fail("serve didn't start: " + text);
        return null!;
    }

    [Fact]
    public async Task Serve_answers_status_with_the_project_until_cancelled()
    {
        var projectPath = Path.Combine(_dir, "bench.mbtb.json");
        new ProjectFile { Name = "Bench" }.Save(projectPath);
        var tokenPath = Path.Combine(_dir, "api-token");

        var text = new StringWriter();
        using var output = TextWriter.Synchronized(text);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = CliApp.RunAsync(["serve", "--port", "0", "--api-token-file", tokenPath, "--project", projectPath], output, cts.Token);
        var baseAddress = await WaitForAddress(text, run);

        var token = File.ReadAllText(tokenPath).Trim();
        using (var http = new HttpClient { BaseAddress = baseAddress })
        {
            using var refused = await http.GetAsync("api/v1/status");
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var doc = JsonDocument.Parse(await http.GetStringAsync("api/v1/status"));
            Assert.Equal("serve", doc.RootElement.GetProperty("host").GetString());
            Assert.Equal(ApiServer.ProductVersion, doc.RootElement.GetProperty("version").GetString());
            Assert.Equal("Bench", doc.RootElement.GetProperty("project").GetProperty("name").GetString());
            Assert.Equal(Path.GetFullPath(projectPath), doc.RootElement.GetProperty("project").GetProperty("path").GetString());
        }

        await cts.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await run);
        var said = text.ToString();
        Assert.Contains(tokenPath, said);
        Assert.DoesNotContain(token, said); // the path is shown, never the token itself
        Assert.Contains("Stopped.", said);

        // The port is free again.
        using var probe = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => probe.ConnectAsync(IPAddress.Loopback, baseAddress.Port));
    }

    [Fact]
    public async Task Serve_reads_and_writes_a_device_through_the_project()
    {
        var sim = new Engine.Simulation.ModbusSimulator();
        var device = sim.AddDevice(1);
        device.Data.WriteRegisters(Engine.Simulation.DataTable.HoldingRegisters, 0, [1234]);
        await using var endpoint = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        var projectPath = Path.Combine(_dir, "bench.mbtb.json");
        new ProjectFile
        {
            Name = "Bench",
            Connections =
            [
                new ProjectConnection { Name = "plc", Tcp = $"127.0.0.1:{endpoint.Port}" },
                new ProjectConnection { Name = "plc-rw", Tcp = $"127.0.0.1:{endpoint.Port}", AllowWrites = true },
            ],
        }.Save(projectPath);
        var tokenPath = Path.Combine(_dir, "api-token");

        var text = new StringWriter();
        using var output = TextWriter.Synchronized(text);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = CliApp.RunAsync(["serve", "--port", "0", "--api-token-file", tokenPath, "--project", projectPath], output, cts.Token);
        var baseAddress = await WaitForAddress(text, run);

        using (var http = new HttpClient { BaseAddress = baseAddress })
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(tokenPath).Trim());
            using var read = await http.PostAsync("api/v1/connections/plc/read", new StringContent("""{ "address": 0 }""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            using var doc = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            Assert.Equal(1234, doc.RootElement.GetProperty("values")[0].GetDouble());

            using var write = await http.PostAsync("api/v1/connections/plc-rw/write", new StringContent("""{ "address": 1, "registers": [99] }""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, write.StatusCode);
            Assert.Equal(99, device.Data.ReadRegisters(Engine.Simulation.DataTable.HoldingRegisters, 1, 1)[0]);
        }

        await cts.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await run);
        Assert.Contains("Writes allowed on: plc-rw.", text.ToString());
        Assert.Contains("Files may be opened from: " + _dir, text.ToString());
    }

    [Fact]
    public async Task Serve_runs_the_project_emulation_and_streams_its_events()
    {
        var projectPath = Path.Combine(_dir, "emu.mbtb.json");
        new ProjectFile
        {
            Name = "Emu",
            Emulation = new ProjectEmulation { Profile = "library:generic-vfd", Listen = new ProjectConnection { Tcp = "127.0.0.1:0" }, Units = "3" },
        }.Save(projectPath);
        var tokenPath = Path.Combine(_dir, "api-token");
        var text = new StringWriter();
        using var output = TextWriter.Synchronized(text);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = CliApp.RunAsync(["serve", "--port", "0", "--api-token-file", tokenPath, "--project", projectPath], output, cts.Token);
        var baseAddress = await WaitForAddress(text, run);
        var token = File.ReadAllText(tokenPath).Trim();

        using (var http = new HttpClient { BaseAddress = baseAddress })
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var start = await http.PostAsync("api/v1/emulation/start", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);

            using var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            await socket.ConnectAsync(new Uri($"ws://localhost:{baseAddress.Port}/api/v1/events?topic=emulation"), cts.Token);
            var buffer = new byte[16384];
            var hello = await socket.ReceiveAsync(buffer, cts.Token);
            Assert.Contains("\"subscribed\"", System.Text.Encoding.UTF8.GetString(buffer, 0, hello.Count));

            using var force = await http.PostAsync("api/v1/emulation/devices/3/state", new StringContent("""{ "state": "Fault" }""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, force.StatusCode);
            var note = await socket.ReceiveAsync(buffer, cts.Token);
            var message = System.Text.Encoding.UTF8.GetString(buffer, 0, note.Count);
            Assert.Contains("\"kind\":\"note\"", message);
            Assert.Contains("Fault", message);

            using var status = await http.GetAsync("api/v1/status");
            Assert.Contains("emulation: Project emulation", await status.Content.ReadAsStringAsync());
            await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, cts.Token);
        }

        await cts.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await run);
    }

    [Fact]
    public async Task Serve_refuses_a_missing_api_root()
    {
        var text = new StringWriter();
        Assert.Equal(ExitCodes.Usage, await CliApp.RunAsync(["serve", "--port", "0", "--api-token-file", Path.Combine(_dir, "t"), "--api-root", Path.Combine(_dir, "nope")], text));
        Assert.Contains("--api-root", text.ToString());
    }

    [Fact]
    public async Task Serve_reports_a_port_in_use()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port;

        var text = new StringWriter();
        var exit = await CliApp.RunAsync(["serve", "--port", port.ToString(), "--api-token-file", Path.Combine(_dir, "t")], text);
        Assert.Equal(ExitCodes.NoValidReply, exit);
        Assert.Contains("error:", text.ToString());
    }

    [Fact]
    public async Task Serve_refuses_a_bad_token_file()
    {
        var tokenPath = Path.Combine(_dir, "t");
        File.WriteAllText(tokenPath, "too-short");
        var text = new StringWriter();
        Assert.Equal(ExitCodes.Usage, await CliApp.RunAsync(["serve", "--port", "0", "--api-token-file", tokenPath], text));
        Assert.Contains("at least 32", text.ToString());
    }

    [Fact]
    public async Task Checked_in_OpenApi_document_is_up_to_date()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "ModbusToolBox.slnx"))) root = Path.GetDirectoryName(root)!;
        static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();

        var generated = await ApiDocument.GenerateAsync();
        Assert.Equal(Normalize(File.ReadAllText(Path.Combine(root, "schemas", "openapi.json"))), Normalize(generated));

        var path = Path.Combine(_dir, "openapi.json");
        var text = new StringWriter();
        Assert.Equal(ExitCodes.Ok, await CliApp.RunAsync(["api", "schema", "-o", path], text));
        Assert.Equal(Normalize(generated), Normalize(File.ReadAllText(path)));
    }
}
