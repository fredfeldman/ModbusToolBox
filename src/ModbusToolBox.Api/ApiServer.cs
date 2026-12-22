using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ModbusToolBox.Api;

/// <summary>How the API server listens.</summary>
public sealed record ApiServerOptions
{
    /// <summary>Loopback port; 0 picks a free one (see <see cref="ApiServer.BaseAddress"/>).</summary>
    public int Port { get; init; } = ApiServer.DefaultPort;

    /// <summary>The bearer token clients must send (<see cref="ApiToken.LoadOrCreate"/>).</summary>
    public required string Token { get; init; }

    /// <summary>Where the token is kept, for the hint in a 401 reply.</summary>
    public string? TokenPath { get; init; }
}

/// <summary>
/// The integration API: HTTP + JSON under <c>/api/v1</c> on loopback only, every call with the bearer token.
/// Errors are <c>application/problem+json</c>.
/// </summary>
public sealed class ApiServer : IAsyncDisposable
{
    public const int DefaultPort = 8502;
    public const string ApiVersion = "v1";
    public const string BasePath = "/api/" + ApiVersion;
    public const string OpenApiPath = BasePath + "/openapi.json";

    public static string ProductVersion { get; } =
        typeof(ApiServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    /// <summary>
    /// Same naming as the profile and project files: camelCase, enums as camelCase strings. Nulls are sent as
    /// <c>null</c>, so every property the OpenAPI document lists as required is there.
    /// </summary>
    public static void ConfigureJson(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        // Numbers are JSON numbers (the web default also takes "5"), so the document says "integer", not "integer or string".
        o.NumberHandling = JsonNumberHandling.Strict;
    }

    private readonly WebApplication _app;

    private ApiServer(WebApplication app) => _app = app;

    /// <summary>For example <c>http://localhost:8502</c>; the real port when <see cref="ApiServerOptions.Port"/> was 0.</summary>
    public Uri BaseAddress { get; private set; } = new("http://localhost/");

    /// <summary>Starts listening. Throws <see cref="IOException"/> when the port is taken.</summary>
    public static async Task<ApiServer> StartAsync(IApiHost host, ApiServerOptions options, CancellationToken ct = default)
    {
        var app = Build(host, options);
        var server = new ApiServer(app);
        try
        {
            await app.StartAsync(ct);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        var bound = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(bound.Replace("[::]", "localhost").Replace("*", "localhost")).Port;
        server.BaseAddress = new Uri($"http://localhost:{port}/");
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }

    /// <summary>
    /// The configured application, not started. <paramref name="configure"/> runs before it is built
    /// (tests replace the server with an in-memory one there).
    /// </summary>
    public static WebApplication Build(IApiHost host, ApiServerOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        if (options.Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(options), "Port must be 0–65535.");
        if (options.Token.Length < ApiToken.MinimumLength) throw new ArgumentException("The API token is too short.", nameof(options));

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "ModbusToolBox.Api",
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });
        // Nothing from appsettings.json or ASPNETCORE_* variables: a stray file must not open another endpoint.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, NoConsoleLifetime>(); // Ctrl+C belongs to the program, not the server
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            if (options.Port == 0) k.Listen(IPAddress.Loopback, 0);
            else k.ListenLocalhost(options.Port); // 127.0.0.1 and ::1
        });

        builder.Services.AddSingleton(host);
        builder.Services.AddProblemDetails();
        builder.Services.ConfigureHttpJsonOptions(o => ConfigureJson(o.SerializerOptions));
        // Only localhost names: a web page that rebinds its own name to 127.0.0.1 gets 400.
        builder.Services.Configure<HostFilteringOptions>(o =>
        {
            o.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"];
            o.AllowEmptyHosts = false;
            o.IncludeFailureMessage = false;
        });
        builder.Services.AddOpenApi(ApiVersion, o => o.AddDocumentTransformer(new ApiDocumentTransformer()));

        configure?.Invoke(builder);
        var app = builder.Build();

        app.UseHostFiltering();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Use((ctx, next) => CheckToken(ctx, next, options));
        app.Use(async (ctx, next) =>
        {
            try { await next(ctx); }
            catch (ApiException ex) when (!ctx.Response.HasStarted) { await ex.ToResult().ExecuteAsync(ctx); }
        });

        app.MapOpenApi(BasePath + "/openapi.json").ExcludeFromDescription();
        var api = app.MapGroup(BasePath);
        api.MapGet("/status", (IApiHost h) => h.GetStatus())
            .WithName("GetStatus")
            .WithTags("Status")
            .WithSummary("Version, which program answers, the open project and what is running.");
        MasterRoutes.Map(api);
        EmulationRoutes.Map(api);
        return app;
    }

    private static async Task CheckToken(HttpContext ctx, RequestDelegate next, ApiServerOptions options)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        var given = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        if (ApiToken.Matches(options.Token, given))
        {
            await next(ctx);
            return;
        }
        ctx.Response.Headers.WWWAuthenticate = "Bearer";
        await Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: given is null ? "API token missing." : "Wrong API token.",
            detail: $"Send the header 'Authorization: Bearer <token>'. The token is in {options.TokenPath ?? "the API token file"}.")
            .ExecuteAsync(ctx);
    }

    /// <summary>Leaves Ctrl+C and SIGTERM to the program hosting the API.</summary>
    private sealed class NoConsoleLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
