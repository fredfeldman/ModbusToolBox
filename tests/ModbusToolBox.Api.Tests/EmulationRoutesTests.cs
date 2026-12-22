using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using ModbusToolBox.Project;

namespace ModbusToolBox.Api.Tests;

/// <summary>Emulation and simulator control and the event WebSocket, in memory, with the emulators on loopback TCP.</summary>
public sealed class EmulationRoutesTests : IAsyncLifetime
{
    private const string Plant = """
        {
          "name": "Bench plant",
          "endpoints": [
            {
              "tcp": "127.0.0.1:0",
              "devices": [
                { "unit": 1, "name": "drive", "profile": "library:generic-vfd" },
                { "unit": 2 }
              ]
            }
          ]
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbtb-emu-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "mbtb-emu-out-" + Guid.NewGuid().ToString("N"));
    private readonly string _token = ApiToken.NewToken();
    private ApiWorkspace _workspace = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private sealed class Host(ApiWorkspace workspace) : IApiHost
    {
        public string Kind => ApiHostKinds.Serve;
        public ApiWorkspace Workspace => workspace;
        public ApiStatus GetStatus() => new("1", ApiServer.ApiVersion, Kind, Workspace.DescribeProject(), Workspace.Running());
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_dir, "plant.json"), Plant);
        File.WriteAllText(Path.Combine(_outside, "plant.json"), Plant);
        var path = Path.Combine(_dir, "bench.mbtb.json");
        new ProjectFile
        {
            Name = "Bench",
            Simulator = new ProjectSimulator { Listen = new ProjectConnection { Tcp = "127.0.0.1:0" }, Units = "5", Faults = ["delay=1"] },
        }.Save(path);
        _workspace = new ApiWorkspace(new ApiWorkspaceOptions(), ProjectFile.Load(path), path);
        _app = ApiServer.Build(new Host(_workspace), new ApiServerOptions { Token = _token }, b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await _workspace.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
    {
        using var m = new HttpRequestMessage(method, "/api/v1" + path);
        if (body is not null) m.Content = JsonContent.Create(body);
        using var reply = await _client.SendAsync(m);
        var text = await reply.Content.ReadAsStringAsync();
        return (reply.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> Get(string path) => Send(HttpMethod.Get, path);
    private Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object? body = null) => Send(HttpMethod.Post, path, body ?? new { });
    private Task<(HttpStatusCode Status, JsonElement Body)> Put(string path, object body) => Send(HttpMethod.Put, path, body);

    /// <summary>Starts the plant and adds a connection "emu" to it; returns the port.</summary>
    private async Task<int> StartPlant()
    {
        var (status, body) = await Post("/emulation/start", new { plant = "plant.json" });
        Assert.Equal(HttpStatusCode.OK, status);
        var port = body.GetProperty("endpoints")[0].GetProperty("port").GetInt32();
        (status, _) = await Post("/connections", new { name = "emu", tcp = $"127.0.0.1:{port}", timeoutMs = 500 });
        Assert.Equal(HttpStatusCode.Created, status);
        return port;
    }

    // ---------------- start / stop ----------------

    [Fact]
    public async Task Emulation_starts_from_a_plant_file_lists_its_devices_and_stops()
    {
        var (status, body) = await Get("/emulation");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("running").GetBoolean());

        (status, body) = await Post("/emulation/start", new { plant = "plant.json" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("running").GetBoolean());
        Assert.Equal("Bench plant", body.GetProperty("name").GetString());
        Assert.True(body.GetProperty("endpoints")[0].GetProperty("port").GetInt32() > 0);
        var devices = body.GetProperty("devices").EnumerateArray().ToList();
        Assert.Equal(["drive", "2"], devices.Select(d => d.GetProperty("id").GetString()));
        Assert.Equal("Initialising", devices[0].GetProperty("state").GetString());
        Assert.Contains("Running", devices[0].GetProperty("states").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(JsonValueKind.Null, devices[1].GetProperty("state").ValueKind);

        (status, body) = await Post("/emulation/start", new { plant = "plant.json" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("already running", body.GetProperty("title").GetString());

        (status, body) = await Get("/status");
        Assert.Contains(body.GetProperty("running").EnumerateArray(), r => r.GetString()!.StartsWith("emulation: Bench plant"));

        (status, _) = await Post("/emulation/stop");
        Assert.Equal(HttpStatusCode.NoContent, status);
        (_, body) = await Get("/emulation");
        Assert.False(body.GetProperty("running").GetBoolean());
        (status, _) = await Post("/emulation/stop");
        Assert.Equal(HttpStatusCode.NoContent, status);
        (status, body) = await Get("/emulation/devices/drive");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("isn't running", body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Start_refuses_files_outside_the_roots_and_bad_requests()
    {
        var (status, _) = await Post("/emulation/start", new { plant = Path.Combine(_outside, "plant.json") });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await Post("/emulation/start", new { tcp = "127.0.0.1:0", profile = Path.Combine(_outside, "x.json") });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await Post("/emulation/start", new { plant = "missing.json" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        (status, _) = await Post("/emulation/start", new { plant = "plant.json", tcp = "127.0.0.1:0" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Post("/emulation/start", new { tcp = "127.0.0.1:0", faults = new[] { "nonsense" } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Post("/emulation/start", new { tcp = "127.0.0.1:0", profile = "library:no-such-profile" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var (_, body) = await Post("/emulation/start");
        Assert.Contains("no emulation setup", body.GetProperty("title").GetString());

        // A port in use: the simulator on the emulation's port.
        var port = await StartPlant();
        (status, body) = await Post("/simulator/start", new { tcp = $"127.0.0.1:{port}" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("can't listen", body.GetProperty("title").GetString());
        Assert.False((await Get("/simulator")).Body.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task Simulator_starts_from_the_project_setup_or_a_listener()
    {
        var (status, body) = await Post("/simulator/start");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Project simulator", body.GetProperty("name").GetString());
        Assert.Equal("5", body.GetProperty("devices")[0].GetProperty("id").GetString());
        (_, body) = await Get("/simulator/devices/5/faults");
        Assert.Equal("endpoint", body[0].GetProperty("scope").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/simulator/stop")).Status);

        (status, body) = await Post("/simulator/start", new { tcp = "127.0.0.1:0", units = "1-3", sources = new[] { "hr:7=hr(6) * 2" } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["1", "2", "3"], body.GetProperty("devices").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        (status, _) = await Put("/simulator/devices/3/registers", new { table = "holding", address = 6, registers = new[] { 21 } });
        Assert.Equal(HttpStatusCode.NoContent, status);
        (_, body) = await Get("/simulator/devices/3/registers?address=6&count=2");
        Assert.Equal([21, 42], body.GetProperty("registers").EnumerateArray().Select(e => e.GetInt32()));
    }

    // ---------------- devices ----------------

    [Fact]
    public async Task Points_states_and_power_cycles_act_on_the_device()
    {
        await StartPlant();
        var (status, body) = await Post("/emulation/devices/drive/state", new { state = "Stopped" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Stopped", body.GetProperty("state").GetString());
        (_, body) = await Get("/emulation/devices/drive/points/StatusWord");
        Assert.Equal(0, body.GetProperty("value").GetDouble());

        (status, body) = await Put("/emulation/devices/drive/points/SpeedSetpoint", new { value = 25.5 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(25.5, body.GetProperty("value").GetDouble());
        Assert.Contains("25.5", body.GetProperty("display").GetString());

        // A master sees the forced value.
        (status, body) = await Post("/connections/emu/read", new { unit = 1, address = 1 });
        Assert.Equal(HttpStatusCode.OK, status);
        var (_, held) = await Get("/emulation/devices/drive/registers?address=1");
        Assert.NotEqual(0, held.GetProperty("registers")[0].GetInt32());
        Assert.Equal(held.GetProperty("registers")[0].GetInt32(), body.GetProperty("registers")[0].GetInt32());

        (_, body) = await Get("/emulation/devices/drive/points");
        Assert.Contains(body.EnumerateArray(), p => p.GetProperty("name").GetString() == "RampTime");

        (status, _) = await Put("/emulation/devices/drive/points/NoSuchPoint", new { value = 1 });
        Assert.Equal(HttpStatusCode.NotFound, status);
        (status, _) = await Put("/emulation/devices/drive/points/SpeedSetpoint", new { value = "fast" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, body) = await Post("/emulation/devices/drive/state", new { state = "Flying" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Running", body.GetProperty("detail").GetString());
        (status, _) = await Get("/emulation/devices/2/points");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, body) = await Get("/emulation/devices/9");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("drive, 2", body.GetProperty("detail").GetString());

        (status, body) = await Post("/emulation/devices/drive/power-cycle");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Initialising", body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Faults_are_added_per_device_and_cleared()
    {
        await StartPlant();
        var (status, body) = await Post("/emulation/devices/2/faults", new { rule = "exception=6" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("device", body[0].GetProperty("scope").GetString());

        (status, body) = await Post("/connections/emu/read", new { unit = 2, address = 0 });
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(6, body.GetProperty("modbusException").GetProperty("code").GetInt32());
        (_, body) = await Get("/emulation/devices/2/faults");
        Assert.True(body[0].GetProperty("fired").GetInt64() >= 1);

        (status, _) = await Post("/emulation/devices/2/faults", new { rule = "drop,unit=1" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Post("/emulation/devices/2/faults", new { rule = "explode" });
        Assert.Equal(HttpStatusCode.BadRequest, status);

        (status, body) = await Send(HttpMethod.Delete, "/emulation/devices/2/faults");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, body.GetArrayLength());
        (status, _) = await Post("/connections/emu/read", new { unit = 2, address = 0 });
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Registers_are_put_into_tables_a_master_reads()
    {
        await StartPlant();
        var (status, _) = await Put("/emulation/devices/2/registers", new { table = "input", address = 100, registers = new[] { 11, 22 } });
        Assert.Equal(HttpStatusCode.NoContent, status);
        (status, _) = await Put("/emulation/devices/2/registers", new { table = "discrete", address = 3, bits = new[] { true } });
        Assert.Equal(HttpStatusCode.NoContent, status);

        var (readStatus, body) = await Post("/connections/emu/read", new { unit = 2, table = "input", address = 100, count = 2 });
        Assert.True(readStatus == HttpStatusCode.OK, body.ToString());
        Assert.Equal([11, 22], body.GetProperty("registers").EnumerateArray().Select(e => e.GetInt32()));
        (_, body) = await Get("/emulation/devices/2/registers?table=discrete&address=3");
        Assert.True(body.GetProperty("bits")[0].GetBoolean());

        (status, _) = await Put("/emulation/devices/2/registers", new { table = "coils", address = 0, registers = new[] { 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Get("/emulation/devices/2/registers?address=65535&count=2");
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Activity_log_lists_requests_per_device()
    {
        await StartPlant();
        await Post("/connections/emu/read", new { unit = 2, address = 0, count = 3 });

        var (status, body) = await Get("/emulation/activity");
        Assert.Equal(HttpStatusCode.OK, status);
        var request = body.EnumerateArray().Single(a => a.GetProperty("kind").GetString() == "request");
        Assert.Equal("2", request.GetProperty("device").GetString());
        Assert.Equal("emulation", request.GetProperty("source").GetString());
        Assert.NotNull(request.GetProperty("request").GetString());
        var seq = request.GetProperty("seq").GetInt64();

        (_, body) = await Get($"/emulation/activity?after={seq}");
        Assert.DoesNotContain(body.EnumerateArray(), a => a.GetProperty("seq").GetInt64() <= seq);
        (_, body) = await Get("/emulation/devices/drive/activity");
        Assert.DoesNotContain(body.EnumerateArray(), a => a.GetProperty("kind").GetString() == "request");

        await Post("/emulation/devices/drive/state", new { state = "Fault" });
        (_, body) = await Get("/emulation/devices/drive/activity");
        Assert.Contains(body.EnumerateArray(), a => a.GetProperty("kind").GetString() == "note" && a.GetProperty("note").GetString()!.Contains("Fault"));
    }

    // ---------------- events ----------------

    private async Task<WebSocket> Connect(string query, string? token = null)
    {
        var ws = _app.GetTestServer().CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Authorization = "Bearer " + (token ?? _token);
        return await ws.ConnectAsync(new Uri("ws://localhost/api/v1/events" + query), CancellationToken.None);
    }

    private static async Task<JsonElement> Receive(WebSocket socket, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await socket.ReceiveAsync(buffer, cts.Token);
            ms.Write(buffer, 0, r.Count);
        } while (!r.EndOfMessage);
        return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
    }

    private static async Task<JsonElement> ReceiveUntil(WebSocket socket, Func<JsonElement, bool> match)
    {
        while (true)
        {
            var m = await Receive(socket);
            if (match(m)) return m;
        }
    }

    private static Func<JsonElement, bool> IsTraffic(string direction) =>
        m => m.GetProperty("topic").GetString() == "traffic" && m.GetProperty("data").GetProperty("direction").GetString() == direction;

    private static bool IsActivity(JsonElement m) =>
        m.GetProperty("topic").GetString() == "emulation" && m.GetProperty("data").GetProperty("kind").GetString() == "request";

    private static Task SendText(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    [Fact]
    public async Task Event_stream_sends_traffic_and_emulation_activity()
    {
        await StartPlant();
        using var socket = await Connect("?topic=traffic&topic=emulation");
        var hello = await Receive(socket);
        Assert.Equal("subscribed", hello.GetProperty("topic").GetString());
        Assert.Equal(["emulation", "traffic"], hello.GetProperty("data").GetProperty("topics").EnumerateArray().Select(t => t.GetString()));

        Assert.Equal(HttpStatusCode.OK, (await Post("/connections/emu/read", new { unit = 2, address = 0 })).Status);

        // The emulator logs the request before the master sees the reply, so the order of topics varies.
        var seen = new List<JsonElement>();
        while (!(seen.Any(IsTraffic("Request")) && seen.Any(IsTraffic("Response")) && seen.Any(IsActivity)))
            seen.Add(await Receive(socket));
        var tx = seen.First(IsTraffic("Request"));
        Assert.Equal("emu", tx.GetProperty("data").GetProperty("link").GetString());
        Assert.Equal(3, tx.GetProperty("data").GetProperty("function").GetInt32());
        Assert.True(seen.First(IsTraffic("Response")).GetProperty("data").GetProperty("replyMs").GetDouble() >= 0);
        var activity = seen.First(IsActivity);
        Assert.Equal("2", activity.GetProperty("data").GetProperty("device").GetString());
        Assert.True(DateTime.TryParse(activity.GetProperty("time").GetString(), out _));

        // Unsubscribing from traffic: the next read brings only emulation messages.
        await SendText(socket, """{"unsubscribe": ["traffic"]}""");
        var changed = await ReceiveUntil(socket, m => m.GetProperty("topic").GetString() == "subscribed");
        Assert.Equal(["emulation"], changed.GetProperty("data").GetProperty("topics").EnumerateArray().Select(t => t.GetString()));
        await Post("/connections/emu/read", new { unit = 2, address = 0 });
        var next = await ReceiveUntil(socket, m => m.GetProperty("topic").GetString() == "emulation" && m.GetProperty("data").GetProperty("kind").GetString() == "request");
        Assert.Equal("emulation", next.GetProperty("topic").GetString());

        await SendText(socket, """{"subscribe": ["jobs"]}""");
        var error = await ReceiveUntil(socket, m => m.GetProperty("topic").GetString() == "error");
        Assert.Contains("later version", error.GetProperty("data").GetProperty("message").GetString());
        await SendText(socket, "not json");
        error = await ReceiveUntil(socket, m => m.GetProperty("topic").GetString() == "error");
        Assert.Contains("JSON", error.GetProperty("data").GetProperty("message").GetString());

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Fact]
    public async Task Event_stream_needs_the_token_a_websocket_and_known_topics()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => Connect("", token: "wrong-token-wrong-token-wrong-token"));
        await Assert.ThrowsAnyAsync<Exception>(() => Connect("?topic=nonsense"));
        var (status, body) = await Get("/events");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("WebSocket", body.GetProperty("title").GetString());
    }

    [Fact]
    public void A_slow_subscriber_is_cut_off_without_holding_up_publishers()
    {
        var events = new ApiEvents(capacity: 3);
        using var slow = events.Subscribe();
        slow.Subscribe(["traffic"]);
        using var other = events.Subscribe();
        other.Subscribe(["emulation"]);
        Assert.True(events.Wants("traffic"));

        for (var i = 0; i < 10; i++) events.Publish("traffic", new { i });
        Assert.True(slow.Overflowed);
        Assert.False(other.Overflowed);
        var queued = new List<string>();
        while (slow.Messages.TryRead(out var m)) queued.Add(m);
        Assert.Equal(3, queued.Count);
        Assert.True(slow.Messages.Completion.IsCompleted);
        Assert.Contains("\"topic\":\"traffic\"", queued[0]);

        slow.Dispose();
        Assert.False(events.Wants("traffic"));
        Assert.Equal(["'jobs' comes in a later version", "no topic 'x'"], ApiEvents.Unknown(["traffic", "jobs", "x"]));
    }
}
