using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Jobs;
using InferHub.Shared.Ollama;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Phase 150: <c>/api/jobs</c> — a chat or a generate submitted as a job. Client-scoped like every route under the
/// bearer guard: a job is found only by the client that submitted it, and somebody else's id is the same 404 as one
/// that never existed (25 D4). <c>/api/admin/jobs</c> lists every job for an operator, without a request or an answer.
/// Phase 157: a job may be submitted and answered in OpenAI's shape — <c>"dialect": "openai"</c> here, or the same
/// routes under <c>/v1/jobs</c>, where it is the default. The node sees Ollama's either way (rule 6). Since 159 the body,
/// the status, the answer and the error shape are <see cref="TextJobWire"/>'s, which a solo node serves too.
/// </summary>
public static class JobEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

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
            Off(jobs, dialect) ?? Get(id, http, jobs, dialect) switch
            {
                ({ } job, _) => Results.Json(Describe(job, jobs), JsonOptions),
                (_, var missing) => missing!
            });
        app.MapGet(prefix + "/{id:guid}/result", (Guid id, HttpContext http, TextJobRegistry jobs) => Result(id, http, jobs, dialect));
        app.MapGet(prefix + "/{id:guid}/events", (Guid id, HttpContext http, TextJobRegistry jobs, CancellationToken cancellationToken) =>
            EventsAsync(id, http, jobs, dialect, cancellationToken));
        app.MapDelete(prefix + "/{id:guid}", (Guid id, HttpContext http, TextJobRegistry jobs) => Delete(id, http, jobs, dialect));
    }

    private static string ClientOf(HttpContext http) => BearerApiKeyMiddleware.ClientOf(http).Id;

    private static IResult? Off(TextJobRegistry jobs, string? dialect) => jobs.Enabled
        ? null
        : Error(StatusCodes.Status404NotFound, $"jobs are off on this hub ({JobsOptions.SectionName}:{nameof(JobsOptions.Enabled)})", dialect);

    /// <summary>
    /// The caller's job, or what to answer instead: the 404 of an id that never existed, or (160 D3) a 503 when it runs on a
    /// cluster member that is alive and did not answer just now — a 404 there would tell the caller to give the job up.
    /// </summary>
    private static (TextJob? Job, IResult? Missing) Get(Guid id, HttpContext http, TextJobRegistry jobs, string? dialect)
    {
        var (job, runningOn) = jobs.Lookup(id, ClientOf(http));

        if (job is not null)
        {
            return (job, null);
        }

        if (runningOn is null)
        {
            return (null, NotFound(id, dialect));
        }

        http.Response.Headers.RetryAfter = "5";
        return (null, Error(StatusCodes.Status503ServiceUnavailable,
            $"job '{id}' runs on coordinator '{runningOn}', which did not answer just now; ask again", dialect, "job_elsewhere"));
    }

    private static IResult NotFound(Guid id, string? dialect) =>
        Error(StatusCodes.Status404NotFound, $"job '{id}' not found", dialect, code: "job_not_found");

    private static IResult Error(int status, string message, string? dialect = null, string? code = null) =>
        Results.Json(TextJobWire.ErrorBody(status, message, dialect, code),
            dialect == TextJobDialect.OpenAi ? TextJobWire.OpenAiJson : JsonOptions, statusCode: status);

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

        // What a retry must repeat to be the same request (v3.119), read before ParseSubmit touches the body.
        var submittedBody = body?.ToJsonString();
        var (submission, refused) = TextJobWire.ParseSubmit(body, routeDialect);

        if (refused is not null)
        {
            return Error(refused.Status, refused.Message, refused.Dialect, refused.Code);
        }

        var (kind, dialect, model, rawJson) = submission!;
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

        // v3.119: the same key and the same request on this client is the same job; everything that changes where or how
        // it runs is part of "the same request".
        var (idempotency, invalid) = TextJobWire.Idempotency(
            http.Request.Headers[TextJobWire.IdempotencyHeader].ToArray(),
            new
            {
                RouteDialect = routeDialect,
                Body = submittedBody,
                Conversation = conversation,
                steer.ProviderId,
                steer.NodeOnly,
                Priority = http.Request.Headers[PriorityGate.Header].ToString(),
                context.CommunityAccepted
            },
            dialect);

        if (invalid is not null)
        {
            return Error(invalid.Status, invalid.Message, invalid.Dialect, invalid.Code);
        }

        var (job, refusal) = jobs.Submit(context, kind, rawJson, model, conversation, steer, dialect, idempotency);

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

        var (job, missing) = Get(id, http, jobs, routeDialect);

        if (job is null)
        {
            return missing!;
        }

        // A job answers in the shape it was submitted in, whichever prefix asks.
        var dialect = job.Dialect;

        switch (job.Status)
        {
            case TextJobStatus.Succeeded:
                http.Response.Headers[InferenceCore.ServedByHeader] = job.ServedBy ?? InferenceCore.ServedByNode;
                return Results.Text(TextJobWire.Answer(job, finished: true), "application/json");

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
                return Results.Text(TextJobWire.Answer(job, finished: false), "application/json", statusCode: StatusCodes.Status202Accepted);
        }
    }

    private static IResult Delete(Guid id, HttpContext http, TextJobRegistry jobs, string? dialect)
    {
        if (Off(jobs, dialect) is { } off)
        {
            return off;
        }

        var (job, missing) = Get(id, http, jobs, dialect);

        if (job is null)
        {
            return missing!;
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

        var (job, missing) = Get(id, http, jobs, dialect);

        if (job is null)
        {
            await missing!.ExecuteAsync(http);
            return;
        }

        await TextJobEvents.WriteAsync(http, job, () => Describe(job, jobs), JsonOptions, cancellationToken);
    }

    /// <summary>A job's status: names, counts and times. Never the request, never the answer.</summary>
    internal static object Describe(TextJob job, TextJobRegistry jobs, bool withClient = false) =>
        TextJobWire.Describe(job, jobs.GroupOf(job), withClient);
}

/// <summary>The events route's loop, shaped for a <see cref="HttpContext"/>. A solo node has its own copy of these few lines (rule 2 keeps ASP.NET out of Shared).</summary>
internal static class TextJobEvents
{
    public static async Task WriteAsync(HttpContext http, TextJob job, Func<object> describe, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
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
                    await http.Response.WriteAsync($"event: status\ndata: {JsonSerializer.Serialize(describe(), options)}\n\n", cancellationToken);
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
}
