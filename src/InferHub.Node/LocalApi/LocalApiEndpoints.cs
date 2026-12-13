using System.Text.Json;
using InferHub.Node.Configuration;
using InferHub.Node.Retrieval;
using InferHub.Shared.Contracts;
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
/// Solo mode's composition point (phase 37): the coordinator's client-facing surface, served by the
/// node itself.
/// </summary>
/// <remarks>
/// <para>
/// The design in one line: <strong>this is the hub's formatting layer sitting directly on the
/// node's executor, with the routing layer removed.</strong> The hub translates a request, admits
/// it, routes it, queues it, dispatches it over SignalR and formats what comes back; solo does the
/// first and the last and skips the middle, because there is nothing to route to. Both ends were
/// already shared code — the translators live in <c>InferHub.Shared/OpenAi/</c> (phase-22 D1) and
/// <see cref="InferenceExecutor"/> already consumes an Ollama-shaped job, which is only true
/// because design rule 6 made the mesh's internal protocol Ollama JSON from the start.
/// </para>
/// <para>
/// <strong>Do not grow routing, admission, queueing or failover here.</strong> If solo mode ever
/// needs one of those it has stopped being solo, and the answer is a coordinator.
/// </para>
/// </remarks>
public static class LocalApiEndpoints
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Set on every response, so a client can tell which shape answered it.</summary>
    internal const string ServedByHeader = "X-InferHub-Served-By";

    internal const string ServedBySolo = "node-solo";

    public static WebApplication MapInferHubLocalApi(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<LocalApiOptions>>().Value;
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("InferHub.Node.LocalApi");

        logger.LogInformation(
            "Solo mode: serving the InferHub client API on {Urls} ({Auth}).",
            options.Urls,
            DescribeAuth(options));

        if (options.AllowAnonymous && !options.BindsLoopbackOnly())
        {
            // Consented to in config, and said out loud on every boot. A dangerous configuration
            // that is silent after the first day is a dangerous configuration nobody remembers.
            logger.LogWarning(
                "{Key} is on and {UrlKey} is not loopback: anyone who can reach {Urls} can spend GPU time on this machine.",
                $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.AllowAnonymous)}",
                $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Urls)}",
                options.Urls);
        }

        app.UseMiddleware<LocalApiAuthMiddleware>();

        app.MapLocalStatusEndpoints();

        // Phase 112: the control API, behind its own token (112 D1). Control:Enabled=false leaves it unmapped.
        if (app.Services.GetRequiredService<IOptions<Control.ControlOptions>>().Value.Enabled)
        {
            // At boot, not on the first call: an app on this machine reads the token before it can make one (115 D2).
            app.Services.GetRequiredService<Control.ControlToken>();
            app.MapLocalControlEndpoints();
        }

        app.MapLocalInferenceEndpoints();
        app.MapLocalJobEndpoints();
        app.MapLocalBatchEndpoints();
        app.MapLocalOpenAiEndpoints();
        app.MapLocalMessagesEndpoints();
        app.MapLocalResponsesEndpoints();
        app.MapLocalGeminiEndpoints();

        // Phase 41. Mapped unconditionally, like the inference routes: with tools off the runtime
        // is NoToolRuntime and the route answers a 503 naming the capability, which is a better
        // answer than a 404 for something this node genuinely could serve if it were configured to.
        app.MapLocalToolEndpoints();

        // Phase 42, mapped for the same reason: with no audio worker loaded these answer a 503
        // naming the capability, which is what a node that *could* serve this if configured owes a
        // caller — better than a 404 that reads as "wrong URL".
        app.MapLocalAudioEndpoints();

        // Phase 94, mapped for the same reason: a node with no scorer answers a 503 naming `score`.
        app.MapLocalBrioEndpoints();
        app.MapLocalLlamaCppEndpoints();

        // Phase 46, and it is the same day the mesh gets it (phase-41 D8): the hub's endpoint is a
        // formatting layer over this node's executor with routing deleted, so a solo box with one
        // `docker run` generates images with no coordinator anywhere.
        app.MapLocalImageEndpoints();

        // Phase 47. The async job surface, on the same day and for the same reason: an image on a
        // standalone box takes exactly as long as it does on a fleet, and the deployment least
        // likely to have a proxy that tolerates a two-minute request is the one somebody is running
        // on a laptop.
        app.MapLocalImageJobEndpoints();
        app.MapLocalVideoEndpoints();

        // Phase 38, amended in phase 44 (D3): mapped unconditionally now, because a coordinator can
        // start a corpus on a running node and ASP.NET cannot add an endpoint after the application
        // has started. With nothing running they answer the same 501, with the same sentence, that a
        // retrieval header has always got — which is a better answer than a 404 for something this
        // node genuinely could serve if it were asked to.
        app.MapLocalCollectionEndpoints();
        app.MapLocalIngestionEndpoints();
        app.MapLocalSearchEndpoints();

        // Phase 82. The local configuring UI, mapped unconditionally like everything above — a cap
        // switched on for the first time should not need a URL that only appears after it exists.
        app.MapLocalResourceLimitsAdminEndpoints();
        app.MapLocalEngineLimitsAdminEndpoints();
        app.MapLocalChatGptAdminEndpoints();

        // Phase 165: every route above, as MCP tools (165 D1, D3). Mapped last so a reader sees what it wraps.
        if (options.Mcp.Enabled)
        {
            app.MapLocalMcpEndpoints();
        }

        var retrieval = app.Services.GetRequiredService<IOptions<LocalRetrievalOptions>>().Value;

        if (retrieval.Enabled)
        {
            logger.LogInformation(
                "Solo retrieval is on: corpus at {DataDirectory}, embedding model {Model}, default mode {Mode}. No coordinator is configured, which is what makes this node the only authority for its collections.",
                Path.GetFullPath(retrieval.DataDirectory),
                retrieval.DefaultEmbeddingModel,
                retrieval.Retrieval.Mode);
        }

        return app;
    }

    private static string DescribeAuth(LocalApiOptions options)
    {
        var keys = options.ApiKeys.Count(key => !string.IsNullOrWhiteSpace(key));

        if (options.AllowAnonymous)
        {
            return "no authentication — AllowAnonymous";
        }

        return keys switch
        {
            0 when options.BindsLoopbackOnly() => "loopback only, no keys configured",
            0 => "no keys configured",
            1 => "1 API key",
            _ => $"{keys} API keys"
        };
    }

    // ---- shared plumbing -------------------------------------------------------------------

    internal static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new BadHttpRequestException("request body is required", StatusCodes.Status400BadRequest);
        }

        return body;
    }

    internal static T Deserialize<T>(string rawJson)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(rawJson, JsonOptions)
                ?? throw new BadHttpRequestException("request body is required", StatusCodes.Status400BadRequest);
        }
        catch (JsonException ex)
        {
            throw new BadHttpRequestException($"invalid JSON: {ex.Message}", StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>
    /// A retrieval header against a node whose corpus is switched off is refused rather than
    /// ignored (phase-37 D8, still the behaviour when <c>LocalApi:Retrieval:Enabled</c> is false).
    /// </summary>
    /// <remarks>
    /// Phase-31 D4 settled this shape for a different reason and the reasoning transfers exactly:
    /// answering without the context the caller asked for, silently, is the wrong failure. A
    /// developer who moves a working RAG app onto a solo node and gets confident, fluent,
    /// <em>ungrounded</em> answers files a bug three weeks later that begins "the model got worse".
    /// A 501 is a five-minute fix.
    /// </remarks>
    internal const string RetrievalRefusal =
        "retrieval is not available on this node: it is off. Set LocalApi:Retrieval:Enabled=true (which requires Coordinator:Enabled=false), assign a corpus from a coordinator, remove the X-InferHub-Retrieve header, or point this client at a hub.";

    /// <summary>Thrown when a request asks for retrieval and this node has no corpus to answer from.</summary>
    internal sealed class RetrievalNotEnabledException() : InvalidOperationException(RetrievalRefusal);

    /// <summary>
    /// The one way a retrieval route gets at the corpus (phase-44 D3). Null means nothing is running,
    /// and the caller answers <see cref="RetrievalRefusal"/> with a 501 rather than a 404 — the route
    /// exists, this node just has no corpus behind it at the moment.
    /// </summary>
    /// <remarks>
    /// The lease is what makes stopping a corpus a <em>drain</em>: a request already retrieving
    /// finishes against the store it started on, instead of faulting because somebody wrote a profile
    /// two seconds ago.
    /// </remarks>
    internal static CorpusLease? LeaseCorpus(HttpContext httpContext) =>
        httpContext.RequestServices.GetService<RetrievalHost>()?.TryLease();

    internal static IResult NoCorpus() => Results.Json(
        new { error = RetrievalRefusal },
        JsonOptions,
        statusCode: StatusCodes.Status501NotImplemented);

    /// <summary>
    /// Applies the <c>X-InferHub-Retrieve*</c> headers to an Ollama-shaped request body, returning
    /// the (possibly augmented) body and the serialized <c>X-InferHub-Sources</c> value.
    /// </summary>
    /// <remarks>
    /// Deliberately the same five steps, in the same order, with the same "not augmented means no
    /// sources header" rule as the hub's <c>InferenceEndpoints.ApplyRetrievalAsync</c> — a client
    /// that branches on the presence of the header must not need to know which host answered it.
    /// </remarks>
    internal static async Task<(string RawJson, string? Sources)> ApplyRetrievalAsync(
        HttpContext httpContext,
        bool isChat,
        string rawJson,
        CancellationToken cancellationToken)
    {
        if (!LocalRetrievalHeader.TryRead(httpContext.Request, out var retrieval))
        {
            return (rawJson, Sources: null);
        }

        using var lease = LeaseCorpus(httpContext) ?? throw new RetrievalNotEnabledException();
        var pipeline = lease.Corpus.Retrieval;

        var outcome = isChat
            ? await pipeline.AugmentChatAsync(rawJson, Deserialize<ChatRequest>(rawJson), retrieval, cancellationToken)
            : await pipeline.AugmentGenerateAsync(rawJson, Deserialize<GenerateRequest>(rawJson), retrieval, cancellationToken);

        if (!outcome.WasAugmented)
        {
            return (rawJson, Sources: null);
        }

        return (outcome.RawJson, Sources: JsonSerializer.Serialize(outcome.Sources, SourcesJsonOptions));
    }

    /// <summary>
    /// The sources header is serialized with the hub's options, not the endpoint's: a stray
    /// <c>"page":null</c> on every citation from a text file would be a visible difference between
    /// the two hosts for the same corpus.
    /// </summary>
    private static readonly JsonSerializerOptions SourcesJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal static IReadOnlyList<ModelInfo> VisibleModels(
        IReadOnlyList<ModelInfo> models,
        NodeOptions node)
        => ModelFilter.Apply(models, node.Models);

    /// <summary>
    /// <c>Retry-After</c> on a capability refusal, matching the hub's (phase-40 D5) so a client's
    /// backoff behaves the same against either host.
    /// </summary>
    internal const int CapabilityRetryAfterSeconds = 30;

    /// <summary>
    /// Whether <c>Node:Capabilities:Disabled</c> covers this kind of work — and if so, the sentence
    /// to refuse with.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key means the same thing here as it does in a mesh — "do not send me this kind of work"
    /// — and only the enforcer moves, from the hub that is not there to the node that is. That is
    /// phase-37 D9's shape (<c>Node:MaxConcurrency</c>), and the alternative is worse than an
    /// asymmetry: a key that is honoured in one mode and silently ignored in the other.
    /// </para>
    /// <para>
    /// It is refused at the <em>edge</em> only. Solo retrieval still embeds its own corpus with a
    /// disabled <c>embed</c> capability, because the node's own corpus is not somebody sending it
    /// work.
    /// </para>
    /// </remarks>
    internal static bool CapabilityDisabled(HttpContext httpContext, string capability, out string refusal)
    {
        var node = httpContext.RequestServices.GetRequiredService<IOptions<NodeOptions>>().Value;

        if (!node.Capabilities.IsDisabled(capability))
        {
            refusal = string.Empty;
            return false;
        }

        httpContext.Response.Headers.RetryAfter = CapabilityRetryAfterSeconds.ToString();
        refusal = $"this node does not serve '{capability}' ({NodeOptions.SectionName}:Capabilities:Disabled)";
        return true;
    }

    /// <summary>
    /// Whether the backend this node runs serves this kind <em>at all</em> (phase 67). Distinct from
    /// <see cref="CapabilityDisabled"/>, and the two must not be merged: that one is an operator's
    /// subtraction and answers <b>503 + Retry-After</b> because the node could serve it and was told
    /// not to; this one is a fact about the upstream and answers <b>501</b>, because retrying will
    /// never help.
    /// </summary>
    /// <remarks>
    /// Anthropic publishes no embeddings API, so a solo node on it refuses <c>/api/embed</c> here
    /// rather than proxying to a route that cannot exist and rendering the vendor's 501 as a 502.
    /// Meshed, the same declaration reaches the hub and 40 D1's router never sends the job at all.
    /// </remarks>
    internal static bool BackendCannot(HttpContext httpContext, string capability, out string refusal)
    {
        var backend = httpContext.RequestServices.GetRequiredService<Backends.IInferenceBackend>();

        if (backend.Kinds.Any(kind => string.Equals(kind, capability, StringComparison.OrdinalIgnoreCase)))
        {
            refusal = string.Empty;
            return false;
        }

        refusal = $"the '{backend.Name}' upstream this node runs does not serve '{capability}'. "
            + $"Point {Backends.BackendOptions.SectionName}:{nameof(Backends.BackendOptions.Type)} at a backend that "
            + "does, or send this request to one that has it.";

        return true;
    }

    /// <summary>
    /// Runs the job under the concurrency gate when there is one, rendering the caller's own 503
    /// when the wait expires.
    /// </summary>
    internal static async Task<IResult> WithSlotAsync(
        HttpContext httpContext,
        LocalConcurrencyGate? gate,
        Func<Task<IResult>> run,
        Func<int, string, IResult> saturated,
        CancellationToken cancellationToken)
    {
        // Phase 82, D4. Checked first and cheaply, before a concurrency slot is even considered: a
        // request about to be refused for being over this node's own resource cap should not first
        // take (and then immediately release) a slot another waiting request could have used.
        var resourceGate = httpContext.RequestServices.GetService<ResourceAdmissionGate>();

        if (resourceGate is not null && !resourceGate.TryEnter(out var resourceReason))
        {
            httpContext.Response.Headers.RetryAfter = resourceGate.RetryAfterSeconds.ToString();
            return saturated(resourceGate.RetryAfterSeconds, $"over its own configured resource cap: {resourceReason}");
        }

        if (gate is null)
        {
            return await run();
        }

        var slot = await gate.TryEnterAsync(cancellationToken);

        if (slot is null)
        {
            httpContext.Response.Headers.RetryAfter = gate.RetryAfterSeconds.ToString();
            return saturated(gate.RetryAfterSeconds, "at its configured concurrency limit");
        }

        try
        {
            var result = await run();

            // A streaming result has not run yet — it holds the slot until its own enumeration
            // ends, so ownership is handed over rather than released here. Releasing now would let
            // the cap be exceeded by exactly the requests that hold the GPU longest.
            if (result is SlotHolding holding)
            {
                holding.Hold(slot);
                return result;
            }

            slot.Dispose();
            return result;
        }
        catch
        {
            slot.Dispose();
            throw;
        }
    }

    /// <summary>A result that keeps the concurrency slot until its stream finishes.</summary>
    internal interface SlotHolding
    {
        void Hold(IDisposable slot);
    }

    /// <summary>Writes an NDJSON stream, framed by <see cref="OllamaNdjson"/>.</summary>
    internal sealed class LocalNdjsonResult(IAsyncEnumerable<InferenceChunk> chunks) : IResult, SlotHolding
    {
        private IDisposable? slot;

        public void Hold(IDisposable held) => slot = held;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                httpContext.Response.ContentType = OllamaNdjson.ContentType;

                await foreach (var chunk in chunks.WithCancellation(httpContext.RequestAborted))
                {
                    // Phase 171 D6: a refusal before the first byte is its own 4xx, as the hub answers it.
                    if (!httpContext.Response.HasStarted
                        && chunk.Done
                        && OpenAiSse.TryReadFailure(chunk.ResponseJson, out var failure, out var status)
                        && status < StatusCodes.Status500InternalServerError)
                    {
                        httpContext.Response.StatusCode = status;
                        httpContext.Response.ContentType = null;
                        await httpContext.Response.WriteAsJsonAsync(new { error = failure }, JsonOptions, httpContext.RequestAborted);
                        break;
                    }

                    await httpContext.Response.WriteAsync(
                        OllamaNdjson.Line(chunk.ResponseJson),
                        httpContext.RequestAborted);
                    await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);

                    if (chunk.Done)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client walked away mid-stream.
            }
            catch (Exception ex)
            {
                // The client already holds a 200 and a partial answer; a marked terminal line is
                // the only honest ending left, and a hung connection is worse.
                await TryWriteErrorLineAsync(httpContext, NodeErrorText.Readable(ex.Message));
            }
            finally
            {
                slot?.Dispose();
            }
        }

        private static async Task TryWriteErrorLineAsync(HttpContext httpContext, string message)
        {
            try
            {
                await httpContext.Response.WriteAsync(OllamaNdjson.ErrorLine(message), httpContext.RequestAborted);
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
            catch (Exception)
            {
                // Client likely walked away — nothing useful to do here.
            }
        }
    }

    /// <summary>
    /// Writes an SSE stream, framed by <see cref="OpenAiSse"/> with bodies from
    /// <see cref="IOpenAiStreamFormatter"/>.
    /// </summary>
    /// <remarks>
    /// The coordinator has its own ten-line version of this and that duplication is deliberate:
    /// phase-37 D6 shares what turns a result into <em>text</em> and lets each host write it.
    /// </remarks>
    internal sealed class LocalSseResult(
        IAsyncEnumerable<InferenceChunk> chunks,
        IOpenAiStreamFormatter formatter,
        ILogger logger) : IResult, SlotHolding
    {
        private IDisposable? slot;

        public void Hold(IDisposable held) => slot = held;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                httpContext.Response.ContentType = OpenAiSse.ContentType;
                httpContext.Response.Headers.CacheControl = "no-cache";

                var isFirst = true;
                string? terminalJson = null;

                try
                {
                    await foreach (var chunk in chunks.WithCancellation(httpContext.RequestAborted))
                    {
                        if (chunk.Done && OpenAiSse.TryReadFailure(chunk.ResponseJson, out var failure, out var status))
                        {
                            await FailAsync(httpContext, failure, status);
                            return;
                        }

                        var frame = formatter.FormatChunk(chunk.ResponseJson, isFirst);
                        isFirst = false;

                        if (frame is not null)
                        {
                            await WriteFrameAsync(httpContext, frame);
                        }

                        if (chunk.Done)
                        {
                            terminalJson = chunk.ResponseJson;
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (!httpContext.Response.HasStarted)
                {
                    logger.LogWarning(ex, "Backend failed before the first frame; answering 502");
                    await FailAsync(httpContext, NodeErrorText.Readable(ex.Message));
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Backend failed mid-stream; truncating the OpenAI stream with finish_reason=stop");
                    await WriteFrameAsync(httpContext, formatter.FormatTruncation());
                    await FinishAsync(httpContext);
                    return;
                }

                if (terminalJson is not null && formatter.FormatUsage(terminalJson) is { } usageFrame)
                {
                    await WriteFrameAsync(httpContext, usageFrame);
                }

                await FinishAsync(httpContext);
            }
            finally
            {
                slot?.Dispose();
            }
        }

        /// <summary>
        /// Phase 93, found against a real colibri: a refused job used to reach the client as a 200
        /// and an empty <c>finish_reason=stop</c> — a refusal that reads as an empty answer. Before
        /// the first byte the honest option is still open: the blocking path's own 502. After it, an
        /// error frame, which the OpenAI SDKs raise on. The hub's writer does the same (37 D6: the
        /// text is shared, each host writes it).
        /// </summary>
        private static async Task FailAsync(HttpContext httpContext, string message, int status = StatusCodes.Status502BadGateway)
        {
            try
            {
                if (!httpContext.Response.HasStarted)
                {
                    // Phase 100: a node's refusal keeps its 4xx (a picture for a model that cannot read one).
                    httpContext.Response.StatusCode = status;
                    await httpContext.Response.WriteAsJsonAsync(
                        OpenAiErrorEnvelope.Create(message, status < 500 ? OpenAiErrorTypes.InvalidRequest : OpenAiErrorTypes.ApiError),
                        JsonOptions,
                        httpContext.RequestAborted);
                    return;
                }

                await httpContext.Response.WriteAsync(OpenAiSse.ErrorFrame(message), httpContext.RequestAborted);
                await httpContext.Response.WriteAsync(OpenAiSse.DoneFrame, httpContext.RequestAborted);
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static async Task WriteFrameAsync(HttpContext httpContext, string json)
        {
            try
            {
                await httpContext.Response.WriteAsync(OpenAiSse.Frame(json), httpContext.RequestAborted);
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static async Task FinishAsync(HttpContext httpContext)
        {
            try
            {
                await httpContext.Response.WriteAsync(OpenAiSse.DoneFrame, httpContext.RequestAborted);
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
