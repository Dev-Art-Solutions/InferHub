using System.Text;
using InferHub.Shared.Mcp;
using Microsoft.AspNetCore.Http.Features;

namespace InferHub.Coordinator.Mcp;

/// <summary>
/// Phase 165 D1: a tool's request run on the route that already serves it, in process. The route's endpoint is found by its
/// pattern and method and its <see cref="RequestDelegate"/> runs on a fresh context carrying the <c>/mcp</c> request's
/// services, items (the resolved client, the audit <c>who</c>), caller address and cancellation. The middleware is not run
/// again — <c>/mcp</c> resolved the caller once and the tool's permission is the route's (154 D2) — while the endpoint's own
/// filters (the collection scope, the dispatch deadlines) are part of the delegate and do run.
/// </summary>
/// <remarks>The node's copy is <c>LocalApi/LocalMcpEndpoints.cs</c>: ASP.NET plumbing is per host (rule 2, 37 D6).</remarks>
internal static class McpSubRequests
{
    public static McpSend For(HttpContext outer) => (request, cancellationToken) => RunAsync(outer, request, cancellationToken);

    public static async Task<McpSubResponse> RunAsync(HttpContext outer, McpSubRequest request, CancellationToken cancellationToken)
    {
        var endpoint = outer.RequestServices.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .FirstOrDefault(e => string.Equals(e.RoutePattern.RawText, request.Pattern, StringComparison.OrdinalIgnoreCase)
                                 && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(request.Method, StringComparer.OrdinalIgnoreCase) ?? true));

        if (endpoint?.RequestDelegate is not { } run)
        {
            return new McpSubResponse(404, "application/json",
                Encoding.UTF8.GetBytes($$"""{"error":"{{request.Method}} {{request.Pattern}} is not served by this coordinator"}"""));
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

    /// <summary>Minimal APIs bind a body only where the server says the request can have one.</summary>
    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public static readonly HasBody Instance = new();

        public bool CanHaveBody => true;
    }
}
