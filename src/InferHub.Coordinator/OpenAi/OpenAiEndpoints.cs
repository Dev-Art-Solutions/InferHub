using System.Text.Json;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;

namespace InferHub.Coordinator.OpenAi;

/// <summary>
/// The OpenAI-compatible edge. Every handler is the same three moves: translate the request
/// into an Ollama body, hand it to the shared <see cref="InferenceCore"/>, and render the
/// outcome in the OpenAI dialect. No routing, failover or retrieval logic lives here.
/// </summary>
public static class OpenAiEndpoints
{
    private const string GenerateKind = "generate";
    private const string ChatKind = "chat";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapOpenAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/chat/completions", HandleChatCompletionsAsync);
        app.MapPost("/v1/completions", HandleCompletionsAsync);
        app.MapPost("/v1/embeddings", HandleEmbeddingsAsync);
        app.MapGet("/v1/models", HandleListModels);
        app.MapGet("/v1/models/{id}", HandleGetModel);
        return app;
    }

    private static async Task<IResult> HandleChatCompletionsAsync(
        HttpContext httpContext,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.OpenAi.ChatCompletions");
        metrics.RecordOpenAiRequest();

        ChatCompletionRequest request;
        string ollamaJson;

        try
        {
            request = await ReadRequestAsync<ChatCompletionRequest>(httpContext.Request, cancellationToken);
            LogIgnoredFields(request.AdditionalProperties, request.User, logger);
            ollamaJson = RequestTranslator.ToOllamaChat(request);
        }
        catch (OpenAiRequestException ex)
        {
            return Error(ex);
        }

        var model = request.Model!;
        var stream = request.Stream ?? false;

        // The conversation key is derived from the translated Ollama body, so /v1 and /api
        // land on the same node for the same conversation.
        var ollamaRequest = JsonSerializer.Deserialize<ChatRequest>(ollamaJson, JsonOptions)!;
        var conversationKey = InferenceEndpoints.ResolveConversationKey(httpContext.Request, ollamaRequest);

        try
        {
            (ollamaJson, var sources) = await ApplyRetrievalAsync(
                httpContext,
                ollamaJson,
                ollamaRequest,
                cancellationToken);

            if (sources is not null)
            {
                httpContext.Response.Headers[InferenceEndpoints.SourcesHeader] = sources;
            }
        }
        catch (CollectionNotVisibleException ex)
        {
            // Same 404 the Ollama surface returns, in this dialect's envelope. Not a passthrough:
            // answering without the context the caller asked for, silently, is the wrong failure on
            // a tenancy boundary.
            return Error(new OpenAiRequestException(
                ex.Message,
                StatusCodes.Status404NotFound,
                OpenAiErrorTypes.NotFound,
                code: "collection_not_found"));
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Error(new OpenAiRequestException(
                ex.Message, RetrievalRefusedException.Status, OpenAiErrorTypes.InvalidRequest, code: ex.Code));
        }
        catch (RetrievalUnavailableException ex)
        {
            logger.LogWarning(ex, "Retrieval unavailable for OpenAI chat request");
            return Error(new OpenAiRequestException(
                ex.Message,
                StatusCodes.Status424FailedDependency,
                OpenAiErrorTypes.ApiError,
                code: "retrieval_unavailable"));
        }

        var outcome = await InferenceCore.DispatchAsync(
            ChatKind,
            ollamaJson,
            model,
            stream,
            conversationKey,
            InferenceCore.ClientContext.From(httpContext),
            router,
            httpContext.RequestServices.GetRequiredService<INodeRegistry>(),
            dispatcher,
            providers,
            metrics,
            logger,
            cancellationToken,
            // Phase 65: the same steer the Ollama surface honours, read by the same parser.
            ProviderSteer.From(httpContext.Request));

        if (outcome.IsError)
        {
            return DispatchError(httpContext, outcome);
        }

        InferenceCore.Announce(httpContext, outcome);

        var id = ResponseTranslator.NewCompletionId();
        var created = ResponseTranslator.UnixNow();

        if (outcome.Stream is { } chunks)
        {
            var includeUsage = request.StreamOptions?.IncludeUsage ?? false;
            return new OpenAiStreamingResult(
                chunks,
                new ChatStreamFormatter(id, created, model, includeUsage),
                logger);
        }

        var ollama = ResponseTranslator.ParseChat(outcome.ResponseJson ?? "{}");
        if (ollama is null)
        {
            return Error(new OpenAiRequestException(
                "node returned an unreadable response",
                StatusCodes.Status502BadGateway,
                OpenAiErrorTypes.ApiError));
        }

        return Results.Json(
            ResponseTranslator.ToChatCompletion(ollama, id, created, model),
            JsonOptions);
    }

    private static async Task<IResult> HandleCompletionsAsync(
        HttpContext httpContext,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.OpenAi.Completions");
        metrics.RecordOpenAiRequest();

        CompletionRequest request;
        string ollamaJson;

        try
        {
            request = await ReadRequestAsync<CompletionRequest>(httpContext.Request, cancellationToken);
            LogIgnoredFields(request.AdditionalProperties, request.User, logger);
            ollamaJson = RequestTranslator.ToOllamaGenerate(request);
        }
        catch (OpenAiRequestException ex)
        {
            return Error(ex);
        }

        var model = request.Model!;
        var stream = request.Stream ?? false;

        var outcome = await InferenceCore.DispatchAsync(
            GenerateKind,
            ollamaJson,
            model,
            stream,
            conversationKey: null,
            InferenceCore.ClientContext.From(httpContext),
            router,
            httpContext.RequestServices.GetRequiredService<INodeRegistry>(),
            dispatcher,
            providers,
            metrics,
            logger,
            cancellationToken,
            // Phase 65: the same steer the Ollama surface honours, read by the same parser.
            ProviderSteer.From(httpContext.Request));

        if (outcome.IsError)
        {
            return DispatchError(httpContext, outcome);
        }

        InferenceCore.Announce(httpContext, outcome);

        var id = ResponseTranslator.NewLegacyCompletionId();
        var created = ResponseTranslator.UnixNow();

        if (outcome.Stream is { } chunks)
        {
            var includeUsage = request.StreamOptions?.IncludeUsage ?? false;
            return new OpenAiStreamingResult(
                chunks,
                new CompletionStreamFormatter(id, created, model, includeUsage),
                logger);
        }

        var ollama = ResponseTranslator.ParseGenerate(outcome.ResponseJson ?? "{}");
        if (ollama is null)
        {
            return Error(new OpenAiRequestException(
                "node returned an unreadable response",
                StatusCodes.Status502BadGateway,
                OpenAiErrorTypes.ApiError));
        }

        return Results.Json(
            ResponseTranslator.ToCompletion(ollama, id, created, model),
            JsonOptions);
    }

    private static async Task<IResult> HandleEmbeddingsAsync(
        HttpContext httpContext,
        IEmbeddingDispatcher embeddings,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.OpenAi.Embeddings");
        metrics.RecordOpenAiRequest();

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

        // The Python SDK asks for base64 unless told otherwise, so this branch is the
        // common one rather than the exotic one.
        var base64 = string.Equals(request.EncodingFormat, "base64", StringComparison.OrdinalIgnoreCase);

        var outcome = await EmbedEdge.RunAsync(httpContext, ollamaJson, request.Model, embeddings, logger, cancellationToken);

        if (!outcome.Answered)
        {
            // Phase 167: the limits and the fleet's "not now" in the envelope a chat's take (DispatchError); the rest as before.
            return outcome.Ending is EmbedEdge.Ending.Failed
                ? Error(new OpenAiRequestException(outcome.Message!))
                : DispatchError(httpContext, InferenceCore.DispatchOutcome.Failure(outcome.Status, outcome.Message!, outcome.RetryAfterSeconds));
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(outcome.ResponseJson!, JsonOptions);

        if (ollama is null || ollama.Embeddings.Count == 0)
        {
            return Error(new OpenAiRequestException(
                "embed response had no vectors",
                StatusCodes.Status502BadGateway,
                OpenAiErrorTypes.ApiError));
        }

        return Results.Json(
            ResponseTranslator.ToEmbeddings(ollama, request.Model!, base64),
            JsonOptions);
    }

    private static IResult HandleListModels(HttpContext httpContext, INodeRegistry registry, IServiceProvider services, Metrics metrics)
    {
        // Phase 170 D1: google-genai 3.x lists at /v1/models, and its key header says which dialect is asking.
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Gemini.GenerateContentTranslator.KeyHeader))
        {
            return Endpoints.GeminiEndpoints.ListModels(httpContext, registry, services, metrics);
        }

        var providers = services.GetService<IProviderRegistry>();

        // Phase 168: two dialects share this path, and the header every Anthropic SDK sends says which one is asking.
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Anthropic.AnthropicErrors.VersionHeader))
        {
            metrics.RecordAnthropicRequest();
            return Results.Text(
                InferHub.Shared.Anthropic.MessagesTranslator.ToModelList(
                    ModelDiscovery.Merge(registry, providers, services.GetService<Cluster.ClusterPeers>(), services.GetService<ModelNames>()).Select(model => model.Name)),
                "application/json");
        }

        metrics.RecordOpenAiRequest();

        var created = ResponseTranslator.UnixNow();
        var capabilities = CapabilitiesByModel(registry);
        var models = ModelDiscovery.Merge(registry, providers, services.GetService<Cluster.ClusterPeers>(), services.GetService<ModelNames>())
            .Select(model => new OpenAiModel(
                model.Name,
                created,
                // Phase 138 D4: a community group says so where a client looks first — it needs X-InferHub-Community: accept.
                // Phase 175 D1: so does a model only community nodes hold.
                registry is NodeRegistry known && (known.IsCommunityGroup?.Invoke(model.Name) == true || known.HeldOnlyByCommunity(model.Name)) ? "inferhub-community" : "inferhub",
                CapabilitiesOf(registry, providers, capabilities, model.Name, services.GetService<ModelNames>())))
            .ToList();

        // Phase 104: a picture, voice or transcript model only a cloud provider serves is listed with
        // the kinds it claims — a client can call it, so it can see it (65 D5's rule). A name the fleet
        // or a chat provider already lists keeps that entry. /api/tags is untouched: it is Ollama's
        // list of language models.
        if (services.GetService<MediaProviders>() is { Catalog.IsEmpty: false } media)
        {
            var listed = models.Select(model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            models.AddRange(media.Catalog.Routes
                .GroupBy(route => route.LocalModel, StringComparer.OrdinalIgnoreCase)
                .Where(group => !listed.Contains(group.Key))
                .Select(group => new OpenAiModel(
                    group.Key,
                    created,
                    "inferhub",
                    group.Select(route => route.Capability).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray())));

            models.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        }

        return Results.Json(new ModelList(models), JsonOptions);
    }

    private static IResult HandleGetModel(HttpContext httpContext, string id, INodeRegistry registry, IServiceProvider services, Metrics metrics)
    {
        if (httpContext.Request.Headers.ContainsKey(InferHub.Shared.Gemini.GenerateContentTranslator.KeyHeader))
        {
            return Endpoints.GeminiEndpoints.GetModel(id, registry, services, metrics);
        }

        metrics.RecordOpenAiRequest();

        var providers = services.GetService<IProviderRegistry>();
        var all = ModelDiscovery.Merge(registry, providers, services.GetService<Cluster.ClusterPeers>(), services.GetService<ModelNames>());
        var listed = ModelNames.AsListed(registry, id, services.GetService<Cluster.ClusterPeers>());
        var match = all.FirstOrDefault(model => string.Equals(model.Name, id, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(model => string.Equals(model.Name, listed, StringComparison.OrdinalIgnoreCase));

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
                // Phase 185: found under its other spelling, it answers to the one asked for, as a chat's body does (171 D5).
                string.Equals(match.Name, id, StringComparison.OrdinalIgnoreCase) ? match.Name : id,
                ResponseTranslator.UnixNow(),
                "inferhub",
                CapabilitiesOf(registry, providers, CapabilitiesByModel(registry), match.Name, services.GetService<ModelNames>())),
            JsonOptions);
    }

    /// <summary>
    /// The fleet's answer where the fleet holds the model, and <c>["chat"]</c> where only a provider
    /// does (65 D5) — which is exactly what a provider-served request can be. Listing <c>embed</c>
    /// there would be a promise the hub answers with a 404.
    /// </summary>
    internal static IReadOnlyList<string>? CapabilitiesOf(
        INodeRegistry registry,
        IProviderRegistry? providers,
        ILookup<string, string> lookup,
        string model,
        ModelNames? names = null)
    {
        // Phase 171: an alias can do what the model behind it can.
        model = names?.StandsFor(model) ?? model;

        return ModelDiscovery.IsProviderOnly(registry, providers, model)
            ? ModelDiscovery.ProviderCapabilities
            : Capabilities(lookup, model);
    }

    /// <summary>
    /// Model → the kinds of work the fleet will actually do with it (phase 40). The registry
    /// reports capability → models, which is the shape routing wants; a client asking about one
    /// model wants the inverse, and inverting it here keeps the registry's answer single-purpose.
    /// </summary>
    internal static ILookup<string, string> CapabilitiesByModel(INodeRegistry registry)
        => registry
            .CapabilitySummary()
            .SelectMany(summary => summary.Models.Select(model => (Model: model, summary.Capability)))
            .ToLookup(pair => pair.Model, pair => pair.Capability, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string>? Capabilities(ILookup<string, string> lookup, string model)
    {
        var kinds = lookup[model].OrderBy(capability => capability, StringComparer.OrdinalIgnoreCase).ToArray();

        // Null, not an empty array: the field is omitted entirely for a model nothing can serve,
        // so a client that has never heard of it sees exactly the object it always saw.
        return kinds.Length == 0 ? null : kinds;
    }

    /// <summary>
    /// Wiring, not new machinery: the same pipeline the Ollama surface uses, driven by the
    /// same header. An OpenAI client sets it once via <c>default_headers</c> and gets RAG.
    /// </summary>
    internal static async Task<(string RawJson, string? Sources)> ApplyRetrievalAsync(
        HttpContext httpContext,
        string ollamaJson,
        ChatRequest ollamaRequest,
        CancellationToken cancellationToken)
    {
        if (!InferenceEndpoints.TryReadRetrievalHeader(httpContext, out var retrieval))
        {
            return (ollamaJson, null);
        }

        var pipeline = httpContext.RequestServices.GetService<RetrievalPipeline>()
            ?? throw new RetrievalUnavailableException("vector store is disabled; retrieval header cannot be honoured");

        var outcome = await pipeline.AugmentChatAsync(ollamaJson, ollamaRequest, retrieval, cancellationToken);

        if (!outcome.WasAugmented)
        {
            return (ollamaJson, null);
        }

        return (outcome.RawJson, JsonSerializer.Serialize(outcome.Sources, JsonOptions));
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
            return JsonSerializer.Deserialize<T>(body, JsonOptions)
                ?? throw new OpenAiRequestException("request body is required");
        }
        catch (JsonException ex)
        {
            throw new OpenAiRequestException($"invalid JSON: {ex.Message}");
        }
    }

    // Accepted-and-ignored is a contract too: say so once, at debug, rather than let a
    // caller believe logprobs did something.
    private static void LogIgnoredFields(
        Dictionary<string, JsonElement>? extras,
        string? user,
        ILogger logger)
    {
        if (!logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var ignored = new List<string>();

        if (user is not null)
        {
            ignored.Add("user");
        }

        if (extras is not null)
        {
            ignored.AddRange(extras.Keys);
        }

        if (ignored.Count > 0)
        {
            logger.LogDebug("Ignoring unsupported OpenAI fields: {Fields}", string.Join(", ", ignored));
        }
    }

    internal static IResult DispatchError(HttpContext httpContext, InferenceCore.DispatchOutcome outcome)
    {
        var status = outcome.ErrorStatus!.Value;
        var message = outcome.ErrorMessage!;

        if (outcome.RetryAfterSeconds is { } retryAfter)
        {
            httpContext.Response.Headers.RetryAfter = retryAfter.ToString();
        }

        var (type, code, param) = status switch
        {
            StatusCodes.Status404NotFound => (OpenAiErrorTypes.NotFound, "model_not_found", "model"),
            StatusCodes.Status400BadRequest => (OpenAiErrorTypes.InvalidRequest, null, "model"),
            // The two phase-25 rejections, in the vocabulary an OpenAI SDK retries on.
            StatusCodes.Status429TooManyRequests => (OpenAiErrorTypes.RateLimit, "rate_limit_exceeded", (string?)null),
            StatusCodes.Status402PaymentRequired => (OpenAiErrorTypes.RateLimit, "insufficient_quota", (string?)null),
            _ => (OpenAiErrorTypes.ApiError, (string?)null, (string?)null)
        };

        return Error(new OpenAiRequestException(message, status, type, param, code));
    }

    internal static IResult Error(OpenAiRequestException ex)
    {
        return Results.Json(
            OpenAiErrorEnvelope.Create(ex.Message, ex.Type, ex.Code, ex.Param),
            JsonOptions,
            statusCode: ex.StatusCode);
    }
}
