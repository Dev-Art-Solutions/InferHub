using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using Microsoft.AspNetCore.Http.Features;

namespace InferHub.Coordinator.OpenAi;

/// <summary>
/// OpenAI's Responses API at the edge (phase 169). <see cref="OpenAiEndpoints"/>' three moves for the API's newer
/// surface: translate into an Ollama body, hand it to <see cref="InferenceCore"/>, render the outcome. Admission,
/// routing, failover, retrieval and metering are a chat's, unchanged (21 D3), and so is the error vocabulary (D5).
/// </summary>
public static class ResponsesEndpoints
{
    public const string Path = "/v1/responses";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapResponsesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleResponsesAsync);
        app.MapPost(Path + "/input_tokens", CountTokens);

        // Fetch, delete, cancel, list the input: each needs a kept response, and nothing is kept (D2).
        app.MapGet(Path + "/{id}", NotKept);
        app.MapDelete(Path + "/{id}", NotKept);
        app.MapGet(Path + "/{id}/input_items", NotKept);
        app.MapPost(Path + "/{id}/cancel", NotKept);
        return app;
    }

    private static async Task<IResult> HandleResponsesAsync(
        HttpContext httpContext,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.OpenAi.Responses");

        // The OpenAI dialect, so the OpenAI counter: how many requests arrived over /v1, whichever of its surfaces.
        metrics.RecordOpenAiRequest();

        ResponsesTranslator.Call call;

        try
        {
            using var reader = new StreamReader(httpContext.Request.Body);
            call = ResponsesTranslator.ToOllamaChat(await reader.ReadToEndAsync(cancellationToken));
        }
        catch (OpenAiRequestException ex)
        {
            return OpenAiEndpoints.Error(ex);
        }

        // D6: what the model was not shown, said on every answer, refusals after this point included.
        if (call.Withheld.Count > 0)
        {
            httpContext.Response.Headers[ResponsesTranslator.WithheldHeader] = string.Join(",", call.Withheld);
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
            return OpenAiEndpoints.Error(new OpenAiRequestException(
                ex.Message, StatusCodes.Status404NotFound, OpenAiErrorTypes.NotFound, code: "collection_not_found"));
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return OpenAiEndpoints.Error(new OpenAiRequestException(
                ex.Message, RetrievalRefusedException.Status, OpenAiErrorTypes.InvalidRequest, code: ex.Code));
        }
        catch (RetrievalUnavailableException ex)
        {
            logger.LogWarning(ex, "Retrieval unavailable for a /v1/responses request");
            return OpenAiEndpoints.Error(new OpenAiRequestException(
                ex.Message, StatusCodes.Status424FailedDependency, OpenAiErrorTypes.ApiError, code: "retrieval_unavailable"));
        }

        var outcome = await InferenceCore.DispatchAsync(
            "chat",
            ollamaJson,
            call.Model,
            call.Stream,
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
            return OpenAiEndpoints.DispatchError(httpContext, outcome);
        }

        InferenceCore.Announce(httpContext, outcome);

        var id = ResponsesTranslator.NewResponseId();
        var createdAt = ResponseTranslator.UnixNow();

        if (outcome.Stream is { } chunks)
        {
            return new ResponsesStreamingResult(chunks, new ResponsesStream(id, createdAt, call), logger);
        }

        var ollama = ResponseTranslator.ParseChat(outcome.ResponseJson ?? "{}");

        return ollama is null
            ? OpenAiEndpoints.Error(new OpenAiRequestException(
                "node returned an unreadable response", StatusCodes.Status502BadGateway, OpenAiErrorTypes.ApiError))
            : Results.Text(ResponsesTranslator.ToResponse(ollama, id, createdAt, call), "application/json");
    }

    /// <summary>Refused, not estimated — 168 D6's reason in this dialect.</summary>
    private static IResult CountTokens()
        => OpenAiEndpoints.Error(new OpenAiRequestException(
            ResponsesTranslator.NoTokenCount, StatusCodes.Status501NotImplemented, OpenAiErrorTypes.ApiError, code: "not_supported"));

    private static IResult NotKept()
        => OpenAiEndpoints.Error(new OpenAiRequestException(
            ResponsesTranslator.NothingKept, StatusCodes.Status404NotFound, OpenAiErrorTypes.NotFound, code: "response_not_found"));
}

/// <summary>
/// <see cref="OpenAiStreamingResult"/> for the Responses API's typed events: no <c>[DONE]</c>, and
/// <c>response.failed</c> for a stream that ends badly. The frames are <see cref="ResponsesStream"/>'s.
/// </summary>
internal sealed class ResponsesStreamingResult(
    ChannelReader<InferenceChunk> chunks,
    ResponsesStream stream,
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
                    logger.LogWarning("Node failed the streamed job ({Status}); answering the Responses client with the error", status);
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
            logger.LogWarning(ex, "Node dropped mid-stream; ending the Responses stream with response.failed");
            await FailAsync(httpContext, "the node serving this answer disconnected before it finished", StatusCodes.Status502BadGateway);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Stream timed out; ending the Responses stream with response.failed");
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
                await httpContext.Response.WriteAsJsonAsync(
                    OpenAiErrorEnvelope.Create(message, status < 500 ? OpenAiErrorTypes.InvalidRequest : OpenAiErrorTypes.ApiError),
                    httpContext.RequestAborted);
                return;
            }

            foreach (var frame in stream.Failed(message))
            {
                await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
            }

            await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WriteAsync(HttpContext httpContext, string frame)
    {
        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.ContentType = ResponsesStream.ContentType;
            httpContext.Response.Headers.CacheControl = "no-cache";
        }

        await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
        await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
    }
}
