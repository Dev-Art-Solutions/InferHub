using System.Text.Json;
using InferHub.Node.Backends;
using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// The Ollama dialect, served by the node itself. Same routes and same bodies as the hub's
/// <c>InferenceEndpoints</c>, minus routing, retrieval, affinity, admission and failover — none of
/// which mean anything with one backend.
/// </summary>
internal static class LocalInferenceEndpoints
{
    private const string GenerateKind = "generate";
    private const string ChatKind = "chat";

    public static IEndpointRouteBuilder MapLocalInferenceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/generate", (HttpContext ctx, CancellationToken ct) => HandleAsync(ctx, GenerateKind, ct));
        app.MapPost("/api/chat", (HttpContext ctx, CancellationToken ct) => HandleAsync(ctx, ChatKind, ct));
        app.MapPost("/api/embed", HandleEmbedAsync);
        app.MapPost("/api/embeddings", HandleLegacyEmbeddingsAsync);
        app.MapGet("/api/tags", HandleTagsAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        string kind,
        CancellationToken cancellationToken)
    {
        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.Chat, out var refusal))
        {
            return Error(StatusCodes.Status503ServiceUnavailable, refusal);
        }

        var services = httpContext.RequestServices;
        var executor = services.GetRequiredService<InferenceExecutor>();
        var gate = services.GetService<LocalConcurrencyGate>();

        var rawJson = await LocalApiEndpoints.ReadBodyAsync(httpContext.Request, cancellationToken);

        var stream = kind == ChatKind
            ? LocalApiEndpoints.Deserialize<ChatRequest>(rawJson).Stream ?? true
            : LocalApiEndpoints.Deserialize<GenerateRequest>(rawJson).Stream ?? true;

        try
        {
            var (augmented, sources) = await LocalApiEndpoints.ApplyRetrievalAsync(
                httpContext, kind == ChatKind, rawJson, cancellationToken);

            rawJson = augmented;

            if (sources is not null)
            {
                httpContext.Response.Headers[LocalRetrievalHeader.SourcesHeader] = sources;
            }
        }
        catch (LocalApiEndpoints.RetrievalNotEnabledException)
        {
            return Results.Json(
                new { error = LocalApiEndpoints.RetrievalRefusal },
                LocalApiEndpoints.JsonOptions,
                statusCode: StatusCodes.Status501NotImplemented);
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Error(RetrievalRefusedException.Status, ex.Message);
        }
        catch (RetrievalUnavailableException ex)
        {
            return Error(StatusCodes.Status424FailedDependency, ex.Message);
        }

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        return await LocalApiEndpoints.WithSlotAsync(
            httpContext,
            gate,
            async () =>
            {
                var job = await LocalModelNames.JobAsync(httpContext, kind, rawJson, cancellationToken);

                if (stream)
                {
                    return new LocalApiEndpoints.LocalNdjsonResult(job.StreamAsync(executor, cancellationToken));
                }

                var result = await job.RunAsync(executor, cancellationToken);

                if (!result.Success)
                {
                    // The unwrapping the hub does (phase-29 D6), for the same reason and with more
                    // force: there is no coordinator between the user and Ollama here, so a raw
                    // triple-encoded refusal would land straight in their terminal.
                    // A refusal keeps its 4xx (100 D3), as the hub's Ollama surface already does.
                    return Error(InferenceResult.HttpStatusOf(result.Status), NodeErrorText.Readable(result.Error));
                }

                return Results.Text(result.ResponseJson ?? "{}", "application/json");
            },
            Saturated,
            cancellationToken);
    }

    private static async Task<IResult> HandleEmbedAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        CancellationToken cancellationToken)
    {
        // Phase 67: the upstream has no such API at all, which is a 501 rather than the 503 an
        // operator's own subtraction gets. Asked first, because retrying will never help.
        if (LocalApiEndpoints.BackendCannot(httpContext, CapabilityKinds.Embed, out var unsupported))
        {
            return Error(StatusCodes.Status501NotImplemented, unsupported);
        }

        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.Embed, out var refusal))
        {
            return Error(StatusCodes.Status503ServiceUnavailable, refusal);
        }

        var rawJson = await LocalApiEndpoints.ReadBodyAsync(httpContext.Request, cancellationToken);
        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        var job = await LocalModelNames.JobAsync(httpContext, "embed", rawJson, cancellationToken);
        var result = await job.RunAsync(executor, cancellationToken);

        if (!result.Success)
        {
            return Error(InferenceResult.HttpStatusOf(result.Status), NodeErrorText.Readable(result.Error));
        }

        return Results.Text(result.ResponseJson ?? "{}", "application/json");
    }

    private static async Task<IResult> HandleLegacyEmbeddingsAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        CancellationToken cancellationToken)
    {
        // Phase 67: the upstream has no such API at all, which is a 501 rather than the 503 an
        // operator's own subtraction gets. Asked first, because retrying will never help.
        if (LocalApiEndpoints.BackendCannot(httpContext, CapabilityKinds.Embed, out var unsupported))
        {
            return Error(StatusCodes.Status501NotImplemented, unsupported);
        }

        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.Embed, out var refusal))
        {
            return Error(StatusCodes.Status503ServiceUnavailable, refusal);
        }

        var rawJson = await LocalApiEndpoints.ReadBodyAsync(httpContext.Request, cancellationToken);
        var legacy = LocalApiEndpoints.Deserialize<EmbeddingsRequest>(rawJson);

        if (string.IsNullOrWhiteSpace(legacy.Model))
        {
            return Error(StatusCodes.Status400BadRequest, "model is required");
        }

        if (string.IsNullOrWhiteSpace(legacy.Prompt))
        {
            return Error(StatusCodes.Status400BadRequest, "prompt is required");
        }

        // Same translation the hub does: the legacy single-string body becomes the modern batch
        // shape so there is one backend method rather than two.
        var modern = new EmbedRequest
        {
            Model = legacy.Model,
            Input = JsonSerializer.SerializeToElement(legacy.Prompt),
            KeepAlive = legacy.KeepAlive
        };

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        var result = await (await LocalModelNames.JobAsync(
                httpContext, "embed", JsonSerializer.Serialize(modern, LocalApiEndpoints.JsonOptions), cancellationToken))
            .RunAsync(executor, cancellationToken);

        if (!result.Success)
        {
            return Error(InferenceResult.HttpStatusOf(result.Status), NodeErrorText.Readable(result.Error));
        }

        var modernResponse = JsonSerializer.Deserialize<EmbedResponse>(
            result.ResponseJson ?? "{}",
            LocalApiEndpoints.JsonOptions);

        if (modernResponse is null || modernResponse.Embeddings.Count == 0)
        {
            return Error(StatusCodes.Status502BadGateway, "embed response had no vectors");
        }

        return Results.Json(
            new EmbeddingsResponse { Embedding = modernResponse.Embeddings[0] },
            LocalApiEndpoints.JsonOptions);
    }

    private static async Task<IResult> HandleTagsAsync(
        IInferenceBackend backend,
        IOptions<NodeOptions> nodeOptions,
        LocalModelNames names,
        CancellationToken cancellationToken)
    {
        // Solo renders a list, so "could not ask" and "has none" look the same to a reader here;
        // the distinction matters to the one caller that *reports* an inventory (v3.36.2).
        var models = await backend.ListModelsAsync(cancellationToken) ?? [];
        var visible = names.WithAliases(LocalApiEndpoints.VisibleModels(models, nodeOptions.Value));

        // Node:Models:Include/Exclude is what this node advertises to a hub, so honouring it here
        // too means the same config produces the same catalogue in both deployment shapes.
        return Results.Json(new OllamaTagsResponse(visible), LocalApiEndpoints.JsonOptions);
    }

    private static IResult Saturated(int retryAfterSeconds, string reason)
        => Results.Json(
            new { error = $"node is {reason}; retry in {retryAfterSeconds}s" },
            LocalApiEndpoints.JsonOptions,
            statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult Error(int statusCode, string message)
        => Results.Json(new { error = message }, LocalApiEndpoints.JsonOptions, statusCode: statusCode);
}
