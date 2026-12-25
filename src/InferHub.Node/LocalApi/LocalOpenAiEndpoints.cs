using System.Text.Json;
using InferHub.Node.Backends;
using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// The OpenAI-compatible dialect, served by the node itself — the route a client actually swaps its
/// <c>base_url</c> to.
/// </summary>
/// <remarks>
/// Every handler is the same three moves as the hub's <c>OpenAiEndpoints</c>: translate the request
/// into an Ollama body with the shared <see cref="RequestTranslator"/>, run it, and render the
/// outcome with the shared <see cref="ResponseTranslator"/> / <see cref="IOpenAiStreamFormatter"/>.
/// Nothing about the dialect is defined here, which is the whole point — a divergent
/// <c>finish_reason</c> between the two hosts is the failure this phase is most likely to ship, and
/// <c>SoloParityTests</c> exists to catch it.
/// </remarks>
internal static class LocalOpenAiEndpoints
{
    private const string GenerateKind = "generate";
    private const string ChatKind = "chat";

    public static IEndpointRouteBuilder MapLocalOpenAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/chat/completions", HandleChatCompletionsAsync);
        app.MapPost("/v1/completions", HandleCompletionsAsync);
        app.MapPost("/v1/embeddings", HandleEmbeddingsAsync);
        app.MapGet("/v1/models", HandleListModelsAsync);
        app.MapGet("/v1/models/{id}", HandleGetModelAsync);
        return app;
    }

    private static async Task<IResult> HandleChatCompletionsAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Node.LocalApi.ChatCompletions");

        if (CapabilityRefusal(httpContext, CapabilityKinds.Chat) is { } refused)
        {
            return refused;
        }

        ChatCompletionRequest request;
        string ollamaJson;

        try
        {
            request = await ReadRequestAsync<ChatCompletionRequest>(httpContext.Request, cancellationToken);
            ollamaJson = RequestTranslator.ToOllamaChat(request);
        }
        catch (OpenAiRequestException ex)
        {
            return Error(ex);
        }

        // Retrieval runs on the *translated* Ollama body, exactly as it does on the hub: the
        // pipeline injects a system message into an Ollama chat request, and the OpenAI surface
        // never has a second augmenter of its own (phase-21 D3's one-path rule).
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
            return Error(new OpenAiRequestException(
                LocalApiEndpoints.RetrievalRefusal,
                StatusCodes.Status501NotImplemented,
                OpenAiErrorTypes.ApiError,
                code: "retrieval_unavailable"));
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Error(new OpenAiRequestException(
                ex.Message, RetrievalRefusedException.Status, OpenAiErrorTypes.InvalidRequest, code: ex.Code));
        }
        catch (RetrievalUnavailableException ex)
        {
            return Error(new OpenAiRequestException(
                ex.Message,
                StatusCodes.Status424FailedDependency,
                OpenAiErrorTypes.ApiError,
                code: "retrieval_unavailable"));
        }

        var model = request.Model!;
        var stream = request.Stream ?? false;

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        return await LocalApiEndpoints.WithSlotAsync(
            httpContext,
            httpContext.RequestServices.GetService<LocalConcurrencyGate>(),
            async () =>
            {
                var id = ResponseTranslator.NewCompletionId();
                var created = ResponseTranslator.UnixNow();
                var job = await LocalModelNames.JobAsync(httpContext, ChatKind, ollamaJson, cancellationToken);

                if (stream)
                {
                    var includeUsage = request.StreamOptions?.IncludeUsage ?? false;
                    return new LocalApiEndpoints.LocalSseResult(
                        job.StreamAsync(executor, cancellationToken),
                        new ChatStreamFormatter(id, created, model, includeUsage),
                        logger);
                }

                var result = await job.RunAsync(executor, cancellationToken);

                if (!result.Success)
                {
                    return JobError(result);
                }

                var ollama = ResponseTranslator.ParseChat(result.ResponseJson ?? "{}");

                if (ollama is null)
                {
                    return Error(new OpenAiRequestException(
                        "backend returned an unreadable response",
                        StatusCodes.Status502BadGateway,
                        OpenAiErrorTypes.ApiError));
                }

                return Results.Json(
                    ResponseTranslator.ToChatCompletion(ollama, id, created, model),
                    LocalApiEndpoints.JsonOptions);
            },
            Saturated,
            cancellationToken);
    }

    private static async Task<IResult> HandleCompletionsAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Node.LocalApi.Completions");

        if (CapabilityRefusal(httpContext, CapabilityKinds.Chat) is { } refused)
        {
            return refused;
        }

        CompletionRequest request;
        string ollamaJson;

        try
        {
            request = await ReadRequestAsync<CompletionRequest>(httpContext.Request, cancellationToken);
            ollamaJson = RequestTranslator.ToOllamaGenerate(request);
        }
        catch (OpenAiRequestException ex)
        {
            return Error(ex);
        }

        var model = request.Model!;
        var stream = request.Stream ?? false;

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        return await LocalApiEndpoints.WithSlotAsync(
            httpContext,
            httpContext.RequestServices.GetService<LocalConcurrencyGate>(),
            async () =>
            {
                var id = ResponseTranslator.NewLegacyCompletionId();
                var created = ResponseTranslator.UnixNow();
                var job = await LocalModelNames.JobAsync(httpContext, GenerateKind, ollamaJson, cancellationToken);

                if (stream)
                {
                    var includeUsage = request.StreamOptions?.IncludeUsage ?? false;
                    return new LocalApiEndpoints.LocalSseResult(
                        job.StreamAsync(executor, cancellationToken),
                        new CompletionStreamFormatter(id, created, model, includeUsage),
                        logger);
                }

                var result = await job.RunAsync(executor, cancellationToken);

                if (!result.Success)
                {
                    return JobError(result);
                }

                var ollama = ResponseTranslator.ParseGenerate(result.ResponseJson ?? "{}");

                if (ollama is null)
                {
                    return Error(new OpenAiRequestException(
                        "backend returned an unreadable response",
                        StatusCodes.Status502BadGateway,
                        OpenAiErrorTypes.ApiError));
                }

                return Results.Json(
                    ResponseTranslator.ToCompletion(ollama, id, created, model),
                    LocalApiEndpoints.JsonOptions);
            },
            Saturated,
            cancellationToken);
    }

    private static async Task<IResult> HandleEmbeddingsAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        CancellationToken cancellationToken)
    {
        if (CapabilityRefusal(httpContext, CapabilityKinds.Embed) is { } refused)
        {
            return refused;
        }

        OpenAiEmbeddingsRequest request;
        string ollamaJson;

        try
        {
            request = await ReadRequestAsync<OpenAiEmbeddingsRequest>(httpContext.Request, cancellationToken);
            ollamaJson = RequestTranslator.ToOllamaEmbed(request);
        }
        catch (OpenAiRequestException ex)
        {
            return Error(ex);
        }

        // The Python SDK asks for base64 unless told otherwise, so this branch is the common one.
        var base64 = string.Equals(request.EncodingFormat, "base64", StringComparison.OrdinalIgnoreCase);

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        var result = await (await LocalModelNames.JobAsync(httpContext, "embed", ollamaJson, cancellationToken))
            .RunAsync(executor, cancellationToken);

        if (!result.Success)
        {
            return JobError(result);
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(
            result.ResponseJson ?? "{}",
            LocalApiEndpoints.JsonOptions);

        if (ollama is null || ollama.Embeddings.Count == 0)
        {
            return Error(new OpenAiRequestException(
                "embed response had no vectors",
                StatusCodes.Status502BadGateway,
                OpenAiErrorTypes.ApiError));
        }

        return Results.Json(
            ResponseTranslator.ToEmbeddings(ollama, request.Model!, base64),
            LocalApiEndpoints.JsonOptions);
    }

    private static async Task<IResult> HandleListModelsAsync(
        HttpContext httpContext,
        IInferenceBackend backend,
        IOptions<NodeOptions> nodeOptions,
        LocalModelNames names,
        CancellationToken cancellationToken)
    {
        // Phase 170 D1: google-genai 3.x lists at /v1/models; its key header says which dialect is asking, as on the hub.
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Gemini.GenerateContentTranslator.KeyHeader))
        {
            return await LocalGeminiEndpoints.ListModelsAsync(backend, nodeOptions, names, cancellationToken);
        }

        var created = ResponseTranslator.UnixNow();
        var models = names.WithAliases(LocalApiEndpoints.VisibleModels(
            await backend.ListModelsAsync(cancellationToken) ?? [],
            nodeOptions.Value));

        // Phase 168: the same path in Anthropic's shape for a caller that says it speaks that dialect, as on the hub.
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Anthropic.AnthropicErrors.VersionHeader))
        {
            return Results.Text(
                InferHub.Shared.Anthropic.MessagesTranslator.ToModelList(models.Select(model => model.Name)),
                "application/json");
        }

        // Phase 40, and the parity that matters: a client pointed at a solo node sees the same
        // `capabilities` field it sees on the hub, meaning the same thing.
        var capabilities = SoloCapabilities(models, backend.Kinds, nodeOptions.Value);

        return Results.Json(
            new ModelList([.. models.Select(model => new OpenAiModel(model.Name, created, "inferhub", capabilities))]),
            LocalApiEndpoints.JsonOptions);
    }

    private static async Task<IResult> HandleGetModelAsync(
        HttpContext httpContext,
        string id,
        IInferenceBackend backend,
        IOptions<NodeOptions> nodeOptions,
        LocalModelNames names,
        CancellationToken cancellationToken)
    {
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Gemini.GenerateContentTranslator.KeyHeader))
        {
            return await LocalGeminiEndpoints.GetModelAsync(id, backend, nodeOptions, names, cancellationToken);
        }

        var models = names.WithAliases(LocalApiEndpoints.VisibleModels(
            await backend.ListModelsAsync(cancellationToken) ?? [],
            nodeOptions.Value));

        var match = models.FirstOrDefault(model => string.Equals(model.Name, id, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return Error(new OpenAiRequestException(
                $"model '{id}' not found",
                StatusCodes.Status404NotFound,
                OpenAiErrorTypes.NotFound,
                param: "model",
                code: "model_not_found"));
        }

        return Results.Json(
            new OpenAiModel(
                match.Name,
                ResponseTranslator.UnixNow(),
                "inferhub",
                SoloCapabilities(models, backend.Kinds, nodeOptions.Value)),
            LocalApiEndpoints.JsonOptions);
    }

    /// <summary>
    /// A solo node serves every model it holds with every capability it has not disabled, so the
    /// list is the same for each of them — unlike the hub, where the answer is per model because
    /// it is assembled from what different nodes declared.
    /// </summary>
    internal static IReadOnlyList<string>? SoloCapabilities(
        IReadOnlyList<ModelInfo> models,
        IReadOnlyList<string> backendKinds,
        NodeOptions node)
    {
        var kinds = Capabilities.BackendCapabilities
            .Declare(models, backendKinds, node.Capabilities)
            .Select(capability => capability.Kind)
            .ToArray();

        return kinds.Length == 0 ? null : kinds;
    }

    private static async Task<T> ReadRequestAsync<T>(HttpRequest httpRequest, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(httpRequest.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new OpenAiRequestException("request body is required");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, LocalApiEndpoints.JsonOptions)
                ?? throw new OpenAiRequestException("request body is required");
        }
        catch (JsonException ex)
        {
            throw new OpenAiRequestException($"invalid JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// The phase-40 capability refusal in this dialect. Same status and same <c>Retry-After</c> as
    /// the Ollama surface's, because it is the same fact about the node.
    /// </summary>
    internal static IResult? CapabilityRefusal(HttpContext httpContext, string capability)
    {
        // Phase 67, and it is asked first: "this upstream has no such API" is a fact, where
        // "the operator switched it off" is a choice — and only the second one is worth retrying.
        if (LocalApiEndpoints.BackendCannot(httpContext, capability, out var unsupported))
        {
            return Error(new OpenAiRequestException(
                unsupported,
                StatusCodes.Status501NotImplemented,
                OpenAiErrorTypes.ApiError,
                code: "capability_not_supported"));
        }

        return LocalApiEndpoints.CapabilityDisabled(httpContext, capability, out var refusal)
            ? Error(new OpenAiRequestException(
                refusal,
                StatusCodes.Status503ServiceUnavailable,
                OpenAiErrorTypes.ApiError,
                code: "capability_not_served"))
            : null;
    }

    /// <summary>A failed job in this dialect: its own 4xx when it is the request's fault (100 D3), a missing model the hub's 404 (171 D6), else 502.</summary>
    internal static IResult JobError(InferenceResult result)
    {
        var status = InferenceResult.HttpStatusOf(result.Status);
        var missing = status == StatusCodes.Status404NotFound;

        return Error(new OpenAiRequestException(
            NodeErrorText.Readable(result.Error),
            status,
            missing ? OpenAiErrorTypes.NotFound : status < 500 ? OpenAiErrorTypes.InvalidRequest : OpenAiErrorTypes.ApiError,
            code: missing ? "model_not_found" : null));
    }

    internal static IResult Saturated(int retryAfterSeconds, string reason)
        => Error(new OpenAiRequestException(
            $"node is {reason}; retry in {retryAfterSeconds}s",
            StatusCodes.Status503ServiceUnavailable,
            OpenAiErrorTypes.ApiError,
            code: "server_busy"));

    internal static IResult Error(OpenAiRequestException ex)
        => Results.Json(
            OpenAiErrorEnvelope.Create(ex.Message, ex.Type, ex.Code, ex.Param),
            LocalApiEndpoints.JsonOptions,
            statusCode: ex.StatusCode);
}
