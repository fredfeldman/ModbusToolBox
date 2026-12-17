using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace ModbusToolBox.Api;

/// <summary>Title, the bearer scheme and a fixed server address, so the document doesn't depend on the port it was fetched from.</summary>
internal sealed class ApiDocumentTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken ct)
    {
        document.Info = new OpenApiInfo
        {
            Title = "Modbus Tool Box API",
            Version = ApiServer.ApiVersion,
            Description = "Drive Modbus Tool Box from other programs. Served on loopback by the app (--api) and by 'mbtb serve'. " +
                          "Every call needs 'Authorization: Bearer <token>'; the token is in %LOCALAPPDATA%\\ModbusToolBox\\api-token. " +
                          "Errors are application/problem+json.",
            License = new OpenApiLicense { Name = "MIT", Identifier = "MIT" },
        };
        document.Servers = [new OpenApiServer { Url = $"http://localhost:{ApiServer.DefaultPort}" }];
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["bearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "The token from the API token file.",
            },
        };
        document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearer", document)] = [] }];
        return Task.CompletedTask;
    }
}

/// <summary>Makes the OpenAPI document (checked into <c>schemas/openapi.json</c> by <c>mbtb api schema</c>).</summary>
public static class ApiDocument
{
    public static async Task<string> GenerateAsync(CancellationToken ct = default)
    {
        var token = ApiToken.NewToken();
        await using var workspace = new ApiWorkspace();
        await using var server = await ApiServer.StartAsync(new DocumentHost(workspace), new ApiServerOptions { Port = 0, Token = token }, ct);
        using var http = new HttpClient { BaseAddress = server.BaseAddress };
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var json = await http.GetStringAsync(ApiServer.OpenApiPath, ct);
        // Re-indent the same way on every machine, without escaping quotes and <> (the file is read by people too).
        return JsonNode.Parse(json)!.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n";
    }

    private sealed class DocumentHost(ApiWorkspace workspace) : IApiHost
    {
        public string Kind => ApiHostKinds.Serve;
        public ApiWorkspace Workspace => workspace;
        public ApiStatus GetStatus() => new(ApiServer.ProductVersion, ApiServer.ApiVersion, Kind, null, []);
    }
}
