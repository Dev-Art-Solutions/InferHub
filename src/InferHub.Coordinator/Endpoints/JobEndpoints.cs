using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Phase 150: <c>/api/jobs</c> — a chat or a generate submitted as a job. Client-scoped like every route under the
/// bearer guard: a job is found only by the client that submitted it, and somebody else's id is the same 404 as one
/// that never existed (25 D4). <c>/api/admin/jobs</c> lists every job for an operator, without a request or an answer.
/// Phase 157: a job may be submitted and answered in OpenAI's shape — <c>"dialect": "openai"</c> here, or the same
/// routes under <c>/v1/jobs</c>, where it is the default. The node sees Ollama's either way (rule 6).
/// </summary>
public static class JobEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // The OpenAI DTOs carry their own property names; this is OpenAiEndpoints' setting, for the same records.
    private static readonly JsonSerializerOptions OpenAiJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        Map(app, "/api/jobs", dialect: null);

        // 157: the same jobs under the bearer guard's other prefix (21 D2), submitted and answered in OpenAI's shape.
        Map(app, "/v1/jobs", TextJobDialect.OpenAi);

        app.MapGet("/api/admin/jobs", (TextJobRegistry jobs) =>
        {
            var (queued, running, finished) = jobs.Counts();

            return Results.Json(new
            {
                enabled = jobs.Enabled,
                queued,
                running,
                finished,
                retentionSeconds = jobs.Options.RetentionSeconds,
                persistence = jobs.Persistence,
                jobs = jobs.All().Select(j => Describe(j, jobs, withClient: true)).ToArray()
            }, JsonOptions);
        });

        return app;
    }

    private static void Map(IEndpointRouteBuilder app, string prefix, string? dialect)
    {
        app.MapPost(prefix, (HttpContext http, TextJobRegistry jobs, CancellationToken cancellationToken) =>
            SubmitAsync(http, jobs, dialect, cancellationToken));
        app.MapGet(prefix, (HttpContext http, TextJobRegistry jobs) => Off(jobs, dialect) ?? Results.Json(
            new { jobs = jobs.ForClient(ClientOf(http)).Select(j => Describe(j, jobs)).ToArray() }, JsonOptions));
        app.MapGet(prefix + "/{id:guid}", (Guid id, HttpContext http, TextJobRegistry jobs) =>
            Off(jobs, dialect) ?? (jobs.Find(id, ClientOf(http)) is { } job ? Results.Json(Describe(job, jobs), JsonOptions) : NotFound(id, dialect)));
        app.MapGet(prefix + "/{id:guid}/result", (Guid id, HttpContext http, TextJobRegistry jobs) => Result(id, http, jobs, dialect));
        app.MapGet(prefix + "/{id:guid}/events", (Guid id, HttpContext http, TextJobRegistry jobs, CancellationToken cancellationToken) =>
            EventsAsync(id, http, jobs, dialect, cancellationToken));
        app.MapDelete(prefix + "/{id:guid}", (Guid id, HttpContext http, TextJobRegistry jobs) => Delete(id, http, jobs, dialect));
    }

    private static string ClientOf(HttpContext http) => BearerApiKeyMiddleware.ClientOf(http).Id;

    private static IResult? Off(TextJobRegistry jobs, string? dialect) => jobs.Enabled
        ? null
        : Error(StatusCodes.Status404NotFound, $"jobs are off on this hub ({JobsOptions.SectionName}:{nameof(JobsOptions.Enabled)})", dialect);

    private static IResult NotFound(Guid id, string? dialect) =>
        Error(StatusCodes.Status404NotFound, $"job '{id}' not found", dialect, code: "job_not_found");

    /// <summary>The route's error shape: <c>{"error": "…"}</c> on <c>/api</c>, OpenAI's envelope on <c>/v1</c> and for an OpenAI job.</summary>
    private static IResult Error(int status, string message, string? dialect = null, string? code = null)
    {
        if (dialect != TextJobDialect.OpenAi)
        {
            return Results.Json(new { error = message }, JsonOptions, statusCode: status);
        }

        // The vocabulary OpenAiEndpoints.DispatchError speaks, so an SDK retries on the same answers.
        var (type, typedCode) = status switch
        {
            StatusCodes.Status404NotFound => (OpenAiErrorTypes.NotFound, code ?? "model_not_found"),
            StatusCodes.Status429TooManyRequests => (OpenAiErrorTypes.RateLimit, code ?? "rate_limit_exceeded"),
            StatusCodes.Status402PaymentRequired => (OpenAiErrorTypes.RateLimit, code ?? "insufficient_quota"),
            < 500 => (OpenAiErrorTypes.InvalidRequest, code),
            _ => (OpenAiErrorTypes.ApiError, code)
        };

        return Results.Json(OpenAiErrorEnvelope.Create(message, type, typedCode, null), OpenAiJson, statusCode: status);
    }

    private static async Task<IResult> SubmitAsync(HttpContext http, TextJobRegistry jobs, string? routeDialect, CancellationToken cancellationToken)
    {
        if (Off(jobs, routeDialect) is { } off)
        {
            return off;
        }

        // Retrieval is applied by the blocking routes while the caller waits; a job that quietly answered without
        // the context its submitter asked for would be 37 D8's failure, so it is refused instead.
        if (http.Request.Headers.ContainsKey(InferenceEndpoints.RetrieveHeader))
        {
            return Error(StatusCodes.Status400BadRequest,
                $"{InferenceEndpoints.RetrieveHeader} is not applied to a job; send the request to /api/chat or /api/generate", routeDialect);
        }

        JsonObject? body;

        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: cancellationToken) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        var dialect = routeDialect;

        if ((body?["dialect"] as JsonValue)?.TryGetValue<string>(out var asked) == true)
        {
            dialect = asked.Trim().ToLowerInvariant();

            if (dialect is not (TextJobDialect.Ollama or TextJobDialect.OpenAi))
            {
                return Error(StatusCodes.Status400BadRequest, $"dialect '{asked}' is not one a job speaks; it is 'ollama' or 'openai'", routeDialect);
            }
        }

        dialect ??= TextJobDialect.Ollama;
        var openAi = dialect == TextJobDialect.OpenAi;

        if (body?["request"] is not JsonObject request)
        {
            return Error(StatusCodes.Status400BadRequest, openAi
                ? "the body is {\"kind\": \"chat.completions\" | \"completions\", \"request\": { ... }} — request is the body /v1/chat/completions or /v1/completions takes"
                : "the body is {\"kind\": \"chat\" | \"generate\", \"request\": { ... }} — request is the body /api/chat or /api/generate takes", dialect);
        }

        var kind = (body["kind"] as JsonValue)?.TryGetValue<string>(out var named) == true
            ? named.Trim().ToLowerInvariant() switch
            {
                "chat.completions" or "chat.completion" => "chat",
                "completions" or "completion" => "generate",
                var other => other
            }
            : request["messages"] is not null ? "chat" : "generate";

        if (kind is not ("chat" or "generate"))
        {
            return Error(StatusCodes.Status400BadRequest, openAi
                ? $"kind '{kind}' is not a job; a job is 'chat.completions' or 'completions'"
                : $"kind '{kind}' is not a job; a job is 'chat' or 'generate'", dialect);
        }

        var model = (request["model"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null;

        if (string.IsNullOrWhiteSpace(model))
        {
            return Error(StatusCodes.Status400BadRequest, "request.model is required", dialect, code: "model_required");
        }

        string? idempotencyKey = null;
        string? submittedBody = null;

        if (http.Request.Headers.TryGetValue("Idempotency-Key", out var keys))
        {
            idempotencyKey = keys.Count == 1 ? keys[0] : null;

            if (idempotencyKey is not { Length: > 0 and <= 128 } ||
                idempotencyKey.Any(c => c is < '!' or > '~' or ','))
            {
                return Error(StatusCodes.Status400BadRequest, "Idempotency-Key must be one value of 1–128 visible ASCII characters without a comma",
                    dialect, code: "invalid_idempotency_key");
            }

            submittedBody = body.ToJsonString();
        }

        if (openAi)
        {
            // The translation /v1/chat/completions and /v1/completions make, once, at the edge (rule 6, 22 D3).
            try
            {
                var translated = kind == "chat"
                    ? RequestTranslator.ToOllamaChat(request.Deserialize<ChatCompletionRequest>(OpenAiJson)!)
                    : RequestTranslator.ToOllamaGenerate(request.Deserialize<CompletionRequest>(OpenAiJson)!);
                request = JsonNode.Parse(translated) as JsonObject ?? [];
            }
            catch (OpenAiRequestException ex)
            {
                return Error(ex.StatusCode, ex.Message, dialect, ex.Code);
            }
            catch (JsonException ex)
            {
                return Error(StatusCodes.Status400BadRequest,
                    $"request is not a {(kind == "chat" ? "chat completion" : "completion")} request: {ex.Message}", dialect);
            }
        }

        // A job is always read piece by piece: that is what its progress is counted from.
        request["stream"] = true;
        var rawJson = request.ToJsonString();

        string? conversation = null;

        if (kind == "chat")
        {
            try
            {
                conversation = InferenceEndpoints.ResolveConversationKey(
                    http.Request, JsonSerializer.Deserialize<ChatRequest>(rawJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
            }
            catch (JsonException ex)
            {
                return Error(StatusCodes.Status400BadRequest, $"request is not a chat request: {ex.Message}", dialect);
            }
        }

        // The submit's line on the audit trail names the model; the node is not on it (125 D2 — it is chosen later).
        AuditScope.Asked(model, CapabilityKinds.ForJobKind(kind));

        var context = InferenceCore.ClientContext.From(http);
        var steer = ProviderSteer.From(http.Request);
        TextJobIdempotency? idempotency = null;

        if (idempotencyKey is not null)
        {
            var secret = Encoding.UTF8.GetBytes(idempotencyKey);
            var requestIdentity = JsonSerializer.SerializeToUtf8Bytes(new
            {
                RouteDialect = routeDialect,
                Body = submittedBody,
                Conversation = conversation,
                steer.ProviderId,
                steer.NodeOnly,
                Priority = http.Request.Headers[PriorityGate.Header].ToString(),
                context.CommunityAccepted
            });
            idempotency = new TextJobIdempotency(
                Convert.ToHexString(SHA256.HashData(secret)),
                Convert.ToHexString(HMACSHA256.HashData(secret, requestIdentity)));
        }

        var (job, refusal) = jobs.Submit(
            context, kind, rawJson, model, conversation, steer, dialect, idempotency);

        if (refusal is not null)
        {
            if (refusal.RetryAfterSeconds is { } retry)
            {
                http.Response.Headers.RetryAfter = retry.ToString();
            }

            return Error(refusal.Status, refusal.Message, dialect, refusal.Code);
        }

        http.Response.Headers.Location = $"{(routeDialect == TextJobDialect.OpenAi ? "/v1/jobs" : "/api/jobs")}/{job!.Id}";
        return Results.Json(Describe(job, jobs), JsonOptions, statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult Result(Guid id, HttpContext http, TextJobRegistry jobs, string? routeDialect)
    {
        if (Off(jobs, routeDialect) is { } off)
        {
            return off;
        }

        if (jobs.Find(id, ClientOf(http)) is not { } job)
        {
            return NotFound(id, routeDialect);
        }

        // A job answers in the shape it was submitted in, whichever prefix asks.
        var dialect = job.Dialect;

        switch (job.Status)
        {
            case TextJobStatus.Succeeded:
                http.Response.Headers[InferenceCore.ServedByHeader] = job.ServedBy ?? InferenceCore.ServedByNode;
                return Answer(job, StatusCodes.Status200OK);

            case TextJobStatus.Failed:
                if (job.RetryAfterSeconds is { } retry)
                {
                    http.Response.Headers.RetryAfter = retry.ToString();
                }

                return Error(job.ErrorStatus ?? StatusCodes.Status502BadGateway, job.ErrorMessage ?? "the job failed", dialect, job.ErrorCode);

            case TextJobStatus.Cancelled:
                return Error(StatusCodes.Status409Conflict, "the job was cancelled", dialect, "cancelled");

            default:
                // What has arrived so far, done: false — so a caller who reconnects reads the answer up to now.
                return Answer(job, StatusCodes.Status202Accepted);
        }
    }

    /// <summary>
    /// The answer in the job's dialect. OpenAI's is the object <c>/v1/chat/completions</c> or <c>/v1/completions</c>
    /// returns, with the job's id in it; while the job runs it has the text so far and no <c>finish_reason</c>.
    /// </summary>
    private static IResult Answer(TextJob job, int status)
    {
        var ollama = job.ResultJson();

        if (job.Dialect != TextJobDialect.OpenAi)
        {
            return Results.Text(ollama, "application/json", statusCode: status);
        }

        var created = job.CreatedAt.ToUnixTimeSeconds();
        var node = job.Kind == "chat"
            ? JsonSerializer.SerializeToNode(
                ResponseTranslator.ToChatCompletion(
                    ResponseTranslator.ParseChat(ollama) ?? new ChatResponse(), "chatcmpl-" + job.Id.ToString("N"), created, job.Model),
                OpenAiJson)
            : JsonSerializer.SerializeToNode(
                ResponseTranslator.ToCompletion(
                    ResponseTranslator.ParseGenerate(ollama) ?? new GenerateResponse(), "cmpl-" + job.Id.ToString("N"), created, job.Model),
                OpenAiJson);

        if (status != StatusCodes.Status200OK && node?["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject first)
        {
            first["finish_reason"] = null;
        }

        return Results.Text(node?.ToJsonString(OpenAiJson) ?? "{}", "application/json", statusCode: status);
    }

    private static IResult Delete(Guid id, HttpContext http, TextJobRegistry jobs, string? dialect)
    {
        if (Off(jobs, dialect) is { } off)
        {
            return off;
        }

        if (jobs.Find(id, ClientOf(http)) is not { } job)
        {
            return NotFound(id, dialect);
        }

        if (job.IsTerminal)
        {
            // Finished: the caller is done with it, and the answer goes now rather than at the retention window — from
            // the disk too, under Jobs:Persistence=file (157).
            jobs.Remove(job);
            return Results.NoContent();
        }

        jobs.Cancel(job);
        return Results.Json(Describe(job, jobs), JsonOptions, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>Server-sent events: the job's status each time it changes (twice a second at most), ending with the terminal one.</summary>
    private static async Task EventsAsync(Guid id, HttpContext http, TextJobRegistry jobs, string? dialect, CancellationToken cancellationToken)
    {
        if (Off(jobs, dialect) is { } off)
        {
            await off.ExecuteAsync(http);
            return;
        }

        if (jobs.Find(id, ClientOf(http)) is not { } job)
        {
            await NotFound(id, dialect).ExecuteAsync(http);
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        var seen = -1;

        try
        {
            while (true)
            {
                var changed = job.Changed;

                if (job.Version != seen)
                {
                    seen = job.Version;
                    var terminal = job.IsTerminal;
                    await http.Response.WriteAsync(
                        $"event: status\ndata: {JsonSerializer.Serialize(Describe(job, jobs), JsonOptions)}\n\n", cancellationToken);
                    await http.Response.Body.FlushAsync(cancellationToken);

                    if (terminal)
                    {
                        return;
                    }

                    await Task.Delay(500, cancellationToken);
                    continue;
                }

                if (await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken)) != changed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await http.Response.WriteAsync(": waiting\n\n", cancellationToken);
                    await http.Response.Body.FlushAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>A job's status: names, counts and times. Never the request, never the answer.</summary>
    internal static object Describe(TextJob job, TextJobRegistry jobs, bool withClient = false) => new
    {
        id = job.Id,
        client = withClient ? job.ClientId : null,
        kind = job.Kind,
        dialect = job.Dialect,
        model = job.Model,
        status = job.Status,
        stage = job.Stage,
        detail = job.Detail,
        createdAt = job.CreatedAt,
        startedAt = job.StartedAt,
        updatedAt = job.UpdatedAt,
        completedAt = job.CompletedAt,
        node = job.NodeId is null ? null : new { id = job.NodeId, name = job.NodeName, reportedAt = job.NodeReportedAt, pieces = job.NodePieces },
        servedBy = job.ServedBy,
        attempts = job.Attempts,
        pieces = job.Pieces,
        tokens = job.Tokens,
        tokensPerSecond = job.TokensPerSecond,
        group = jobs.GroupOf(job),
        error = job.ErrorMessage is null || job.Status == TextJobStatus.Succeeded
            ? null
            : new { status = job.ErrorStatus, code = job.ErrorCode, message = job.ErrorMessage, retryAfterSeconds = job.RetryAfterSeconds }
    };
}
