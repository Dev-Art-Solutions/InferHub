using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using InferHub.Shared.Contracts;
using InferHub.Shared.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 159: <c>/api/jobs</c> and <c>/v1/jobs</c> served by the node itself. Same paths, bodies, statuses and status
/// JSON as the coordinator's <c>JobEndpoints</c> — the parts a caller observes are <see cref="TextJobWire"/>'s and
/// <see cref="TextJobBook"/>'s on both — minus the client scope (38 D9: one owner here) and the admin listing (37 D5:
/// solo has no admin surface; <c>GET /api/jobs</c> already lists every job on the box).
/// </summary>
internal static class LocalJobEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static IEndpointRouteBuilder MapLocalJobEndpoints(this IEndpointRouteBuilder app)
    {
        Map(app, "/api/jobs", dialect: null);
        Map(app, "/v1/jobs", TextJobDialect.OpenAi);
        return app;
    }

    private static void Map(IEndpointRouteBuilder app, string prefix, string? dialect)
    {
        app.MapPost(prefix, (HttpContext http, LocalTextJobRunner jobs, CancellationToken cancellationToken) =>
            SubmitAsync(http, jobs, prefix, dialect, cancellationToken));
        app.MapGet(prefix, (LocalTextJobRunner jobs) => Off(jobs, dialect) ?? Results.Json(
            new { persistence = jobs.Persistence, jobs = jobs.All().Select(j => TextJobWire.Describe(j)).ToArray() }, JsonOptions));
        app.MapGet(prefix + "/{id:guid}", (Guid id, LocalTextJobRunner jobs) =>
            Off(jobs, dialect) ?? (jobs.Find(id) is { } job ? Results.Json(TextJobWire.Describe(job), JsonOptions) : NotFound(id, dialect)));
        app.MapGet(prefix + "/{id:guid}/result", (Guid id, HttpContext http, LocalTextJobRunner jobs) => Result(id, http, jobs, dialect));
        app.MapGet(prefix + "/{id:guid}/events", (Guid id, HttpContext http, LocalTextJobRunner jobs, CancellationToken cancellationToken) =>
            EventsAsync(id, http, jobs, dialect, cancellationToken));
        app.MapDelete(prefix + "/{id:guid}", (Guid id, LocalTextJobRunner jobs) => Delete(id, jobs, dialect));
    }

    private static IResult? Off(LocalTextJobRunner jobs, string? dialect) => jobs.Enabled
        ? null
        : Error(404, $"jobs are off on this node ({JobsOptions.SectionName}:{nameof(JobsOptions.Enabled)})", dialect);

    private static IResult NotFound(Guid id, string? dialect) => Error(404, $"job '{id}' not found", dialect, "job_not_found");

    private static IResult Error(int status, string message, string? dialect = null, string? code = null) =>
        Results.Json(TextJobWire.ErrorBody(status, message, dialect, code),
            dialect == TextJobDialect.OpenAi ? TextJobWire.OpenAiJson : JsonOptions, statusCode: status);

    private static async Task<IResult> SubmitAsync(
        HttpContext http, LocalTextJobRunner jobs, string prefix, string? routeDialect, CancellationToken cancellationToken)
    {
        if (Off(jobs, routeDialect) is { } off)
        {
            return off;
        }

        if (LocalApiEndpoints.CapabilityDisabled(http, CapabilityKinds.Chat, out var disabled))
        {
            return Error(503, disabled, routeDialect, "capability_disabled");
        }

        // 37 D8's sentence, kept as the hub keeps it: a job does not apply retrieval, and answering without the context
        // the caller asked for would be the quiet failure. The blocking routes apply it.
        if (http.Request.Headers.ContainsKey(LocalRetrievalHeader.RetrieveHeader))
        {
            return Error(400,
                $"{LocalRetrievalHeader.RetrieveHeader} is not applied to a job; send the request to /api/chat or /api/generate", routeDialect);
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

        var submittedBody = body?.ToJsonString();
        var (submission, refused) = TextJobWire.ParseSubmit(body, routeDialect);

        if (refused is not null)
        {
            return Error(refused.Status, refused.Message, refused.Dialect, refused.Code);
        }

        // The hub's rule (v3.119): with one engine and one owner, the request is the route and the body.
        var (idempotency, invalid) = TextJobWire.Idempotency(
            http.Request.Headers[TextJobWire.IdempotencyHeader].ToArray(),
            new { RouteDialect = routeDialect, Body = submittedBody },
            submission!.Dialect);

        if (invalid is not null)
        {
            return Error(invalid.Status, invalid.Message, invalid.Dialect, invalid.Code);
        }

        var (job, refusal) = jobs.Submit(submission, idempotency);

        if (refusal is not null)
        {
            if (refusal.RetryAfterSeconds is { } retry)
            {
                http.Response.Headers.RetryAfter = retry.ToString();
            }

            return Error(refusal.Status, refusal.Message, submission.Dialect, refusal.Code);
        }

        http.Response.Headers.Location = $"{prefix}/{job!.Id}";
        return Results.Json(TextJobWire.Describe(job), JsonOptions, statusCode: 202);
    }

    private static IResult Result(Guid id, HttpContext http, LocalTextJobRunner jobs, string? routeDialect)
    {
        if (Off(jobs, routeDialect) is { } off)
        {
            return off;
        }

        if (jobs.Find(id) is not { } job)
        {
            return NotFound(id, routeDialect);
        }

        switch (job.Status)
        {
            case TextJobStatus.Succeeded:
                http.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;
                return Results.Text(TextJobWire.Answer(job, finished: true), "application/json");

            case TextJobStatus.Failed:
                if (job.RetryAfterSeconds is { } retry)
                {
                    http.Response.Headers.RetryAfter = retry.ToString();
                }

                return Error(job.ErrorStatus ?? 502, job.ErrorMessage ?? "the job failed", job.Dialect, job.ErrorCode);

            case TextJobStatus.Cancelled:
                return Error(409, "the job was cancelled", job.Dialect, "cancelled");

            default:
                return Results.Text(TextJobWire.Answer(job, finished: false), "application/json", statusCode: 202);
        }
    }

    private static IResult Delete(Guid id, LocalTextJobRunner jobs, string? dialect)
    {
        if (Off(jobs, dialect) is { } off)
        {
            return off;
        }

        if (jobs.Find(id) is not { } job)
        {
            return NotFound(id, dialect);
        }

        if (job.IsTerminal)
        {
            jobs.Remove(job);
            return Results.NoContent();
        }

        jobs.Cancel(job);
        return Results.Json(TextJobWire.Describe(job), JsonOptions, statusCode: 202);
    }

    /// <summary>The hub's events loop, hand-copied (37 D6: the frame is shared, the ten lines that write it are each host's).</summary>
    private static async Task EventsAsync(Guid id, HttpContext http, LocalTextJobRunner jobs, string? dialect, CancellationToken cancellationToken)
    {
        if (Off(jobs, dialect) is { } off)
        {
            await off.ExecuteAsync(http);
            return;
        }

        if (jobs.Find(id) is not { } job)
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
                        $"event: status\ndata: {JsonSerializer.Serialize(TextJobWire.Describe(job), JsonOptions)}\n\n", cancellationToken);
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
