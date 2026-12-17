using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Api.Tests;

/// <summary>The master routes in memory, against a simulator on a real loopback socket.</summary>
public sealed class MasterRoutesTests : IAsyncLifetime
{
    private const string Profile = """
        {
          "schemaVersion": 2,
          "name": "Test drive",
          "points": [
            { "name": "Speed", "table": "holdingRegisters", "address": 0, "type": "u16", "scale": 0.1, "unit": "Hz" },
            { "name": "Mode", "table": "holdingRegisters", "address": 1, "enum": { "0": "Stopped", "1": "Running" } },
            { "name": "Power", "table": "holdingRegisters", "address": 10, "type": "f32", "unit": "kW", "access": "readOnly" },
            { "name": "Model", "table": "holdingRegisters", "address": 20, "type": "ascii", "size": 2, "access": "readOnly" },
            { "name": "Run", "table": "coils", "address": 0 }
          ]
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbtb-api-" + Guid.NewGuid().ToString("N"));
    private readonly string _token = ApiToken.NewToken();
    private readonly ModbusSimulator _sim = new();
    private SimulatorEndpoint _endpoint = null!;
    private ApiWorkspace _workspace = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private SimulatedDevice _device = null!;

    private sealed class Host(ApiWorkspace workspace) : IApiHost
    {
        public string Kind => ApiHostKinds.Serve;
        public ApiWorkspace Workspace => workspace;
        public ApiStatus GetStatus() => new("1", ApiServer.ApiVersion, Kind, Workspace.DescribeProject(), Workspace.Links.OpenLinks());
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _device = _sim.AddDevice(1);
        _endpoint = _sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0), FramingMode.Tcp);
        File.WriteAllText(Path.Combine(_dir, "drive.json"), Profile);
        var path = Path.Combine(_dir, "bench.mbtb.json");
        new ProjectFile
        {
            Name = "Bench",
            Connections =
            [
                new ProjectConnection { Name = "plc", Tcp = $"127.0.0.1:{_endpoint.Port}", TimeoutMs = 300 },
                new ProjectConnection { Name = "plc-rw", Tcp = $"127.0.0.1:{_endpoint.Port}", TimeoutMs = 300, AllowWrites = true },
            ],
            Devices =
            [
                new ProjectDevice { Name = "drive", Connection = "plc-rw", Unit = 1, Profile = "drive.json", Points = ["Speed", "Mode"] },
                new ProjectDevice { Name = "drive-ro", Connection = "plc", Unit = 1, Profile = "drive.json" },
            ],
        }.Save(path);
        _workspace = new ApiWorkspace(new ApiWorkspaceOptions { LinkIdleTime = TimeSpan.FromMilliseconds(300) }, ProjectFile.Load(path), path);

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
        await _endpoint.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
    {
        using var m = new HttpRequestMessage(method, "/api/v1" + path);
        if (body is not null) m.Content = JsonContent.Create(body);
        using var reply = await _client.SendAsync(m);
        var text = await reply.Content.ReadAsStringAsync();
        return (reply.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body) => Send(HttpMethod.Post, path, body);

    // ---------------- read ----------------

    [Fact]
    public async Task Read_returns_registers_and_typed_values()
    {
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 0, [250, 1]);
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 10, RegisterConverter.FromSingle(7.5f));

        var (status, body) = await Post("/connections/plc/read", new { address = 0, count = 2 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([250, 1], body.GetProperty("registers").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal([250.0, 1.0], body.GetProperty("values").EnumerateArray().Select(e => e.GetDouble()));
        Assert.Equal("plc", body.GetProperty("connection").GetString());
        Assert.Equal(2, body.GetProperty("quantity").GetInt32());
        Assert.Contains("ReadHoldingRegisters", body.GetProperty("function").GetString());

        (status, body) = await Post("/connections/plc/read", new { address = 10, type = "f32" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(7.5, body.GetProperty("values")[0].GetDouble());
        Assert.Equal(2, body.GetProperty("registers").GetArrayLength());
    }

    [Fact]
    public async Task Read_of_coils_returns_bits()
    {
        _device.Data.WriteBits(DataTable.Coils, 3, [true, false, true]);
        var (status, body) = await Post("/connections/plc/read", new { table = "coils", address = 3, count = 3 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([true, false, true], body.GetProperty("bits").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("registers").ValueKind);
    }

    [Fact]
    public async Task A_device_exception_is_a_502_with_its_code()
    {
        _sim.UnknownUnit = UnknownUnitPolicy.GatewayPathUnavailable;
        var (status, body) = await Post("/connections/plc/read", new { unit = 9 });
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(10, body.GetProperty("modbusException").GetProperty("code").GetInt32());
        Assert.Equal("gatewayPathUnavailable", body.GetProperty("modbusException").GetProperty("name").GetString());
        Assert.Equal("exceptionResponse", body.GetProperty("outcome").GetString());
        Assert.Equal(9, body.GetProperty("unit").GetInt32());
    }

    [Fact]
    public async Task No_reply_is_a_504()
    {
        var (status, body) = await Post("/connections/plc/read", new { unit = 9 }); // unknown units are ignored
        Assert.Equal(HttpStatusCode.GatewayTimeout, status);
        Assert.Equal("timeout", body.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("""{ "count": 0 }""", "count")]
    [InlineData("""{ "count": 126 }""", "spec limit")]
    [InlineData("""{ "unit": 300 }""", "unit")]
    [InlineData("""{ "address": 70000 }""", "address")]
    [InlineData("""{ "table": "nonsense" }""", null)]
    public async Task Bad_reads_are_400(string json, string? inTitle)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, "/api/v1/connections/plc/read") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        using var reply = await _client.SendAsync(m);
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Equal("application/problem+json", reply.Content.Headers.ContentType?.MediaType);
        if (inTitle is not null) Assert.Contains(inTitle, await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_connection_is_404()
    {
        var (status, body) = await Post("/connections/nope/read", new { });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("plc", body.GetProperty("detail").GetString());
    }

    // ---------------- write ----------------

    [Fact]
    public async Task Writes_need_a_connection_that_allows_them()
    {
        var (status, body) = await Post("/connections/plc/write", new { address = 5, registers = new[] { 42 } });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("allowWrites", body.GetProperty("detail").GetString());
        Assert.Equal(0, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 5, 1)[0]);

        (status, body) = await Post("/connections/plc-rw/write", new { address = 5, registers = new[] { 42 } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("confirmed").GetBoolean());
        Assert.Contains("WriteSingleRegister", body.GetProperty("function").GetString());
        Assert.Equal(42, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 5, 1)[0]);
    }

    [Fact]
    public async Task Write_encodes_typed_values_text_and_coils()
    {
        var (status, body) = await Post("/connections/plc-rw/write", new { address = 10, values = new[] { 12.25, -1 }, type = "f32", wordOrder = "cdab" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(4, body.GetProperty("quantity").GetInt32());
        var regs = _device.Data.ReadRegisters(DataTable.HoldingRegisters, 10, 4);
        Assert.Equal(12.25f, RegisterConverter.ToSingle(regs.AsSpan(0, 2), WordOrder.WordSwap));
        Assert.Equal(-1f, RegisterConverter.ToSingle(regs.AsSpan(2, 2), WordOrder.WordSwap));

        (status, _) = await Post("/connections/plc-rw/write", new { address = 20, text = "AB12" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("AB12", RegisterConverter.ToAsciiString(_device.Data.ReadRegisters(DataTable.HoldingRegisters, 20, 2)));

        (status, _) = await Post("/connections/plc-rw/write", new { table = "coils", address = 7, coils = new[] { true, true } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([true, true], _device.Data.ReadBits(DataTable.Coils, 7, 2));

        (status, _) = await Post("/connections/plc-rw/write", new { address = 0, values = new[] { 1.5 } });
        Assert.Equal(HttpStatusCode.BadRequest, status); // u16 needs a whole number
        (status, _) = await Post("/connections/plc-rw/write", new { address = 0, values = new[] { 1 }, registers = new[] { 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Post("/connections/plc-rw/write", new { address = 0, values = new[] { 70000 } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    // ---------------- raw ----------------

    [Fact]
    public async Task Raw_sends_the_pdu_and_returns_the_reply()
    {
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 0, [0x1234, 0x5678]);
        var (status, body) = await Post("/connections/plc/raw", new { pdu = "03 0000 0002" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("030412345678", body.GetProperty("responsePdu").GetString());
        Assert.Equal("success", body.GetProperty("outcome").GetString());

        _sim.UnknownUnit = UnknownUnitPolicy.GatewayTargetFailedToRespond;
        (status, body) = await Post("/connections/plc/raw", new { unit = 8, pdu = "03-00-00-00-01" });
        Assert.Equal(HttpStatusCode.OK, status); // an exception reply is still a reply
        Assert.Equal("exceptionResponse", body.GetProperty("outcome").GetString());
        Assert.Equal(11, body.GetProperty("modbusException").GetProperty("code").GetInt32());
        Assert.Equal("830B", body.GetProperty("responsePdu").GetString());
    }

    [Fact]
    public async Task Raw_writes_need_allow_writes_and_bad_hex_is_400()
    {
        var (status, _) = await Post("/connections/plc/raw", new { pdu = "06 0001 0005" });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await Post("/connections/plc-rw/raw", new { pdu = "06 0001 0005" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(5, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 1, 1)[0]);

        (status, _) = await Post("/connections/plc/raw", new { pdu = "0G" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Post("/connections/plc/raw", new { pdu = "" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData("030000000A", true)]
    [InlineData("2B0E0100", true)]
    [InlineData("0800000102", true)]
    [InlineData("080001FF00", false)] // restart communications
    [InlineData("0800040000", false)] // force listen-only
    [InlineData("050000FF00", false)]
    [InlineData("1700000001000100010200FF", false)]
    [InlineData("41", false)] // user-defined: may do anything
    public void Only_reads_count_as_reads(string hex, bool read) =>
        Assert.Equal(read, MasterRoutes.IsRead(Convert.FromHexString(hex)));

    // ---------------- points ----------------

    [Fact]
    public async Task Points_are_read_scaled_with_units_and_labels()
    {
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 0, [505, 1]);
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 10, RegisterConverter.FromSingle(3.5f));
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 20, RegisterConverter.FromAsciiString("VF-9", 2));

        var (status, body) = await Send(HttpMethod.Get, "/devices/drive/points");
        Assert.Equal(HttpStatusCode.OK, status);
        var points = body.GetProperty("points").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        Assert.Equal(5, points.Count);
        Assert.Equal(50.5, points["Speed"].GetProperty("value").GetDouble(), 6);
        Assert.Equal("Hz", points["Speed"].GetProperty("unit").GetString());
        Assert.Contains("Running", points["Mode"].GetProperty("display").GetString());
        Assert.Equal(3.5, points["Power"].GetProperty("value").GetDouble());
        Assert.Equal("VF-9", points["Model"].GetProperty("text").GetString());
        Assert.Equal("plc-rw", body.GetProperty("connection").GetString());

        (status, body) = await Send(HttpMethod.Get, "/devices/drive/points?name=mode&name=Power");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Mode", "Power"], body.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("name").GetString()));

        (status, body) = await Post("/devices/drive/poll", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Speed", "Mode"], body.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("name").GetString()));

        (status, body) = await Send(HttpMethod.Get, "/devices/drive/points/speed");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(50.5, body.GetProperty("value").GetDouble(), 6);
        Assert.Equal([505], body.GetProperty("raw").EnumerateArray().Select(e => e.GetInt32()));

        (status, _) = await Send(HttpMethod.Get, "/devices/drive/points?name=Nope");
        Assert.Equal(HttpStatusCode.NotFound, status);
        (status, _) = await Send(HttpMethod.Get, "/devices/nope/points/Speed");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Points_are_written_in_engineering_units_and_labels()
    {
        var (status, body) = await Send(HttpMethod.Put, "/devices/drive/points/Speed", new { value = 25.5 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Speed", body.GetProperty("point").GetString());
        Assert.Equal(255, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 0, 1)[0]);

        (status, _) = await Send(HttpMethod.Put, "/devices/drive/points/Mode", new { value = "Running" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 1, 1)[0]);

        (status, _) = await Send(HttpMethod.Put, "/devices/drive/points/Run", new { value = true });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(_device.Data.ReadBits(DataTable.Coils, 0, 1)[0]);

        (status, body) = await Send(HttpMethod.Put, "/devices/drive/points/Power", new { value = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("read-only", body.GetProperty("title").GetString());

        (status, _) = await Send(HttpMethod.Put, "/devices/drive-ro/points/Speed", new { value = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    // ---------------- connections, project, links ----------------

    [Fact]
    public async Task Connections_can_be_added_listed_and_removed()
    {
        var (status, body) = await Post("/connections", new { name = "bench", tcp = $"127.0.0.1:{_endpoint.Port}", allowWrites = true });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("api", body.GetProperty("source").GetString());
        Assert.True(body.GetProperty("allowWrites").GetBoolean());

        (status, _) = await Post("/connections/bench/write", new { address = 30, registers = new[] { 7 } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(7, _device.Data.ReadRegisters(DataTable.HoldingRegisters, 30, 1)[0]);

        (status, body) = await Send(HttpMethod.Get, "/connections");
        Assert.Equal(["plc", "plc-rw", "bench"], body.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.True(body[2].GetProperty("open").GetBoolean());
        Assert.False(body[0].GetProperty("open").GetBoolean());

        Assert.Equal(HttpStatusCode.Conflict, (await Post("/connections", new { name = "BENCH", tcp = "127.0.0.1" })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Post("/connections", new { name = "plc", tcp = "127.0.0.1" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/connections", new { name = "two", tcp = "127.0.0.1", udp = "127.0.0.1" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/connections", new { tcp = "127.0.0.1" })).Status);

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, "/connections/plc")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/connections/bench")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/connections/bench")).Status);
    }

    [Fact]
    public async Task Certificates_of_added_connections_must_be_in_an_allowed_folder()
    {
        var (status, _) = await Post("/connections", new { name = "sec", tls = "127.0.0.1", security = new { certificate = @"C:\Windows\win.ini" } });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await Post("/connections", new { name = "sec", tls = "127.0.0.1", security = new { certificate = @"..\..\elsewhere.pfx" } });
        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    [Fact]
    public async Task Projects_open_only_from_allowed_folders()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        new ProjectFile { Name = "Other", Connections = [new ProjectConnection { Name = "line2", Tcp = "127.0.0.1:1502" }] }.Save(Path.Combine(sub, "other.mbtb.json"));
        await Post("/connections/plc/read", new { });
        Assert.True(_workspace.Links.IsOpen("plc"));

        var (status, body) = await Post("/project/open", new { path = @"other\other.mbtb.json" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Other", body.GetProperty("name").GetString());
        Assert.False(_workspace.Links.IsOpen("plc")); // the old project's links are closed
        (status, body) = await Send(HttpMethod.Get, "/project");
        Assert.Equal(["line2"], body.GetProperty("connections").EnumerateArray().Select(c => c.GetString()));

        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/project/open", new { path = Path.Combine(Path.GetTempPath(), "x.mbtb.json") })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/project/open", new { path = @"..\x.mbtb.json" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/project/open", new { path = "missing.mbtb.json" })).Status);
        File.WriteAllText(Path.Combine(_dir, "bad.mbtb.json"), "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/project/open", new { path = "bad.mbtb.json" })).Status);
    }

    [Fact]
    public async Task Without_allowed_folders_no_file_is_opened()
    {
        await using var ws = new ApiWorkspace();
        var ex = await Assert.ThrowsAsync<ApiException>(() => ws.OpenProjectAsync(Path.Combine(_dir, "bench.mbtb.json")));
        Assert.Equal(403, ex.Status);
        Assert.Contains("--api-root", ex.Detail);
    }

    [Fact]
    public async Task Links_stay_open_between_calls_and_close_when_idle()
    {
        Assert.Equal(HttpStatusCode.OK, (await Post("/connections/plc/read", new { })).Status);
        Assert.True(_workspace.Links.IsOpen("plc"));
        var (_, status) = await Send(HttpMethod.Get, "/status");
        Assert.Contains("link plc: TCP 127.0.0.1", status.GetProperty("running")[0].GetString());

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_workspace.Links.IsOpen("plc") && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.False(_workspace.Links.IsOpen("plc"));

        Assert.Equal(HttpStatusCode.OK, (await Post("/connections/plc/read", new { })).Status); // reopens
    }

    [Fact]
    public async Task Calls_on_one_link_run_in_turn()
    {
        _device.Data.WriteRegisters(DataTable.HoldingRegisters, 0, [1, 2, 3, 4]);
        var calls = Enumerable.Range(0, 20).Select(i => Post("/connections/plc/read", new { address = i % 4 })).ToList();
        var results = await Task.WhenAll(calls);
        for (var i = 0; i < results.Length; i++)
        {
            Assert.Equal(HttpStatusCode.OK, results[i].Status);
            Assert.Equal(i % 4 + 1, results[i].Body.GetProperty("registers")[0].GetInt32());
        }
    }
}
