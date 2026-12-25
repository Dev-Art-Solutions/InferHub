using System.Text.Json;
using InferHub.Node.Backends;
using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using InferHub.Shared.Gemini;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Google's Gemini API, served by the node itself (phase 170). The translation and every frame are
/// <c>InferHub.Shared</c>'s, the same ones the hub uses; what is here runs the job and writes.
/// </summary>
internal static class LocalGeminiEndpoints
{
    public static IEndpointRouteBuilder MapLocalGeminiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(GenerateContentTranslator.ModelsPath, ListModelsAsync);
        app.MapGet(GenerateContentTranslator.ModelsPath + "/{**rest}", GetModelAsync);
        app.MapPost(GenerateContentTranslator.ModelsPath + "/{**rest}", HandleAsync);
        app.MapPost(GenerateContentTranslator.V1ModelsPath + "/{**rest}", HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        string rest,
        InferenceExecutor executor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Node.LocalApi.Gemini");
        var (model, method) = GenerateContentTranslator.SplitPath(rest);

        string body;

        using (var reader = new StreamReader(httpContext.Request.Body))
        {
            body = await reader.ReadToEndAsync(cancellationToken);
        }

        try
        {
            return method switch
            {
                "generateContent" => await GenerateAsync(httpContext, body, model, stream: false, executor, logger, cancellationToken),
                "streamGenerateContent" => await GenerateAsync(httpContext, body, model, stream: true, executor, logger, cancellationToken),
                "embedContent" => await EmbedAsync(httpContext, body, model, batch: false, executor, cancellationToken),
                "batchEmbedContents" => await EmbedAsync(httpContext, body, model, batch: true, executor, cancellationToken),
                "countTokens" => Error(GenerateContentTranslator.NoTokenCount, StatusCodes.Status501NotImplemented),
                _ => Error($"method not found: POST {GenerateContentTranslator.ModelsPath}/{rest}", StatusCodes.Status404NotFound)
            };
        }
        catch (GeminiRequestException ex)
        {
            return Error(ex.Message, ex.StatusCode);
        }
    }

    private static IResult? Refusal(HttpContext httpContext, string capability)
    {
        if (LocalApiEndpoints.BackendCannot(httpContext, capability, out var unsupported))
        {
            return Error(unsupported, StatusCodes.Status501NotImplemented);
        }

        return LocalApiEndpoints.CapabilityDisabled(httpContext, capability, out var refusal)
            ? Error(refusal, StatusCodes.Status503ServiceUnavailable)
            : null;
    }

    private static async Task<IResult> GenerateAsync(
        HttpContext httpContext,
        string body,
        string model,
        bool stream,
        InferenceExecutor executor,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (Refusal(httpContext, CapabilityKinds.Chat) is { } refused)
        {
            return refused;
        }

        var call = GenerateContentTranslator.ToOllamaChat(body, model, stream);

        if (call.Withheld.Count > 0)
        {
            httpContext.Response.Headers[GenerateContentTranslator.WithheldHeader] = string.Join(",", call.Withheld);
        }

        var ollamaJson = call.OllamaJson;

        try
        {
            var (augmented, sources) = await LocalApiEndpoints.ApplyRetrievalAsync(
                httpContext, isChat: true, ollamaJson, cancellationToken);

            ollamaJson = augmented;

            if (sources is not null)
            {
                httpContext.Response.Headers[LocalRetrievalHeader.SourcesHeader] = sources;
            }
        }
        catch (LocalApiEndpoints.RetrievalNotEnabledException)
        {
            return Error(LocalApiEndpoints.RetrievalRefusal, StatusCodes.Status501NotImplemented);
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Error(ex.Message, RetrievalRefusedException.Status);
        }
        catch (RetrievalUnavailableException ex)
        {
            return Error(ex.Message, StatusCodes.Status424FailedDependency);
        }

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        return await LocalApiEndpoints.WithSlotAsync(
            httpContext,
            httpContext.RequestServices.GetService<LocalConcurrencyGate>(),
            async () =>
            {
                var id = GenerateContentTranslator.NewResponseId();
                var job = await LocalModelNames.JobAsync(httpContext, "chat", ollamaJson, cancellationToken);

                if (stream)
                {
                    var sse = string.Equals(httpContext.Request.Query["alt"], "sse", StringComparison.OrdinalIgnoreCase);

                    return new LocalGeminiStreamResult(
                        job.StreamAsync(executor, cancellationToken),
                        new GenerateContentStream(id, call.Model, call.Thinking, sse),
                        logger);
                }

                var result = await job.RunAsync(executor, cancellationToken);

                if (!result.Success)
                {
                    return Error(NodeErrorText.Readable(result.Error), InferenceResult.HttpStatusOf(result.Status));
                }

                var ollama = ResponseTranslator.ParseChat(result.ResponseJson ?? "{}");

                return ollama is null
                    ? Error("backend returned an unreadable response", StatusCodes.Status502BadGateway)
                    : Results.Text(GenerateContentTranslator.ToResponse(ollama, id, call.Model, call.Thinking), "application/json");
            },
            (retryAfterSeconds, reason) => Error($"node is {reason}; retry in {retryAfterSeconds}s", StatusCodes.Status503ServiceUnavailable),
            cancellationToken);
    }

    private static async Task<IResult> EmbedAsync(
        HttpContext httpContext,
        string body,
        string model,
        bool batch,
        InferenceExecutor executor,
        CancellationToken cancellationToken)
    {
        if (Refusal(httpContext, CapabilityKinds.Embed) is { } refused)
        {
            return refused;
        }

        var call = GenerateContentTranslator.ToOllamaEmbed(body, model, batch);

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        var result = await (await LocalModelNames.JobAsync(httpContext, "embed", call.OllamaJson, cancellationToken)).RunAsync(executor, cancellationToken);

        if (!result.Success)
        {
            return Error(NodeErrorText.Readable(result.Error), InferenceResult.HttpStatusOf(result.Status));
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(result.ResponseJson ?? "{}", LocalApiEndpoints.JsonOptions);

        if (ollama is null || ollama.Embeddings.Count != call.Count)
        {
            return Error("the backend's answer did not carry a vector for every content", StatusCodes.Status502BadGateway);
        }

        return Results.Text(GenerateContentTranslator.ToEmbedResponse(ollama, batch), "application/json");
    }

    internal static async Task<IResult> ListModelsAsync(
        IInferenceBackend backend,
        IOptions<NodeOptions> nodeOptions,
        LocalModelNames names,
        CancellationToken cancellationToken)
    {
        var models = names.WithAliases(LocalApiEndpoints.VisibleModels(await backend.ListModelsAsync(cancellationToken) ?? [], nodeOptions.Value));

        // A solo node serves every model with every kind it has not switched off (40), so one list of kinds for all.
        var capabilities = LocalOpenAiEndpoints.SoloCapabilities(models, backend.Kinds, nodeOptions.Value);

        return Results.Text(
            GenerateContentTranslator.ToModelList(models.Select(model => (model.Name, capabilities))),
            "application/json");
    }

    internal static async Task<IResult> GetModelAsync(
        string rest,
        IInferenceBackend backend,
        IOptions<NodeOptions> nodeOptions,
        LocalModelNames names,
        CancellationToken cancellationToken)
    {
        var (name, method) = GenerateContentTranslator.SplitPath(rest);

        if (method is not null)
        {
            return Error($"method not found: GET {GenerateContentTranslator.ModelsPath}/{rest}; it is a POST", StatusCodes.Status404NotFound);
        }

        var models = names.WithAliases(LocalApiEndpoints.VisibleModels(await backend.ListModelsAsync(cancellationToken) ?? [], nodeOptions.Value));
        var match = models.FirstOrDefault(model => string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase));
        var methods = GenerateContentTranslator.MethodsFor(LocalOpenAiEndpoints.SoloCapabilities(models, backend.Kinds, nodeOptions.Value));

        return match is null || methods.Count == 0
            ? Error($"models/{name} is not found", StatusCodes.Status404NotFound)
            : Results.Text(GenerateContentTranslator.ToModel(match.Name, methods).ToJsonString(LocalApiEndpoints.JsonOptions), "application/json");
    }

    internal static IResult Error(string message, int status)
        => Results.Text(GoogleErrors.Envelope(message, status), "application/json", statusCode: status);

    private sealed class LocalGeminiStreamResult(
        IAsyncEnumerable<InferenceChunk> chunks,
        GenerateContentStream stream,
        ILogger logger) : IResult, LocalApiEndpoints.SlotHolding
    {
        private IDisposable? slot;

        public void Hold(IDisposable held) => slot = held;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

                try
                {
                    await foreach (var chunk in chunks.WithCancellation(httpContext.RequestAborted))
                    {
                        if (chunk.Done && OpenAiSse.TryReadFailure(chunk.ResponseJson, out var failure, out var status))
                        {
                            await FailAsync(httpContext, failure, status);
                            return;
                        }

                        foreach (var frame in stream.Frames(chunk.ResponseJson))
                        {
                            if (!httpContext.Response.HasStarted)
                            {
                                httpContext.Response.ContentType = stream.ContentType;
                                httpContext.Response.Headers.CacheControl = "no-cache";
                            }

                            await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
                            await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
                        }

                        if (chunk.Done)
                        {
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Backend failed while streaming a Gemini answer");
                    await FailAsync(httpContext, NodeErrorText.Readable(ex.Message), StatusCodes.Status502BadGateway);
                }
            }
            finally
            {
                slot?.Dispose();
            }
        }

        private async Task FailAsync(HttpContext httpContext, string message, int status)
        {
            try
            {
                if (!httpContext.Response.HasStarted)
                {
                    httpContext.Response.StatusCode = status;
                    httpContext.Response.ContentType = "application/json";
                    await httpContext.Response.WriteAsync(GoogleErrors.Envelope(message, status), httpContext.RequestAborted);
                    return;
                }

                foreach (var frame in stream.Fail(message, status))
                {
                    await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
                }

                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
