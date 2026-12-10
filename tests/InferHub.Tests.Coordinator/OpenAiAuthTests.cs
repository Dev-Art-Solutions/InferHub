using System.Net;
using InferHub.Coordinator.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// D2 regression cover. The bearer guard used to early-exit on anything that wasn't
/// <c>/api</c>; mapping <c>/v1</c> without widening it would have shipped an
/// unauthenticated inference API. If any of these go red, that is what happened.
/// </summary>
public class OpenAiAuthTests
{
    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/completions")]
    [InlineData("/v1/embeddings")]
    [InlineData("/v1/models")]
    // Phase 42. These two accept a 25 MB upload and spend GPU time on it, so they are the worst
    // possible route to add under a prefix nobody guards.
    [InlineData("/v1/audio/transcriptions")]
    [InlineData("/v1/audio/speech")]
    // Phase 57. Checked rather than assumed (21 D2): these spend minutes of GPU per call, and the
    // whole of D1 is that they were added under a prefix somebody else already guards — which is a
    // claim, not a guarantee, until a test makes the request.
    [InlineData("/v1/videos")]
    [InlineData("/v1/videos/video_abc")]
    [InlineData("/v1/videos/video_abc/content")]
    // Phase 161: a file of prompts and the answers to them, under the same prefix — checked, not assumed.
    [InlineData("/v1/files")]
    [InlineData("/v1/files/file-abc/content")]
    [InlineData("/v1/batches")]
    [InlineData("/v1/batches/batch_abc/cancel")]
    // Phase 168: a third dialect under the prefix the first one guarded — checked, not assumed.
    [InlineData("/v1/messages")]
    [InlineData("/v1/messages/count_tokens")]
    // Phase 169: OpenAI's newer surface, and the routes that only refuse — a refusal behind the key, like the rest.
    [InlineData("/v1/responses")]
    [InlineData("/v1/responses/input_tokens")]
    [InlineData("/v1/responses/resp_abc")]
    // Phase 170: Google's routes under v1, and its own prefix — a sibling of /v1 that StartsWithSegments("/v1") does not match.
    [InlineData("/v1/models/llama3:generateContent")]
    [InlineData("/v1beta/models/llama3:generateContent")]
    [InlineData("/v1beta/models/llama3:streamGenerateContent")]
    [InlineData("/v1beta/models")]
    public async Task OpenAiRoutesRejectMissingToken(string path)
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(path, remoteIp: IPAddress.Parse("8.8.8.8"));

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("Bearer", context.Response.Headers.WWWAuthenticate);
    }

    [Fact]
    public async Task OpenAiRoutesRejectInvalidToken()
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(
            "/v1/chat/completions",
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer wrong");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task OpenAiRoutesAcceptValidClientKey()
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(
            "/v1/chat/completions",
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer secret");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task OpenAiRoutesDoNotAcceptAdminKey()
    {
        // The three token scopes stay separate: an admin key is not an inference key.
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["client-key"],
            adminKeys: ["admin-key"]);
        var context = NewContext(
            "/v1/chat/completions",
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer admin-key");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    /// <summary>
    /// Phase 60. <c>/api/status</c> is the fleet view the console polls, and it accepted the client
    /// scope alone — so an operator holding only an admin key got a 401 from the page built around
    /// that key, on every containerised hub (the loopback exemption never applies behind a bridge).
    /// Found by pulling the published image, not by any suite.
    /// </summary>
    [Fact]
    public async Task StatusAcceptsAnAdminKeyAsWellAsAClientKey()
    {
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["client-key"],
            adminKeys: ["admin-key"],
            requireAuthForLoopback: true);
        var context = NewContext(
            "/api/status",
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer admin-key");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    /// <summary>
    /// The widening above is one read-only path and must stay one. An admin key is still not an
    /// inference key — the three scopes in the root <c>CLAUDE.md</c>'s table stay separate, and this
    /// is what stops "the console needed it" from becoming a general grant.
    /// </summary>
    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/api/chat")]
    [InlineData("/api/generate")]
    [InlineData("/api/tags")]
    public async Task AnAdminKeyStillCannotRunInference(string path)
    {
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["client-key"],
            adminKeys: ["admin-key"],
            requireAuthForLoopback: true);
        var context = NewContext(
            path,
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer admin-key");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task StatusStillRejectsATokenThatIsNeitherScope()
    {
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["client-key"],
            adminKeys: ["admin-key"],
            requireAuthForLoopback: true);
        var context = NewContext(
            "/api/status",
            remoteIp: IPAddress.Parse("8.8.8.8"),
            authorization: "Bearer neither");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task OpenAiRoutesRequireKeyOnLoopbackWhenRequireAuthForLoopbackIsTrue()
    {
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["secret"],
            requireAuthForLoopback: true);
        var context = NewContext("/v1/chat/completions", remoteIp: IPAddress.Loopback);

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task OpenAiRoutesExemptLoopbackWhenRequireAuthForLoopbackIsFalse()
    {
        // Same exemption the Ollama surface has had since phase 1 — bare-metal curl works.
        var middleware = NewBearerMiddleware(
            out var nextCalled,
            apiKeys: ["secret"],
            requireAuthForLoopback: false);
        var context = NewContext("/v1/chat/completions", remoteIp: IPAddress.Loopback);

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task HealthStaysOpen()
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext("/health", remoteIp: IPAddress.Parse("8.8.8.8"));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task UnauthorizedOpenAiResponseUsesTheOpenAiErrorEnvelope()
    {
        // An OpenAI SDK reads error.error.message; the Ollama envelope would surface to the
        // caller as an unhelpful "unknown error".
        var middleware = NewBearerMiddleware(out _, apiKeys: ["secret"]);
        var context = NewContext("/v1/chat/completions", remoteIp: IPAddress.Parse("8.8.8.8"));
        var body = new MemoryStream();
        context.Response.Body = body;

        await middleware.InvokeAsync(context);

        var json = System.Text.Encoding.UTF8.GetString(body.ToArray());
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var error = document.RootElement.GetProperty("error");

        Assert.Equal("missing bearer token", error.GetProperty("message").GetString());
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.Equal("invalid_api_key", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task OllamaSurfaceKeepsItsOwnErrorEnvelope()
    {
        var middleware = NewBearerMiddleware(out _, apiKeys: ["secret"]);
        var context = NewContext("/api/chat", remoteIp: IPAddress.Parse("8.8.8.8"));
        var body = new MemoryStream();
        context.Response.Body = body;

        await middleware.InvokeAsync(context);

        var json = System.Text.Encoding.UTF8.GetString(body.ToArray());
        using var document = System.Text.Json.JsonDocument.Parse(json);

        Assert.Equal("missing bearer token", document.RootElement.GetProperty("error").GetString());
    }

    /// <summary>
    /// Phase 168. An Anthropic client puts its key in <c>x-api-key</c>. It is the same key read from a second
    /// header, so it opens exactly what the Bearer token opened — on every guarded route, not only its own.
    /// </summary>
    [Theory]
    [InlineData("/v1/messages")]
    [InlineData("/v1/models")]
    [InlineData("/api/chat")]
    public async Task AKeyInAnthropicsHeaderOpensWhatTheBearerTokenOpens(string path)
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(path, remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-api-key"] = "secret";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
    }

    [Fact]
    public async Task AWrongKeyInAnthropicsHeaderIsRefusedInAnthropicsEnvelope()
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext("/v1/messages", remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-api-key"] = "wrong";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);

        // The SDK reads error.type to pick the exception it raises; an OpenAI envelope here is an unreadable 401.
        var error = System.Text.Json.JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray()).RootElement;
        Assert.Equal("error", error.GetProperty("type").GetString());
        Assert.Equal("authentication_error", error.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task AnAdminKeyInAnthropicsHeaderStillCannotRunInference()
    {
        // 60's line, held for the new header: the admin scope reads the fleet and spends no GPU time.
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"], adminKeys: ["admin"]);
        var context = NewContext("/v1/messages", remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-api-key"] = "admin";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    /// <summary>
    /// Phase 170. A Google client puts its key in <c>x-goog-api-key</c>: the same key from a third header, opening exactly
    /// what the Bearer token opened.
    /// </summary>
    [Theory]
    [InlineData("/v1beta/models/llama3:generateContent")]
    [InlineData("/v1/models/llama3:generateContent")]
    [InlineData("/api/chat")]
    public async Task AKeyInGooglesHeaderOpensWhatTheBearerTokenOpens(string path)
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(path, remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-goog-api-key"] = "secret";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
    }

    [Theory]
    [InlineData("/v1beta/models/llama3:generateContent")]
    [InlineData("/v1/models/llama3:generateContent")]
    public async Task AWrongKeyInGooglesHeaderIsRefusedInGooglesEnvelope(string path)
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext(path, remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-goog-api-key"] = "wrong";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);

        // google-genai raises on error.code and reads error.status; an OpenAI envelope here is an unreadable 401.
        var error = System.Text.Json.JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray()).RootElement.GetProperty("error");
        Assert.Equal(401, error.GetProperty("code").GetInt32());
        Assert.Equal("UNAUTHENTICATED", error.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AKeyInTheUrlIsNotReadAndTheRefusalSaysWhereItGoes()
    {
        // 170 D2: a key in a query string is a key in every proxy's access log.
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"]);
        var context = NewContext("/v1beta/models/llama3:generateContent", remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.QueryString = new QueryString("?key=secret");
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Contains("x-goog-api-key", System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task AnAdminKeyInGooglesHeaderStillCannotRunInference()
    {
        var middleware = NewBearerMiddleware(out var nextCalled, apiKeys: ["secret"], adminKeys: ["admin"]);
        var context = NewContext("/v1beta/models/llama3:generateContent", remoteIp: IPAddress.Parse("8.8.8.8"));
        context.Request.Headers["x-goog-api-key"] = "admin";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    private static BearerApiKeyMiddleware NewBearerMiddleware(
        out Func<bool> nextCalled,
        IReadOnlyList<string>? apiKeys = null,
        IReadOnlyList<string>? adminKeys = null,
        bool requireAuthForLoopback = false)
    {
        var called = false;
        nextCalled = () => called;

        RequestDelegate next = _ =>
        {
            called = true;
            return Task.CompletedTask;
        };

        var options = new StaticOptionsMonitor(new ApiKeyOptions
        {
            ApiKeys = (apiKeys ?? Array.Empty<string>()).ToList(),
            AdminApiKeys = (adminKeys ?? Array.Empty<string>()).ToList(),
            RequireAuthForLoopback = requireAuthForLoopback
        });

        return new BearerApiKeyMiddleware(next, options, new ClientRegistry(options), NullLogger<BearerApiKeyMiddleware>.Instance);
    }

    private static HttpContext NewContext(string path, IPAddress remoteIp, string? authorization = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = remoteIp;

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        return context;
    }

    private sealed class StaticOptionsMonitor(ApiKeyOptions value) : IOptionsMonitor<ApiKeyOptions>
    {
        public ApiKeyOptions CurrentValue { get; } = value;

        public ApiKeyOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ApiKeyOptions, string?> listener) => null;
    }
}
