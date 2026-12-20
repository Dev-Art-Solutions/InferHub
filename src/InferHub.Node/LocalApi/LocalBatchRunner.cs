using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Batches;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 173: OpenAI's Batch API on a node with no coordinator — the hub's own <see cref="BatchBook"/> (caps, window, output and
/// error files, 162's archive) and the hub's <see cref="BatchWire"/>. What sends a line is the node's own: its engine, behind its
/// slot gate (37 D9) and its resource cap (82), where the hub's is <c>InferenceCore</c> (173 D1).
/// </summary>
internal sealed class LocalBatchRunner
{
    /// <summary>Solo has no tenancy (38 D9): every file and batch belongs to one owner, kept as a key so the shape is the hub's.</summary>
    public const string SoloClient = LocalTextJobRunner.SoloClient;

    private readonly BatchBook book;
    private readonly InferenceExecutor executor;
    private readonly LocalConcurrencyGate? gate;
    private readonly ResourceAdmissionGate? resources;
    private readonly LocalModelNames? names;

    public LocalBatchRunner(
        IOptions<BatchesOptions> options,
        InferenceExecutor executor,
        ILogger<LocalBatchRunner> logger,
        IBatchArchive? archive = null,
        LocalConcurrencyGate? gate = null,
        ResourceAdmissionGate? resources = null,
        LocalModelNames? names = null,
        TimeProvider? time = null)
    {
        this.executor = executor;
        this.gate = gate;
        this.resources = resources;
        this.names = names;
        book = new BatchBook(options.Value, archive, time, "node",
            message => logger.LogInformation("{Message}", message),
            (message, ex) => logger.LogWarning(ex, "{Message}", message));
    }

    public BatchBook Book => book;

    public (Batch? Batch, BatchRefusal? Refusal) Create(
        string? inputFileId, string? endpoint, string? completionWindow, IReadOnlyDictionary<string, string>? metadata) =>
        book.Create(SoloClient, inputFileId, endpoint, completionWindow, metadata, (lineEndpoint, body, _, token) => SendAsync(lineEndpoint, body, token));

    /// <summary>
    /// One line, as this node's own <c>/v1/chat/completions</c>, <c>/v1/completions</c> or <c>/v1/embeddings</c> would answer it
    /// unstreamed. A full node is a 503 with its <c>Retry-After</c>, which the book waits out until the window ends (173 D2).
    /// </summary>
    internal async Task<BatchLineAnswer> SendAsync(string endpoint, string body, CancellationToken cancellationToken)
    {
        if (resources is not null && !resources.TryEnter(out var reason))
        {
            return Busy(resources.RetryAfterSeconds, $"over its own configured resource cap: {reason}");
        }

        IDisposable? slot = null;

        if (gate is not null && (slot = await gate.TryEnterAsync(cancellationToken)) is null)
        {
            return Busy(gate.RetryAfterSeconds, "at its configured concurrency limit");
        }

        // The line's own clock, in place of anything a request route would have had (161's LineDeadlineSeconds).
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(book.Options.LineDeadlineSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        try
        {
            return await RunAsync(endpoint, body, linked.Token);
        }
        catch (OpenAiRequestException ex)
        {
            return new BatchLineAnswer(ex.StatusCode, BatchWire.LineError(ex));
        }
        catch (JsonException ex)
        {
            return new BatchLineAnswer(400, BatchWire.LineError(400, $"the line's body is not a request for {endpoint}: {ex.Message}"));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new BatchLineAnswer(504, BatchWire.LineError(504,
                $"the line ran past {book.Options.LineDeadlineSeconds} s ({BatchesOptions.SectionName}:{nameof(BatchesOptions.LineDeadlineSeconds)})"));
        }
        finally
        {
            slot?.Dispose();
        }
    }

    private static BatchLineAnswer Busy(int retryAfterSeconds, string reason) =>
        new(503, BatchWire.LineError(503, $"node is {reason}; retry in {retryAfterSeconds}s"), retryAfterSeconds);

    private async Task<BatchLineAnswer> RunAsync(string endpoint, string body, CancellationToken cancellationToken)
    {
        var json = BatchBook.OpenAiJson;

        if (endpoint == BatchVocabulary.Embeddings)
        {
            var embed = JsonSerializer.Deserialize<OpenAiEmbeddingsRequest>(body, json)!;
            var embedResult = await RunJobAsync("embed", RequestTranslator.ToOllamaEmbed(embed), embed.Model!, cancellationToken);

            if (embedResult.Error is { } embedError)
            {
                return embedError;
            }

            var vectors = JsonSerializer.Deserialize<EmbedResponse>(embedResult.Json!, json);
            var base64 = string.Equals(embed.EncodingFormat, "base64", StringComparison.OrdinalIgnoreCase);

            return vectors is null || vectors.Embeddings.Count == 0
                ? new BatchLineAnswer(502, BatchWire.LineError(502, "embed response had no vectors"))
                : new BatchLineAnswer(200, JsonSerializer.SerializeToNode(ResponseTranslator.ToEmbeddings(vectors, embed.Model!, base64), json));
        }

        var chat = endpoint == BatchVocabulary.ChatCompletions;
        var request = JsonNode.Parse(body)!.AsObject();

        // A line is answered whole: a stream has nobody reading it.
        request["stream"] = false;
        request.Remove("stream_options");

        string ollamaJson, model;

        if (chat)
        {
            var typed = request.Deserialize<ChatCompletionRequest>(json)!;
            ollamaJson = RequestTranslator.ToOllamaChat(typed);
            model = typed.Model!;
        }
        else
        {
            var typed = request.Deserialize<CompletionRequest>(json)!;
            ollamaJson = RequestTranslator.ToOllamaGenerate(typed);
            model = typed.Model!;
        }

        var result = await RunJobAsync(chat ? "chat" : "generate", ollamaJson, model, cancellationToken);

        if (result.Error is { } error)
        {
            return error;
        }

        var created = book.Now.ToUnixTimeSeconds();

        object? answer = chat
            ? ResponseTranslator.ParseChat(result.Json!) is { } c ? ResponseTranslator.ToChatCompletion(c, ResponseTranslator.NewCompletionId(), created, model) : null
            : ResponseTranslator.ParseGenerate(result.Json!) is { } g ? ResponseTranslator.ToCompletion(g, ResponseTranslator.NewLegacyCompletionId(), created, model) : null;

        return answer is null
            ? new BatchLineAnswer(502, BatchWire.LineError(502, "backend returned an unreadable response"))
            : new BatchLineAnswer(200, JsonSerializer.SerializeToNode(answer, json));
    }

    /// <summary>The engine's answer, on the model that answers the name the line asked for (171); the line keeps the asked name.</summary>
    private async Task<(string? Json, BatchLineAnswer? Error)> RunJobAsync(string kind, string ollamaJson, string model, CancellationToken cancellationToken)
    {
        var resolved = names is null ? model : await names.ResolveAsync(model, kind, cancellationToken);

        if (!string.Equals(resolved, model, StringComparison.Ordinal))
        {
            ollamaJson = InferHub.Shared.Models.ModelNameJson.Set(ollamaJson, resolved);
        }

        var result = await executor.RunAsync(new InferenceJob(Guid.NewGuid(), kind, ollamaJson), cancellationToken);

        // The executor answers a cancelled call with a failed result, where the hub's dispatch throws. A cancel, the window or
        // the node's stop is not the line's answer: thrown, the book writes it as what it is (cancelled, expired, left for
        // the restart), and the line's own deadline is the 504 SendAsync makes of it.
        if (!result.Success)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (result.Success)
        {
            return (result.ResponseJson ?? "{}", null);
        }

        // 100 D3: the request's own 4xx when it is the request's fault, a missing model the hub's 404 (171 D6), else 502.
        var status = InferenceResult.HttpStatusOf(result.Status);
        return (null, new BatchLineAnswer(status, BatchWire.LineError(status, NodeErrorText.Readable(result.Error))));
    }
}

/// <summary>The window, and (162 D2) the stop: a line failing because the node is going down is left for the restart.</summary>
internal sealed class LocalBatchSweeper(LocalBatchRunner batches, IHostApplicationLifetime lifetime, ILogger<LocalBatchSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = lifetime.ApplicationStopping.Register(batches.Book.Stopping);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                batches.Book.Sweep();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The batch sweep failed");
            }
        }
    }
}

/// <summary>The node's half of rule 2's pattern: the shared options' own check; <c>postgres</c> is a coordinator cluster's only (173).</summary>
public sealed class LocalBatchesOptionsValidator : IValidateOptions<BatchesOptions>
{
    public ValidateOptionsResult Validate(string? name, BatchesOptions options) =>
        options.Problems(postgresAllowed: false) is { Count: > 0 } failures ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
}
