using InferHub.Shared.Contracts;
using InferHub.Shared.OpenAi;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace InferHub.Node.LocalApi;

/// <summary>
/// OpenAI's Responses API, served by the node itself (phase 169). The translation and every frame are
/// <c>InferHub.Shared</c>'s, the same ones the hub uses; what is here runs the job and writes (37 D6).
/// </summary>
internal static class LocalResponsesEndpoints
{
    public const string Path = "/v1/responses";

    public static IEndpointRouteBuilder MapLocalResponsesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleResponsesAsync);
        app.MapPost(Path + "/input_tokens", CountTokens);
        app.MapGet(Path + "/{id}", NotKept);
        app.MapDelete(Path + "/{id}", NotKept);
        app.MapGet(Path + "/{id}/input_items", NotKept);
        app.MapPost(Path + "/{id}/cancel", NotKept);
        return app;
    }

    private static async Task<IResult> HandleResponsesAsync(
        HttpContext httpContext,
        InferenceExecutor executor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("InferHub.Node.LocalApi.Responses");

        if (LocalOpenAiEndpoints.CapabilityRefusal(httpContext, CapabilityKinds.Chat) is { } refused)
        {
            return refused;
        }

        ResponsesTranslator.Call call;

        try
        {
            using var reader = new StreamReader(httpContext.Request.Body);
            call = ResponsesTranslator.ToOllamaChat(await reader.ReadToEndAsync(cancellationToken));
        }
        catch (OpenAiRequestException ex)
        {
            return LocalOpenAiEndpoints.Error(ex);
        }

        // D6: what the model was not shown, said on every answer, refusals after this point included.
        if (call.Withheld.Count > 0)
        {
            httpContext.Response.Headers[ResponsesTranslator.WithheldHeader] = string.Join(",", call.Withheld);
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
            return LocalOpenAiEndpoints.Error(new OpenAiRequestException(
                LocalApiEndpoints.RetrievalRefusal, StatusCodes.Status501NotImplemented, OpenAiErrorTypes.ApiError, code: "retrieval_unavailable"));
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return LocalOpenAiEndpoints.Error(new OpenAiRequestException(
                ex.Message, RetrievalRefusedException.Status, OpenAiErrorTypes.InvalidRequest, code: ex.Code));
        }
        catch (RetrievalUnavailableException ex)
        {
            return LocalOpenAiEndpoints.Error(new OpenAiRequestException(
                ex.Message, StatusCodes.Status424FailedDependency, OpenAiErrorTypes.ApiError, code: "retrieval_unavailable"));
        }

        httpContext.Response.Headers[LocalApiEndpoints.ServedByHeader] = LocalApiEndpoints.ServedBySolo;

        return await LocalApiEndpoints.WithSlotAsync(
            httpContext,
            httpContext.RequestServices.GetService<LocalConcurrencyGate>(),
            async () =>
            {
                var id = ResponsesTranslator.NewResponseId();
                var createdAt = ResponseTranslator.UnixNow();
                var job = await LocalModelNames.JobAsync(httpContext, "chat", ollamaJson, cancellationToken);

                if (call.Stream)
                {
                    return new LocalResponsesStreamResult(
                        job.StreamAsync(executor, cancellationToken),
                        new ResponsesStream(id, createdAt, call),
                        logger);
                }

                var result = await job.RunAsync(executor, cancellationToken);

                if (!result.Success)
                {
                    return LocalOpenAiEndpoints.JobError(result);
                }

                var ollama = ResponseTranslator.ParseChat(result.ResponseJson ?? "{}");

                return ollama is null
                    ? LocalOpenAiEndpoints.Error(new OpenAiRequestException(
                        "backend returned an unreadable response", StatusCodes.Status502BadGateway, OpenAiErrorTypes.ApiError))
                    : Results.Text(ResponsesTranslator.ToResponse(ollama, id, createdAt, call), "application/json");
            },
            LocalOpenAiEndpoints.Saturated,
            cancellationToken);
    }

    private static IResult CountTokens()
        => LocalOpenAiEndpoints.Error(new OpenAiRequestException(
            ResponsesTranslator.NoTokenCount, StatusCodes.Status501NotImplemented, OpenAiErrorTypes.ApiError, code: "not_supported"));

    private static IResult NotKept()
        => LocalOpenAiEndpoints.Error(new OpenAiRequestException(
            ResponsesTranslator.NothingKept, StatusCodes.Status404NotFound, OpenAiErrorTypes.NotFound, code: "response_not_found"));

    private sealed class LocalResponsesStreamResult(
        IAsyncEnumerable<InferenceChunk> chunks,
        ResponsesStream stream,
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
                                httpContext.Response.ContentType = ResponsesStream.ContentType;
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
                    logger.LogWarning(ex, "Backend failed while streaming a /v1/responses answer");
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
    }
}
