using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Shared.Mcp;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Mcp;

/// <summary>
/// Phase 154: <c>/mcp</c>, the Streamable HTTP transport of the Model Context Protocol. JSON-RPC 2.0 in a POST; every
/// answer is one <c>application/json</c> body (the spec lets a server choose JSON over SSE per request, and no tool here has
/// progress worth streaming — 154 D1). <c>GET</c> is 405: this server never speaks first. <c>DELETE</c> ends a session.
/// </summary>
public static class McpEndpoints
{
    public const string Path = "/mcp";
    public const string SessionHeader = "Mcp-Session-Id";
    public const string ProtocolHeader = "MCP-Protocol-Version";

    /// <summary>Newest first; <c>initialize</c> answers the client's version when it is here, else the newest.</summary>
    public static IReadOnlyList<string> ProtocolVersions => McpProtocol.ProtocolVersions;

    private const int MaxBodyBytes = 4 * 1024 * 1024;

    public static IEndpointRouteBuilder MapMcpEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandlePostAsync).DisableAntiforgery();
        app.MapGet(Path, (HttpContext context) =>
        {
            context.Response.Headers.Allow = "POST, DELETE";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        });
        app.MapDelete(Path, (HttpContext context, McpSessions sessions) =>
        {
            if (Guard(context, out var caller) is { } refused)
            {
                return refused;
            }

            return sessions.End(context.Request.Headers[SessionHeader].ToString(), caller!.Who)
                ? Results.NoContent()
                : Results.NotFound();
        });
        return app;
    }

    private static IResult? Guard(HttpContext context, out McpCaller? caller)
    {
        caller = null;

        // The spec's DNS-rebinding defence: a browser page on another origin may not drive a hub on this machine's network.
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !OriginAllowed(context, origin))
        {
            return Results.Json(new { error = $"origin '{origin}' may not call {Path}; add it to Mcp:AllowedOrigins" }, statusCode: 403);
        }

        caller = McpCaller.Resolve(context, OAuthEndpoints.ResourceUrl(context));
        if (caller is null)
        {
            // Where to sign in, for a client that can (RFC 9728 5.1). Without OAuth the header still says Bearer.
            context.Response.Headers.WWWAuthenticate = OAuthOn(context)
                ? $"Bearer resource_metadata=\"{OAuthEndpoints.ProtectedResourceUrl(context)}\", scope=\"{OAuthStore.Scope}\""
                : "Bearer";
            return Results.Json(new { error = "missing or invalid bearer token" }, statusCode: 401);
        }

        context.Items[BearerApiKeyMiddleware.ClientItemKey] = caller.Client;
        context.Items[AuditMiddleware.WhoItemKey] = caller.Who;
        return null;
    }

    internal static bool OAuthOn(HttpContext context)
        => context.RequestServices.GetRequiredService<IOptionsMonitor<McpOptions>>().CurrentValue.OAuth.Enabled
           && context.RequestServices.GetService<Users.UserDirectory>() is not null;

    private static bool OriginAllowed(HttpContext context, string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (string.Equals(parsed.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var options = context.RequestServices.GetRequiredService<IOptionsMonitor<McpOptions>>().CurrentValue;
        if (Uri.TryCreate(OAuthEndpoints.BaseUrl(context), UriKind.Absolute, out var own)
            && string.Equals(own.GetLeftPart(UriPartial.Authority), parsed.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return options.AllowedOrigins.Any(allowed => string.Equals(allowed.Trim().TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<IResult> HandlePostAsync(HttpContext context, McpSessions sessions, McpCalls calls, McpTools tools)
    {
        if (Guard(context, out var caller) is { } refused)
        {
            return refused;
        }

        var version = context.Request.Headers[ProtocolHeader].ToString();
        if (version.Length > 0 && !ProtocolVersions.Contains(version))
        {
            return Results.Json(new { error = $"unsupported {ProtocolHeader} '{version}'; this server speaks {string.Join(", ", ProtocolVersions)}" }, statusCode: 400);
        }

        // A session id this hub did not issue, issued to someone else, or ended: 404, which tells the client to initialize
        // again (the spec's own signal). No id at all is a stateless client, and every request carries its own key.
        var sessionId = context.Request.Headers[SessionHeader].ToString();
        if (sessionId.Length > 0 && !sessions.Touch(sessionId, caller!.Who))
        {
            return Results.Json(Error(null, -32001, "session not found; initialize again"), statusCode: 404);
        }

        JsonNode? message;
        try
        {
            if (context.Request.ContentLength > MaxBodyBytes)
            {
                return Results.Json(Error(null, -32600, $"request larger than {MaxBodyBytes} bytes"), statusCode: 413);
            }

            message = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException ex)
        {
            return Results.Json(Error(null, -32700, "parse error: " + ex.Message), statusCode: 400);
        }

        // Phase 130: a caller's tools run in its organisation, like its requests on /api and /v1 do.
        if (context.RequestServices.GetService<OrganisationPolicy>() is { Enabled: true } policy)
        {
            OrganisationScope.Begin(policy, policy.OrganisationOf(caller!.Client.Organisation));
        }

        var host = new Host(context, caller!, sessions, tools);
        var seconds = context.RequestServices.GetRequiredService<IOptionsMonitor<McpOptions>>().CurrentValue.ProgressSeconds;
        var exchange = new McpExchange(caller!.Who, calls, Heartbeat: TimeSpan.FromSeconds(Math.Max(0, seconds)));

        // 166 D1: a call that asks for progress is answered as a stream, the notifications first and the result last.
        // Everything else is one JSON body, as it always was (154 D1).
        if (McpProtocol.ProgressTokenOf(message) is not null && AcceptsEventStream(context.Request))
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
        return answer is null ? Results.Accepted() : Json(answer);
    }

    internal static bool AcceptsEventStream(HttpRequest request)
        => request.Headers.Accept.Any(value => value is not null && value.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

    /// <summary>This hub's side of the protocol for one HTTP request (165 D2).</summary>
    private sealed class Host(HttpContext context, McpCaller caller, McpSessions sessions, McpTools tools) : IMcpHost
    {
        public McpServerInfo Info { get; } = new(
            "inferhub",
            "InferHub",
            typeof(McpEndpoints).Assembly.GetName().Version?.ToString(3) ?? "0",
            "InferHub is a self-hosted inference mesh. Call list_models to see every model you may use "
            + "(local nodes, node groups, and cloud providers the operator connected) and what each can do, then use the tool "
            + "for the job: chat, embed, generate_image, speak, transcribe, create_video and get_video, search_collection "
            + "(list_collections names them) and rerank for retrieval, run_tool for any other tool a node runs. "
            + "fleet_status (operators) shows the nodes.");

        public JsonArray ListTools() => tools.List(caller);

        public Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, McpProgress? progress, CancellationToken cancellationToken)
            => tools.CallAsync(context, caller, name, arguments, progress, cancellationToken);

        public string StartSession(string protocolVersion)
        {
            var id = sessions.Start(caller.Who, protocolVersion);
            context.Response.Headers[SessionHeader] = id;
            return id;
        }
    }

    internal static string? Str(JsonNode? node) => McpJson.Str(node);

    private static JsonObject Error(JsonNode? id, int code, string message) => McpProtocol.Error(id, code, message);

    private static IResult Json(JsonNode node) => Results.Text(node.ToJsonString(), "application/json");
}
