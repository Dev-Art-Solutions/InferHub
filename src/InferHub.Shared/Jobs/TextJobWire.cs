using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;

namespace InferHub.Shared.Jobs;

/// <summary>A submit the host can run: the kind, the dialect, the model and the Ollama-shaped request (rule 6).</summary>
public sealed record TextJobSubmission(string Kind, string Dialect, string Model, string RawJson);

/// <summary>Why a submit or a read is refused, in the dialect it will be rendered in.</summary>
public sealed record TextJobWireError(int Status, string Message, string Dialect, string? Code = null);

/// <summary>
/// Phase 159: what a caller sees of a job — the submit body, the status, the answer in either dialect, the error shape —
/// written once for both hosts, so a caller who moves from a hub to a solo node cannot tell (37 D6, 46 D6). The routes
/// themselves stay each host's, because they are ASP.NET's (rule 2).
/// </summary>
public static class TextJobWire
{
    // The OpenAI DTOs carry their own property names; this is OpenAiEndpoints' setting, for the same records.
    public static readonly JsonSerializerOptions OpenAiJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads <c>{"kind", "dialect", "request"}</c>. The route's dialect (<c>/v1/jobs</c> = openai) is the default and the
    /// body may name the other. An OpenAI request is translated here, once, at the edge (22 D3).
    /// </summary>
    public static (TextJobSubmission? Submission, TextJobWireError? Error) ParseSubmit(JsonObject? body, string? routeDialect)
    {
        var dialect = routeDialect;

        if ((body?["dialect"] as JsonValue)?.TryGetValue<string>(out var asked) == true)
        {
            dialect = asked.Trim().ToLowerInvariant();

            if (dialect is not (TextJobDialect.Ollama or TextJobDialect.OpenAi))
            {
                return (null, new TextJobWireError(400, $"dialect '{asked}' is not one a job speaks; it is 'ollama' or 'openai'",
                    routeDialect ?? TextJobDialect.Ollama));
            }
        }

        dialect ??= TextJobDialect.Ollama;
        var openAi = dialect == TextJobDialect.OpenAi;

        if (body?["request"] is not JsonObject request)
        {
            return (null, new TextJobWireError(400, openAi
                ? "the body is {\"kind\": \"chat.completions\" | \"completions\", \"request\": { ... }} — request is the body /v1/chat/completions or /v1/completions takes"
                : "the body is {\"kind\": \"chat\" | \"generate\", \"request\": { ... }} — request is the body /api/chat or /api/generate takes", dialect));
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
            return (null, new TextJobWireError(400, openAi
                ? $"kind '{kind}' is not a job; a job is 'chat.completions' or 'completions'"
                : $"kind '{kind}' is not a job; a job is 'chat' or 'generate'", dialect));
        }

        var model = (request["model"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null;

        if (string.IsNullOrWhiteSpace(model))
        {
            return (null, new TextJobWireError(400, "request.model is required", dialect, "model_required"));
        }

        if (openAi)
        {
            try
            {
                var translated = kind == "chat"
                    ? RequestTranslator.ToOllamaChat(request.Deserialize<ChatCompletionRequest>(OpenAiJson)!)
                    : RequestTranslator.ToOllamaGenerate(request.Deserialize<CompletionRequest>(OpenAiJson)!);
                request = JsonNode.Parse(translated) as JsonObject ?? [];
            }
            catch (OpenAiRequestException ex)
            {
                return (null, new TextJobWireError(ex.StatusCode, ex.Message, dialect, ex.Code));
            }
            catch (JsonException ex)
            {
                return (null, new TextJobWireError(400,
                    $"request is not a {(kind == "chat" ? "chat completion" : "completion")} request: {ex.Message}", dialect));
            }
        }

        // A job is always read piece by piece: that is what its progress is counted from.
        request["stream"] = true;
        return (new TextJobSubmission(kind, dialect, model, request.ToJsonString()), null);
    }

    /// <summary>The header a retry is recognized by (v3.119).</summary>
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>
    /// v3.119's rule, for both hosts: one value of 1–128 visible ASCII characters without a comma. What is kept is a hash of
    /// the key and an HMAC (keyed by it) of what makes the request this request — never the key or the body (rule 7).
    /// </summary>
    /// <param name="values">The header's values; none means no key.</param>
    /// <param name="requestIdentity">Everything that makes two submits the same request on this host.</param>
    public static (TextJobIdempotency? Idempotency, TextJobWireError? Error) Idempotency(
        IReadOnlyList<string?> values, object requestIdentity, string dialect)
    {
        if (values.Count == 0)
        {
            return (null, null);
        }

        var key = values.Count == 1 ? values[0] : null;

        if (key is not { Length: > 0 and <= 128 } || key.Any(c => c is < '!' or > '~' or ','))
        {
            return (null, new TextJobWireError(400,
                "Idempotency-Key must be one value of 1–128 visible ASCII characters without a comma", dialect, "invalid_idempotency_key"));
        }

        var secret = System.Text.Encoding.UTF8.GetBytes(key);
        var identity = JsonSerializer.SerializeToUtf8Bytes(requestIdentity);

        return (new TextJobIdempotency(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(secret)),
            Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(secret, identity))), null);
    }

    /// <summary>
    /// The answer in the job's dialect. OpenAI's is the object <c>/v1/chat/completions</c> or <c>/v1/completions</c>
    /// returns, with the job's id in it; while the job runs it has the text so far and no <c>finish_reason</c>.
    /// </summary>
    public static string Answer(TextJob job, bool finished)
    {
        var ollama = job.ResultJson();

        if (job.Dialect != TextJobDialect.OpenAi)
        {
            return ollama;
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

        if (!finished && node?["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject first)
        {
            first["finish_reason"] = null;
        }

        return node?.ToJsonString(OpenAiJson) ?? "{}";
    }

    /// <summary>
    /// The error body: <c>{"error": "…"}</c> for an Ollama job or route, OpenAI's envelope for an OpenAI one, in the
    /// vocabulary <c>OpenAiEndpoints.DispatchError</c> speaks so an SDK retries on the same answers.
    /// </summary>
    public static object ErrorBody(int status, string message, string? dialect, string? code = null)
    {
        if (dialect != TextJobDialect.OpenAi)
        {
            return new { error = message };
        }

        var (type, typedCode) = status switch
        {
            404 => (OpenAiErrorTypes.NotFound, code ?? "model_not_found"),
            429 => (OpenAiErrorTypes.RateLimit, code ?? "rate_limit_exceeded"),
            402 => (OpenAiErrorTypes.RateLimit, code ?? "insufficient_quota"),
            < 500 => (OpenAiErrorTypes.InvalidRequest, code),
            _ => (OpenAiErrorTypes.ApiError, code)
        };

        return OpenAiErrorEnvelope.Create(message, type, typedCode, null);
    }

    /// <summary>A job's status: names, counts and times. Never the request, never the answer.</summary>
    public static object Describe(TextJob job, object? group = null, bool withClient = false) => new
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
        group,
        error = job.ErrorMessage is null || job.Status == TextJobStatus.Succeeded
            ? null
            : new { status = job.ErrorStatus, code = job.ErrorCode, message = job.ErrorMessage, retryAfterSeconds = job.RetryAfterSeconds }
    };
}
