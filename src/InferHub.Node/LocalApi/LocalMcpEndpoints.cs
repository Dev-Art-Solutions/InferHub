using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Node.Configuration;
using InferHub.Shared.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 165: <c>/mcp</c> on a solo node — the same Streamable HTTP envelope the hub serves (154 D1, now
/// <see cref="McpProtocol"/>), with this node's services as tools. Every tool runs on the route that already serves it here
/// (165 D1), so a picture through MCP is the picture <c>/v1/images/generations</c> draws, metered and limited the same way.
/// <see cref="LocalApiAuthMiddleware"/> checks the key before this runs (165 D3); this checks the <c>Origin</c>.
/// </summary>
public static class LocalMcpEndpoints
{
    public const string Path = "/mcp";
    private const string SessionHeader = "Mcp-Session-Id";
    private const string ProtocolHeader = "MCP-Protocol-Version";
    private const int MaxBodyBytes = 4 * 1024 * 1024;

    private static readonly McpToolSpec[] Tools = [.. McpServiceTools.RouteModels, .. McpServiceTools.Services];

    public static IEndpointRouteBuilder MapLocalMcpEndpoints(this IEndpointRouteBuilder app)
    {
        var sessions = new McpSessions();
        var calls = new McpCalls();

        // A Func, not a lambda: `(HttpContext c) => Task<IResult>` binds to the RequestDelegate overload, which
        // throws the IResult away and answers an empty 200 — found by McpServicesTests.
        app.MapPost(Path, (Func<HttpContext, Task<IResult>>)(context => HandlePostAsync(context, sessions, calls))).DisableAntiforgery();
        app.MapGet(Path, (HttpContext context) =>
        {
            context.Response.Headers.Allow = "POST, DELETE";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        });
        app.MapDelete(Path, (HttpContext context) =>
            Refused(context) ?? (sessions.End(context.Request.Headers[SessionHeader].ToString(), Who(context)) ? Results.NoContent() : Results.NotFound()));
        return app;
    }

    private static IResult? Refused(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return null;
        }

        var options = context.RequestServices.GetRequiredService<IOptions<LocalApiOptions>>().Value.Mcp;
        var own = Uri.TryCreate(origin, UriKind.Absolute, out var parsed)
                  && string.Equals(parsed.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
        return own || options.AllowedOrigins.Any(a => string.Equals(a.Trim().TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            ? null
            : Results.Json(new { error = $"origin '{origin}' may not call {Path}; add it to LocalApi:Mcp:AllowedOrigins" }, statusCode: 403);
    }

    /// <summary>Whom a session is bound to: the key's hash, never the key; "local" where no key is asked for.</summary>
    private static string Who(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? "key:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(header[7..].Trim())))[..16]
            : "local";
    }

    private static async Task<IResult> HandlePostAsync(HttpContext context, McpSessions sessions, McpCalls calls)
    {
        if (Refused(context) is { } refused)
        {
            return refused;
        }

        var version = context.Request.Headers[ProtocolHeader].ToString();
        if (version.Length > 0 && !McpProtocol.ProtocolVersions.Contains(version))
        {
            return Results.Json(new { error = $"unsupported {ProtocolHeader} '{version}'; this server speaks {string.Join(", ", McpProtocol.ProtocolVersions)}" }, statusCode: 400);
        }

        var who = Who(context);
        var sessionId = context.Request.Headers[SessionHeader].ToString();
        if (sessionId.Length > 0 && !sessions.Touch(sessionId, who))
        {
            return Text(McpProtocol.Error(null, -32001, "session not found; initialize again"), 404);
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            return Text(McpProtocol.Error(null, -32600, $"request larger than {MaxBodyBytes} bytes"), 413);
        }

        JsonNode? message;
        try
        {
            message = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException ex)
        {
            return Text(McpProtocol.Error(null, -32700, "parse error: " + ex.Message), 400);
        }

        var host = new Host(context, sessions, who);
        var seconds = context.RequestServices.GetRequiredService<IOptions<LocalApiOptions>>().Value.Mcp.ProgressSeconds;
        var exchange = new McpExchange(who, calls, Heartbeat: TimeSpan.FromSeconds(Math.Max(0, seconds)));

        // 166 D1, as on the hub: a call that asks for progress is answered as a stream; anything else is one JSON body.
        if (McpProtocol.ProgressTokenOf(message) is not null
            && context.Request.Headers.Accept.Any(value => value is not null && value.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.Body.FlushAsync(context.RequestAborted);

            async Task WriteAsync(JsonNode node)
            {
                await context.Response.WriteAsync("event: message\ndata: " + node.ToJsonString() + "\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            if (await McpProtocol.HandleAsync(message, host, context.RequestAborted, exchange with { Notify = WriteAsync }) is { } last)
            {
                await WriteAsync(last);
            }

            return Results.Empty;
        }

        var answer = await McpProtocol.HandleAsync(message, host, context.RequestAborted, exchange);
        return answer is null ? Results.Accepted() : Text(answer, 200);
    }

    private static IResult Text(JsonNode node, int status) => Results.Text(node.ToJsonString(), "application/json", statusCode: status);

    private sealed class Host(HttpContext context, McpSessions sessions, string who) : IMcpHost
    {
        public McpServerInfo Info { get; } = new(
            "inferhub-node",
            "InferHub node",
            typeof(LocalMcpEndpoints).Assembly.GetName().Version?.ToString(3) ?? "0",
            "An InferHub node serving its own models and tools. Call list_models for the models, then use the tool for the job: "
            + "chat, embed, generate_image, speak, transcribe, create_video and get_video, search_collection (list_collections "
            + "names them) and rerank for retrieval, run_tool for any other tool this node runs. A tool whose service is not "
            + "set up here answers with the reason.");

        public JsonArray ListTools() => new(Tools.Select(t => (JsonNode)t.Describe()).ToArray());

        public async Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, McpProgress? progress, CancellationToken cancellationToken)
        {
            if (Tools.FirstOrDefault(t => t.Name == name) is not { } tool)
            {
                return null;
            }

            var options = context.RequestServices.GetRequiredService<IOptions<LocalApiOptions>>().Value.Mcp;
            return await tool.InvokeAsync(arguments, (request, ct) => SubRequestAsync(context, request, ct), new McpToolSettings(options.MaxInlineBytes, progress), cancellationToken);
        }

        public string StartSession(string protocolVersion)
        {
            var id = sessions.Start(who, protocolVersion);
            context.Response.Headers[SessionHeader] = id;
            return id;
        }
    }

    /// <summary>
    /// 165 D1 on this host: the route's endpoint, run on a fresh context with this request's services, items, caller address
    /// and cancellation, the middleware skipped (it already ran for <c>/mcp</c>). The hub's copy is
    /// <c>Mcp/McpSubRequests.cs</c>; the plumbing is per host by rule 2.
    /// </summary>
    internal static async Task<McpSubResponse> SubRequestAsync(HttpContext outer, McpSubRequest request, CancellationToken cancellationToken)
    {
        var endpoint = outer.RequestServices.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .FirstOrDefault(e => string.Equals(e.RoutePattern.RawText, request.Pattern, StringComparison.OrdinalIgnoreCase)
                                 && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(request.Method, StringComparer.OrdinalIgnoreCase) ?? true));

        if (endpoint?.RequestDelegate is not { } run)
        {
            return new McpSubResponse(404, "application/json",
                Encoding.UTF8.GetBytes($$"""{"error":"{{request.Method}} {{request.Pattern}} is not served by this node"}"""));
        }

        var context = new DefaultHttpContext { RequestServices = outer.RequestServices, RequestAborted = cancellationToken };
        context.Connection.RemoteIpAddress = outer.Connection.RemoteIpAddress;
        context.Connection.RemotePort = outer.Connection.RemotePort;
        foreach (var (key, value) in outer.Items)
        {
            context.Items[key] = value;
        }

        var path = request.Pattern;
        foreach (var (name, value) in request.RouteValues ?? new Dictionary<string, string>())
        {
            path = path.Replace("{" + name + "}", Uri.EscapeDataString(value), StringComparison.Ordinal);
            context.Request.RouteValues[name] = value;
        }

        context.Request.Method = request.Method;
        context.Request.Scheme = outer.Request.Scheme;
        context.Request.Host = outer.Request.Host;
        context.Request.PathBase = outer.Request.PathBase;
        context.Request.Path = path;

        if (request.Body is { } body)
        {
            context.Request.Body = new MemoryStream(body, writable: false);
            context.Request.ContentLength = body.Length;
            context.Request.ContentType = request.ContentType;
            context.Features.Set<IHttpRequestBodyDetectionFeature>(HasBody.Instance);
        }

        var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        context.SetEndpoint(endpoint);

        await run(context);

        return new McpSubResponse(
            context.Response.StatusCode,
            context.Response.ContentType,
            responseBody.ToArray(),
            context.Response.Headers.RetryAfter.ToString());
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public static readonly HasBody Instance = new();

        public bool CanHaveBody => true;
    }
}
