using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.OpenAi;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Gemini;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using Microsoft.AspNetCore.Http.Features;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Google's Gemini API at the edge (phase 170). The three moves of <see cref="MessagesEndpoints"/> in a fourth dialect:
/// translate into an Ollama body, hand it to <see cref="InferenceCore"/> (or <see cref="EmbedEdge"/>), render the outcome.
/// Admission, routing, failover, retrieval and metering are that path's, unchanged (21 D3).
/// </summary>
public static class GeminiEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapGeminiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(GenerateContentTranslator.ModelsPath, ListModels);
        app.MapGet(GenerateContentTranslator.ModelsPath + "/{**rest}", GetModel);
        app.MapPost(GenerateContentTranslator.ModelsPath + "/{**rest}", HandleAsync);

        // D1: the same methods under v1, where google-genai 3.x calls. The GETs there are OpenAI's, which hand over to the two
        // below when the request carries x-goog-api-key.
        app.MapPost(GenerateContentTranslator.V1ModelsPath + "/{**rest}", HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        string rest,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        IEmbeddingDispatcher embeddings,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.Gemini");
        metrics.RecordGeminiRequest();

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
                "generateContent" => await GenerateAsync(httpContext, body, model, stream: false, router, dispatcher, providers, metrics, logger, cancellationToken),
                "streamGenerateContent" => await GenerateAsync(httpContext, body, model, stream: true, router, dispatcher, providers, metrics, logger, cancellationToken),
                "embedContent" => await EmbedAsync(httpContext, body, model, batch: false, embeddings, logger, cancellationToken),
                "batchEmbedContents" => await EmbedAsync(httpContext, body, model, batch: true, embeddings, logger, cancellationToken),
                // D6: refused, not estimated — 168's reason.
                "countTokens" => Error(GenerateContentTranslator.NoTokenCount, StatusCodes.Status501NotImplemented),
                _ => Error($"method not found: POST {GenerateContentTranslator.ModelsPath}/{rest}", StatusCodes.Status404NotFound)
            };
        }
        catch (GeminiRequestException ex)
        {
            return Error(ex.Message, ex.StatusCode);
        }
    }

    private static async Task<IResult> GenerateAsync(
        HttpContext httpContext,
        string body,
        string model,
        bool stream,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var call = GenerateContentTranslator.ToOllamaChat(body, model, stream);

        // D5: what the model was not shown, said on every answer, refusals after this point included.
        if (call.Withheld.Count > 0)
        {
            httpContext.Response.Headers[GenerateContentTranslator.WithheldHeader] = string.Join(",", call.Withheld);
        }

        var ollamaJson = call.OllamaJson;
        var ollamaRequest = JsonSerializer.Deserialize<ChatRequest>(ollamaJson, JsonOptions)!;

        // From the translated body, so the same conversation lands on the same node whichever dialect asked.
        var conversationKey = InferenceEndpoints.ResolveConversationKey(httpContext.Request, ollamaRequest);

        try
        {
            (ollamaJson, var sources) = await OpenAiEndpoints.ApplyRetrievalAsync(httpContext, ollamaJson, ollamaRequest, cancellationToken);

            if (sources is not null)
            {
                httpContext.Response.Headers[InferenceEndpoints.SourcesHeader] = sources;
            }
        }
        catch (CollectionNotVisibleException ex)
        {
            return Error(ex.Message, StatusCodes.Status404NotFound);
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Error(ex.Message, RetrievalRefusedException.Status);
        }
        catch (RetrievalUnavailableException ex)
        {
            logger.LogWarning(ex, "Retrieval unavailable for a Gemini request");
            return Error(ex.Message, StatusCodes.Status424FailedDependency);
        }

        var outcome = await InferenceCore.DispatchAsync(
            "chat",
            ollamaJson,
            call.Model,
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
            ProviderSteer.From(httpContext.Request));

        if (outcome.IsError)
        {
            if (outcome.RetryAfterSeconds is { } retryAfter)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString();
            }

            return Error(outcome.ErrorMessage!, outcome.ErrorStatus!.Value);
        }

        InferenceCore.Announce(httpContext, outcome);

        var id = GenerateContentTranslator.NewResponseId();

        if (outcome.Stream is { } chunks)
        {
            var sse = string.Equals(httpContext.Request.Query["alt"], "sse", StringComparison.OrdinalIgnoreCase);
            return new GeminiStreamingResult(chunks, new GenerateContentStream(id, call.Model, call.Thinking, sse), logger);
        }

        var ollama = ResponseTranslator.ParseChat(outcome.ResponseJson ?? "{}");

        return ollama is null
            ? Error("node returned an unreadable response", StatusCodes.Status502BadGateway)
            : Results.Text(GenerateContentTranslator.ToResponse(ollama, id, call.Model, call.Thinking), "application/json");
    }

    /// <summary>D7: through phase 167's door, like every embedding a client asks for.</summary>
    private static async Task<IResult> EmbedAsync(
        HttpContext httpContext,
        string body,
        string model,
        bool batch,
        IEmbeddingDispatcher embeddings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var call = GenerateContentTranslator.ToOllamaEmbed(body, model, batch);
        var outcome = await EmbedEdge.RunAsync(httpContext, call.OllamaJson, model, embeddings, logger, cancellationToken);

        if (!outcome.Answered)
        {
            if (outcome.RetryAfterSeconds is { } retryAfter)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString();
            }

            return Error(outcome.Message!, outcome.Status);
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(outcome.ResponseJson!, JsonOptions);

        if (ollama is null || ollama.Embeddings.Count != call.Count)
        {
            return Error("the node's answer did not carry a vector for every content", StatusCodes.Status502BadGateway);
        }

        return Results.Text(GenerateContentTranslator.ToEmbedResponse(ollama, batch), "application/json");
    }

    internal static IResult ListModels(HttpContext httpContext, INodeRegistry registry, IServiceProvider services, Metrics metrics)
    {
        metrics.RecordGeminiRequest();
        return Results.Text(GenerateContentTranslator.ToModelList(Catalogue(registry, services)), "application/json");
    }

    internal static IResult GetModel(string rest, INodeRegistry registry, IServiceProvider services, Metrics metrics)
    {
        metrics.RecordGeminiRequest();

        var (name, method) = GenerateContentTranslator.SplitPath(rest);

        if (method is not null)
        {
            return Error($"method not found: GET {GenerateContentTranslator.ModelsPath}/{rest}; it is a POST", StatusCodes.Status404NotFound);
        }

        // Phase 185: the name asked for, then the spelling a node lists it under; the answer is under the name asked for.
        var listed = ModelNames.AsListed(registry, name, services.GetService<Cluster.ClusterPeers>());

        foreach (var wanted in new[] { name, listed }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (model, capabilities) in Catalogue(registry, services))
            {
                if (string.Equals(model, wanted, StringComparison.OrdinalIgnoreCase)
                    && GenerateContentTranslator.MethodsFor(capabilities) is { Count: > 0 } methods)
                {
                    var shown = string.Equals(model, name, StringComparison.OrdinalIgnoreCase) ? model : name;
                    return Results.Text(GenerateContentTranslator.ToModel(shown, methods).ToJsonString(JsonOptions), "application/json");
                }
            }
        }

        return Error($"models/{name} is not found", StatusCodes.Status404NotFound);
    }

    /// <summary>D8: the catalogue <c>/v1/models</c> lists, with the kinds the fleet declares for each name.</summary>
    private static IEnumerable<(string, IReadOnlyList<string>?)> Catalogue(INodeRegistry registry, IServiceProvider services)
    {
        var providers = services.GetService<IProviderRegistry>();
        var lookup = OpenAiEndpoints.CapabilitiesByModel(registry);

        return ModelDiscovery.Merge(registry, providers, services.GetService<Cluster.ClusterPeers>(), services.GetService<ModelNames>())
            .Select(model => (model.Name, OpenAiEndpoints.CapabilitiesOf(registry, providers, lookup, model.Name, services.GetService<ModelNames>())));
    }

    internal static IResult Error(string message, int status)
        => Results.Text(GoogleErrors.Envelope(message, status), "application/json", statusCode: status);
}

/// <summary>
/// <see cref="MessagesStreamingResult"/> in Google's framing: each piece a whole response, an error piece for a stream that
/// ends badly. The frames are <see cref="GenerateContentStream"/>'s; what is here writes and flushes.
/// </summary>
internal sealed class GeminiStreamingResult(
    ChannelReader<InferenceChunk> chunks,
    GenerateContentStream stream,
    ILogger logger) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            await foreach (var chunk in chunks.ReadAllAsync(httpContext.RequestAborted))
            {
                // A node's failed-job chunk is a refusal, not an empty answer (93).
                if (chunk.Done && OpenAiSse.TryReadFailure(chunk.ResponseJson, out var failure, out var status))
                {
                    logger.LogWarning("Node failed the streamed job ({Status}); answering the Gemini client with the error", status);
                    await FailAsync(httpContext, failure, status);
                    return;
                }

                foreach (var frame in stream.Frames(chunk.ResponseJson))
                {
                    await WriteAsync(httpContext, frame);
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
        catch (NodeDisconnectedException ex)
        {
            logger.LogWarning(ex, "Node dropped mid-stream; ending the Gemini stream with an error piece");
            await FailAsync(httpContext, "the node serving this answer disconnected before it finished", StatusCodes.Status502BadGateway);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Stream timed out; ending the Gemini stream with an error piece");
            await FailAsync(httpContext, "the answer timed out before it finished", StatusCodes.Status504GatewayTimeout);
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

    private async Task WriteAsync(HttpContext httpContext, string frame)
    {
        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.ContentType = stream.ContentType;
            httpContext.Response.Headers.CacheControl = "no-cache";
        }

        await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
        await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
    }
}
