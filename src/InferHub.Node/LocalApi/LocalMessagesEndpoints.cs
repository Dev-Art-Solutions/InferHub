using InferHub.Shared.Anthropic;
using InferHub.Shared.Contracts;
using InferHub.Shared.OpenAi;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Anthropic's Messages API, served by the node itself (phase 168). The translation and every frame are
/// <c>InferHub.Shared</c>'s, the same ones the hub uses; what is here runs the job and writes.
/// </summary>
internal static class LocalMessagesEndpoints
{
    public const string Path = "/v1/messages";

    public static IEndpointRouteBuilder MapLocalMessagesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleMessagesAsync);
        app.MapPost(Path + "/count_tokens", CountTokens);
        return app;
    }

    private static async Task<IResult> HandleMessagesAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Node.LocalApi.Messages");

        if (LocalApiEndpoints.BackendCannot(httpContext, CapabilityKinds.Chat, out var unsupported))
        {
            return Error(unsupported, StatusCodes.Status501NotImplemented);
        }

        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.Chat, out var refusal))
        {
            return Error(refusal, StatusCodes.Status503ServiceUnavailable);
        }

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
                var id = MessagesTranslator.NewMessageId();
                var job = await LocalModelNames.JobAsync(httpContext, "chat", ollamaJson, cancellationToken);

                if (call.Stream)
                {
                    return new LocalMessagesStreamResult(
                        job.StreamAsync(executor, cancellationToken),
                        new MessagesStream(id, call.Model, call.Thinking),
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
                    : Results.Text(MessagesTranslator.ToMessage(ollama, id, call.Model, call.Thinking), "application/json");
            },
            (retryAfterSeconds, reason) => Error($"node is {reason}; retry in {retryAfterSeconds}s", StatusCodes.Status503ServiceUnavailable),
            cancellationToken);
    }

    /// <summary>Refused, not estimated — the hub's sentence, for the hub's reason.</summary>
    private static IResult CountTokens()
        => Error(AnthropicErrors.NoTokenCount, StatusCodes.Status501NotImplemented);

    internal static IResult Error(string message, int status)
        => Results.Text(AnthropicErrors.Envelope(message, status), "application/json", statusCode: status);

    private sealed class LocalMessagesStreamResult(
        IAsyncEnumerable<InferenceChunk> chunks,
        MessagesStream stream,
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
                                httpContext.Response.ContentType = MessagesStream.ContentType;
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
                    logger.LogWarning(ex, "Backend failed while streaming a /v1/messages answer");
                    await FailAsync(httpContext, NodeErrorText.Readable(ex.Message), StatusCodes.Status502BadGateway);
                }
            }
            finally
            {
                slot?.Dispose();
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
    }
}
