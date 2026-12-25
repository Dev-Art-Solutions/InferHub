using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.OpenAi;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Anthropic;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using Microsoft.AspNetCore.Http.Features;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Anthropic's Messages API at the edge (phase 168). The three moves of <see cref="OpenAiEndpoints"/> in a third
/// dialect: translate into an Ollama body, hand it to <see cref="InferenceCore"/>, render the outcome. Admission,
/// routing, failover, retrieval and metering are that path's, unchanged (21 D3).
/// </summary>
public static class MessagesEndpoints
{
    public const string Path = "/v1/messages";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapMessagesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleMessagesAsync);
        app.MapPost(Path + "/count_tokens", CountTokens);
        return app;
    }

    private static async Task<IResult> HandleMessagesAsync(
        HttpContext httpContext,
        Services.IRouter router,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Coordinator.Anthropic.Messages");
        metrics.RecordAnthropicRequest();

        MessagesTranslator.Call call;

        try
        {
            using var reader = new StreamReader(httpContext.Request.Body);
            call = MessagesTranslator.ToOllamaChat(await reader.ReadToEndAsync(cancellationToken));
        }
        catch (AnthropicRequestException ex)
        {
            return Error(ex.Message, ex.StatusCode);
        }

        var ollamaJson = call.OllamaJson;
        var ollamaRequest = JsonSerializer.Deserialize<ChatRequest>(ollamaJson, JsonOptions)!;

        // Derived from the translated body, so the same conversation lands on the same node whichever dialect asked.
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
            logger.LogWarning(ex, "Retrieval unavailable for a /v1/messages request");
            return Error(ex.Message, StatusCodes.Status424FailedDependency);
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
            if (outcome.RetryAfterSeconds is { } retryAfter)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString();
            }

            return Error(outcome.ErrorMessage!, outcome.ErrorStatus!.Value);
        }

        InferenceCore.Announce(httpContext, outcome);

        var id = MessagesTranslator.NewMessageId();

        if (outcome.Stream is { } chunks)
        {
            return new MessagesStreamingResult(chunks, new MessagesStream(id, call.Model, call.Thinking), logger);
        }

        var ollama = ResponseTranslator.ParseChat(outcome.ResponseJson ?? "{}");

        return ollama is null
            ? Error("node returned an unreadable response", StatusCodes.Status502BadGateway)
            : Results.Text(MessagesTranslator.ToMessage(ollama, id, call.Model, call.Thinking), "application/json");
    }

    /// <summary>
    /// Refused, not estimated. The hub holds no tokenizer for the models its nodes run, and a count made of
    /// characters would be believed by the client that trims its context to it.
    /// </summary>
    private static IResult CountTokens()
        => Error(AnthropicErrors.NoTokenCount, StatusCodes.Status501NotImplemented);

    internal static IResult Error(string message, int status)
        => Results.Text(AnthropicErrors.Envelope(message, status), "application/json", statusCode: status);
}

/// <summary>
/// <see cref="OpenAiStreamingResult"/> in Anthropic's framing: named events, no <c>[DONE]</c>, and an <c>error</c>
/// event for a stream that ends badly. The frames are <see cref="MessagesStream"/>'s; what is here writes and flushes.
/// </summary>
internal sealed class MessagesStreamingResult(
    ChannelReader<InferenceChunk> chunks,
    MessagesStream stream,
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
                    logger.LogWarning("Node failed the streamed job ({Status}); answering the Anthropic client with the error", status);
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
            logger.LogWarning(ex, "Node dropped mid-stream; ending the Anthropic stream with an error event");
            await FailAsync(httpContext, "the node serving this answer disconnected before it finished", StatusCodes.Status502BadGateway);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Stream timed out; ending the Anthropic stream with an error event");
            await FailAsync(httpContext, "the answer timed out before it finished", StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task FailAsync(HttpContext httpContext, string message, int status)
    {
        try
        {
            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = status;
                httpContext.Response.ContentType = "application/json";
                await httpContext.Response.WriteAsync(AnthropicErrors.Envelope(message, status), httpContext.RequestAborted);
                return;
            }

            await httpContext.Response.WriteAsync(MessagesStream.ErrorFrame(message, status), httpContext.RequestAborted);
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
            httpContext.Response.ContentType = MessagesStream.ContentType;
            httpContext.Response.Headers.CacheControl = "no-cache";
        }

        await httpContext.Response.WriteAsync(frame, httpContext.RequestAborted);
        await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
    }
}
