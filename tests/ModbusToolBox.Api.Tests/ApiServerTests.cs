using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using ModbusToolBox.Api;

namespace ModbusToolBox.Api.Tests;

/// <summary>The routes and the token check, in memory.</summary>
public sealed class ApiServerTests : IAsyncLifetime
{
    private readonly string _token = ApiToken.NewToken();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private sealed class FakeHost : IApiHost
    {
        public string Kind => ApiHostKinds.App;
        public ApiWorkspace Workspace { get; } = new();
        public ApiStatus GetStatus() => new("9.9.9", ApiServer.ApiVersion, Kind,
            new ApiProject("Bench", @"C:\bench.mbtb.json", ["drive link"], ["drive"]), ["emulator: plant.json"]);
    }

    public async Task InitializeAsync()
    {
        _app = ApiServer.Build(new FakeHost(), new ApiServerOptions { Token = _token, TokenPath = @"C:\token-file" },
            b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private HttpRequestMessage Get(string path, string? token = null, string? host = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (host is not null) m.Headers.Host = host;
        return m;
    }

    [Fact]
    public async Task Status_reports_the_host_and_project()
    {
        using var reply = await _client.SendAsync(Get("/api/v1/status", _token));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("application/json", reply.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("9.9.9", root.GetProperty("version").GetString());
        Assert.Equal("v1", root.GetProperty("apiVersion").GetString());
        Assert.Equal("app", root.GetProperty("host").GetString());
        Assert.Equal("Bench", root.GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("drive link", root.GetProperty("project").GetProperty("connections")[0].GetString());
        Assert.Equal("emulator: plant.json", root.GetProperty("running")[0].GetString());
    }

    [Theory]
    [InlineData(null, "API token missing.")]
    [InlineData("wrong-token-wrong-token-wrong-token-wrong", "Wrong API token.")]
    public async Task Calls_without_the_right_token_get_401_problem_details(string? token, string title)
    {
        foreach (var path in new[] { "/api/v1/status", "/api/v1/openapi.json", "/api/v1/nothing-here", "/" })
        {
            using var reply = await _client.SendAsync(Get(path, token));
            Assert.Equal(HttpStatusCode.Unauthorized, reply.StatusCode);
            Assert.Equal("Bearer", reply.Headers.WwwAuthenticate.Single().Scheme);
            Assert.Equal("application/problem+json", reply.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
            Assert.Equal(title, doc.RootElement.GetProperty("title").GetString());
            Assert.Contains(@"C:\token-file", doc.RootElement.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task Token_in_another_scheme_is_refused()
    {
        var m = Get("/api/v1/status");
        m.Headers.Authorization = new AuthenticationHeaderValue("Basic", _token);
        using var reply = await _client.SendAsync(m);
        Assert.Equal(HttpStatusCode.Unauthorized, reply.StatusCode);
    }

    [Fact]
    public async Task Unknown_route_is_a_404_problem()
    {
        using var reply = await _client.SendAsync(Get("/api/v1/nothing-here", _token));
        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
        Assert.Equal("application/problem+json", reply.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:8502")]
    [InlineData("192.168.1.10")]
    public async Task Other_host_names_are_refused(string host)
    {
        using var reply = await _client.SendAsync(Get("/api/v1/status", _token, host));
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
    }

    [Theory]
    [InlineData("localhost:8502")]
    [InlineData("127.0.0.1:8502")]
    [InlineData("[::1]:8502")]
    public async Task Loopback_host_names_are_accepted(string host)
    {
        using var reply = await _client.SendAsync(Get("/api/v1/status", _token, host));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
    }

    [Fact]
    public async Task OpenApi_document_lists_status_and_the_bearer_scheme()
    {
        using var reply = await _client.SendAsync(Get("/api/v1/openapi.json", _token));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("Modbus Tool Box API", root.GetProperty("info").GetProperty("title").GetString());
        Assert.True(root.GetProperty("paths").TryGetProperty("/api/v1/status", out _));
        Assert.False(root.GetProperty("paths").TryGetProperty("/api/v1/openapi.json", out _));
        Assert.Equal("bearer", root.GetProperty("components").GetProperty("securitySchemes").GetProperty("bearer").GetProperty("scheme").GetString());
        Assert.Equal("http://localhost:8502", root.GetProperty("servers")[0].GetProperty("url").GetString());
    }

    [Fact]
    public void Refuses_a_short_token_or_a_bad_port()
    {
        Assert.Throws<ArgumentException>(() => ApiServer.Build(new FakeHost(), new ApiServerOptions { Token = "short" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ApiServer.Build(new FakeHost(), new ApiServerOptions { Token = _token, Port = 70000 }));
    }
}
