using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

using InferHub.Shared.Ollama;
using InferHub.Shared.Vector;
namespace InferHub.Shared.Vector;

/// <summary>
/// Hub-level RAG pipeline: extract the query text, embed it (on a node), search the
/// collection (node replica if available, hub-local otherwise), and assemble an
/// augmented prompt. The generation itself is still dispatched by the caller — the
/// pipeline returns the rewritten request body and the source ids used, so the
/// endpoint can set them on the response.
///
/// Rule #7 (no conversation content on the coordinator) is preserved: nothing here
/// captures either the original body or the augmented body beyond the in-flight scope
/// of the request. The rewritten JSON is returned to the caller and forgotten.
/// </summary>
public sealed class RetrievalPipeline(
    VectorStoreOptions options,
    IVectorStore store,
    IEmbeddingDispatcher embeddings,
    IVectorQueryRouter queryRouter,
    IReranker reranker,
    IRetrievalMetrics metrics,
    IVectorLog log)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<RetrievalOutcome> AugmentChatAsync(
        string rawJson,
        ChatRequest request,
        RetrievalRequest retrieval,
        CancellationToken cancellationToken)
    {
        var queryText = ExtractChatQueryText(request);
        if (string.IsNullOrWhiteSpace(queryText))
        {
            HandleMissing("chat request has no user content to retrieve on");
            return Passthrough(rawJson);
        }

        var matches = await RetrieveAsync(retrieval, queryText, request.Model, cancellationToken);
        if (matches is null || matches.Count == 0)
        {
            if (matches is { Count: 0 })
            {
                log.Info("Retrieval for collection {Collection} returned no matches; passing request through unchanged", retrieval.Collection);
            }
            return Passthrough(rawJson);
        }

        var augmentedJson = InjectContextIntoChat(rawJson, matches);
        return new RetrievalOutcome(augmentedJson, matches.Select(ToSource).ToArray(), WasAugmented: true);
    }

    public async Task<RetrievalOutcome> AugmentGenerateAsync(
        string rawJson,
        GenerateRequest request,
        RetrievalRequest retrieval,
        CancellationToken cancellationToken)
    {
        var queryText = request.Prompt;
        if (string.IsNullOrWhiteSpace(queryText))
        {
            HandleMissing("generate request has no 'prompt' to retrieve on");
            return Passthrough(rawJson);
        }

        var matches = await RetrieveAsync(retrieval, queryText, request.Model, cancellationToken);
        if (matches is null || matches.Count == 0)
        {
            if (matches is { Count: 0 })
            {
                log.Info("Retrieval for collection {Collection} returned no matches; passing request through unchanged", retrieval.Collection);
            }
            return Passthrough(rawJson);
        }

        var augmentedJson = InjectContextIntoGenerate(rawJson, matches);
        return new RetrievalOutcome(augmentedJson, matches.Select(ToSource).ToArray(), WasAugmented: true);
    }

    /// <summary>
    /// Run a retrieval exactly as the RAG path would — same modes, same fusion, same optional
    /// rerank — but return the ranked matches instead of injecting them into a prompt. This is what
    /// the console's query playground and the eval harness look at: the single most useful thing you
    /// can inspect when a corpus is retrieving badly.
    /// </summary>
    public Task<IReadOnlyList<VectorMatch>?> SearchAsync(
        RetrievalRequest retrieval,
        string queryText,
        string? chatModel,
        CancellationToken cancellationToken)
        => RetrieveAsync(retrieval, queryText, chatModel, cancellationToken);

    private async Task<IReadOnlyList<VectorMatch>?> RetrieveAsync(
        RetrievalRequest retrieval,
        string queryText,
        string? chatModel,
        CancellationToken cancellationToken)
    {
        var opts = options.Retrieval;
        // The header value was validated at the edge; the default comes from config. Either way it
        // parses — the false branch is unreachable and defaults to vector rather than throwing here.
        if (!RetrievalModes.TryParse(retrieval.Mode ?? opts.Mode, out var mode))
        {
            mode = RetrievalMode.Vector;
        }

        var k = Math.Clamp(retrieval.K ?? opts.DefaultK, 1, opts.MaxRecords);
        // Hybrid pulls a wider candidate pool per branch before fusion trims back to k; single-mode
        // searches only ever need k.
        var branchK = mode == RetrievalMode.Hybrid ? Math.Max(k, opts.CandidatesPerBranch) : k;

        // Null means the vector branch had no embedding node; HandleMissing has already run and the
        // whole retrieval passes through / errors per OnMissing.
        IReadOnlyList<VectorMatch>? fused;

        var started = Stopwatch.GetTimestamp();
        try
        {
            // Server-side hybrid fusion (Qdrant, hybrid-capable collections): one round trip fuses the
            // dense and sparse branches inside the engine, instead of running two branches and RRF-ing
            // on the hub. Keyword mode's sparse search is already internal to the store's
            // SearchKeywordAsync, so only hybrid mode needs this fork.
            if (mode == RetrievalMode.Hybrid
                && store is IServerSideHybridSearch hybrid
                && await hybrid.SupportsServerSideHybridAsync(retrieval.Collection, cancellationToken))
            {
                var vector = await EmbedAsync(retrieval, queryText, cancellationToken);
                fused = vector is null
                    ? null
                    : await hybrid.SearchHybridAsync(retrieval.Collection, vector, queryText, branchK, filter: null, cancellationToken);
                if (fused is not null)
                {
                    log.Info(
                        "Hybrid retrieval for collection {Collection}: dense+sparse fused server-side by Qdrant",
                        retrieval.Collection);
                }
            }
            else
            {
                fused = await BranchAndFuseAsync(retrieval, queryText, mode, branchK, cancellationToken);
            }
        }
        catch (KeyNotFoundException)
        {
            HandleMissing($"collection '{retrieval.Collection}' does not exist");
            return null;
        }
        finally
        {
            metrics.RecordVectorQuery(retrieval.Collection, Stopwatch.GetElapsedTime(started));
        }

        if (fused is null) return null;
        return await MaybeRerankAsync(retrieval, queryText, chatModel, fused, k, cancellationToken);
    }

    /// <summary>
    /// The provider-agnostic path: run the vector and/or keyword branches on the hub and fuse hybrid
    /// results with RRF. Returns null when the vector branch had no embedding node (HandleMissing
    /// already ran).
    /// </summary>
    private async Task<IReadOnlyList<VectorMatch>?> BranchAndFuseAsync(
        RetrievalRequest retrieval,
        string queryText,
        RetrievalMode mode,
        int branchK,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<VectorMatch> vectorMatches = Array.Empty<VectorMatch>();
        IReadOnlyList<VectorMatch> keywordMatches = Array.Empty<VectorMatch>();

        if (mode is RetrievalMode.Vector or RetrievalMode.Hybrid)
        {
            var v = await VectorBranchAsync(retrieval, queryText, branchK, cancellationToken);
            if (v is null) return null;
            vectorMatches = v;
        }

        if (mode is RetrievalMode.Keyword or RetrievalMode.Hybrid)
        {
            // Keyword search is always hub-local: node replicas (phase 15) serve vector reads only, so
            // the keyword branch runs against the hub rather than silently dropping to vector-only.
            keywordMatches = await store.SearchKeywordAsync(retrieval.Collection, queryText, branchK, cancellationToken);
            if (mode == RetrievalMode.Hybrid)
            {
                log.Info(
                    "Hybrid retrieval for collection {Collection}: keyword branch served hub-local, fused on the hub (RRF)",
                    retrieval.Collection);
            }
        }

        return mode switch
        {
            RetrievalMode.Vector => vectorMatches,
            RetrievalMode.Keyword => keywordMatches,
            _ => HybridSearch.Fuse(vectorMatches, keywordMatches, branchK)
        };
    }

    /// <summary>
    /// Embed the query on a node, or null (after HandleMissing) if no embedding node is up. Phase 184: a vector that is not
    /// the collection's length is refused here, before any store or replica is asked — a 400 whatever OnMissing says.
    /// </summary>
    private async Task<float[]?> EmbedAsync(RetrievalRequest retrieval, string queryText, CancellationToken cancellationToken)
    {
        float[] vector;
        try
        {
            vector = await embeddings.EmbedSingleAsync(queryText, retrieval.Model, cancellationToken);
        }
        catch (NoEmbeddingNodeException ex)
        {
            HandleMissing(ex.Message);
            return null;
        }

        var collection = await store.GetCollectionAsync(retrieval.Collection, cancellationToken)
            ?? throw new KeyNotFoundException($"collection '{retrieval.Collection}' does not exist");
        if (collection.Dimension != vector.Length)
        {
            throw RetrievalRefusedException.DimensionMismatch(
                retrieval.Model ?? options.DefaultEmbeddingModel, vector.Length, retrieval.Collection, collection.Dimension);
        }

        return vector;
    }

    private async Task<IReadOnlyList<VectorMatch>?> VectorBranchAsync(
        RetrievalRequest retrieval,
        string queryText,
        int k,
        CancellationToken cancellationToken)
    {
        var vector = await EmbedAsync(retrieval, queryText, cancellationToken);
        if (vector is null) return null;

        var query = new VectorQuery(Vector: vector, K: k);
        var nodeMatches = await queryRouter.TryQueryOnNodeAsync(retrieval.Collection, query, cancellationToken);
        return nodeMatches ?? await store.QueryAsync(retrieval.Collection, query, cancellationToken);
    }

    /// <summary>
    /// Optionally rerank the fused candidate pool, then trim to <paramref name="k"/>. Reranking is
    /// off unless the request set <c>X-InferHub-Rerank: true</c> or the deployment defaults
    /// <c>Retrieval:Rerank</c> to <c>llm</c> or, since phase 80, <c>cross-encoder</c>. At most
    /// <c>RerankCandidates</c> chunks go to the model in one round trip; any pool beyond that keeps
    /// its fused order and rides behind the reranked head.
    /// </summary>
    private async Task<IReadOnlyList<VectorMatch>?> MaybeRerankAsync(
        RetrievalRequest retrieval,
        string queryText,
        string? chatModel,
        IReadOnlyList<VectorMatch> pool,
        int k,
        CancellationToken cancellationToken)
    {
        var opts = options.Retrieval;
        var rerankEnabled = retrieval.Rerank ??
            (string.Equals(opts.Rerank, "llm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(opts.Rerank, "cross-encoder", StringComparison.OrdinalIgnoreCase));

        if (!rerankEnabled || pool.Count <= 1)
        {
            return pool.Count > k ? pool.Take(k).ToList() : pool;
        }

        var cap = Math.Min(pool.Count, Math.Max(1, opts.RerankCandidates));
        var head = pool.Take(cap).ToList();
        var tail = pool.Skip(cap);
        var model = string.IsNullOrWhiteSpace(opts.RerankModel) ? chatModel : opts.RerankModel;

        var reranked = await reranker.RerankAsync(queryText, head, model, cancellationToken);
        return reranked.Concat(tail).Take(k).ToList();
    }

    private void HandleMissing(string reason)
    {
        var mode = options.Retrieval.OnMissing;
        if (string.Equals(mode, "error", StringComparison.OrdinalIgnoreCase))
        {
            throw new RetrievalUnavailableException(reason);
        }
        log.Info("Retrieval unavailable ({Reason}); passing request through per OnMissing=passthrough", reason);
    }

    private static RetrievalOutcome Passthrough(string rawJson)
        => new(rawJson, Array.Empty<RetrievalSource>(), WasAugmented: false);

    /// <summary>
    /// Lift the chunk's provenance out of its metadata. Chunks written by ingestion carry a
    /// documentId, and PDF chunks carry the page they were lifted from; records upserted straight
    /// into the vector store carry neither, and the citation is simply the id.
    /// </summary>
    private static RetrievalSource ToSource(VectorMatch match)
    {
        if (match.Metadata is not { } metadata)
        {
            return new RetrievalSource(match.Id);
        }

        metadata.TryGetValue("documentId", out var documentId);
        var page = metadata.TryGetValue("page", out var raw) && int.TryParse(raw, out var parsed)
            ? parsed
            : (int?)null;

        return new RetrievalSource(match.Id, documentId, page);
    }

    internal static string? ExtractChatQueryText(ChatRequest request)
    {
        if (request.Messages is null || request.Messages.Count == 0)
        {
            return null;
        }

        for (var i = request.Messages.Count - 1; i >= 0; i--)
        {
            var m = request.Messages[i];
            if (string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
            {
                return m.Content;
            }
        }
        return null;
    }

    internal string BuildContextBlock(IReadOnlyList<VectorMatch> matches)
    {
        var sb = new StringBuilder();
        foreach (var match in matches)
        {
            var text = ExtractMatchText(match);
            sb.Append('[').Append(match.Id).Append("] ").AppendLine(text);
        }
        return options.Retrieval.Template.Replace("{context}", sb.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    internal string InjectContextIntoChat(string rawJson, IReadOnlyList<VectorMatch> matches)
    {
        var block = BuildContextBlock(matches);
        var node = JsonNode.Parse(rawJson)?.AsObject()
            ?? throw new InvalidOperationException("chat request body is not a JSON object");

        var messages = node["messages"]?.AsArray() ?? new JsonArray();
        var systemMessage = new JsonObject
        {
            ["role"] = "system",
            ["content"] = block
        };
        // Insert after any existing leading system message so operator-provided system
        // prompts still land first, but before the first user message.
        var insertAt = 0;
        while (insertAt < messages.Count
               && string.Equals(messages[insertAt]?["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase))
        {
            insertAt++;
        }
        messages.Insert(insertAt, systemMessage);
        node["messages"] = messages;

        return node.ToJsonString(JsonOptions);
    }

    internal string InjectContextIntoGenerate(string rawJson, IReadOnlyList<VectorMatch> matches)
    {
        var block = BuildContextBlock(matches);
        var node = JsonNode.Parse(rawJson)?.AsObject()
            ?? throw new InvalidOperationException("generate request body is not a JSON object");

        var originalPrompt = node["prompt"]?.GetValue<string>() ?? string.Empty;
        node["prompt"] = block + "\n\n" + originalPrompt;
        return node.ToJsonString(JsonOptions);
    }

    private static string ExtractMatchText(VectorMatch match)
    {
        if (match.Payload is { } payload)
        {
            if (payload.ValueKind == JsonValueKind.Object)
            {
                if (payload.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString() ?? string.Empty;
                }
                if (payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    return content.GetString() ?? string.Empty;
                }
            }
            else if (payload.ValueKind == JsonValueKind.String)
            {
                return payload.GetString() ?? string.Empty;
            }
            return payload.GetRawText();
        }
        return string.Empty;
    }
}

public sealed record RetrievalRequest(string Collection, int? K, string? Model, string? Mode = null, bool? Rerank = null);

/// <summary>
/// One retrieved chunk, as it appears in the <c>X-InferHub-Sources</c> header. Since v2.5 the
/// header carries objects rather than bare id strings: a chunk id alone identifies the row we
/// retrieved but tells the reader nothing about <em>where it came from</em>, and a citation that
/// cannot name a document and a page is not a citation. <see cref="DocumentId"/> and
/// <see cref="Page"/> are absent for records written directly through <c>/api/vector</c>, which
/// never had a document.
/// </summary>
public sealed record RetrievalSource(
    [property: JsonPropertyName("id")] string Id,
    // Declared on the record rather than left to the caller's serializer options: this record is
    // serialized into a *header*, by two different endpoint files, and a stray "page":null on every
    // citation from a text file is the kind of thing that only one of them would have remembered.
    [property: JsonPropertyName("documentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DocumentId = null,
    [property: JsonPropertyName("page"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Page = null);

public sealed record RetrievalOutcome(string RawJson, IReadOnlyList<RetrievalSource> Sources, bool WasAugmented);

public sealed class RetrievalUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Phase 184: a retrieval this request can never get, whatever the fleet does — the query was embedded by a model whose
/// vectors are not the collection's length. Unlike <see cref="RetrievalUnavailableException"/> it is the caller's to fix,
/// so it is a 400 on every surface and <c>Retrieval:OnMissing</c> is not asked: passing the chat through would answer it
/// without the context it named, and keep doing so on every request.
/// </summary>
public sealed class RetrievalRefusedException(string message, string code) : Exception(message)
{
    public const int Status = 400;

    public const string DimensionMismatchCode = "embedding_dimension_mismatch";

    /// <summary>The machine-readable reason, the <c>code</c> of an OpenAI-shaped error.</summary>
    public string Code { get; } = code;

    public static RetrievalRefusedException DimensionMismatch(string model, int vectorLength, string collection, int collectionDimension)
        => new(
            $"embedding model '{model}' gives vectors of {vectorLength} dimensions; collection '{collection}' holds vectors of " +
            $"{collectionDimension}. Ask with the model the collection was filled with (embeddingModel on a search, " +
            $"X-InferHub-Retrieve-Model on a chat)",
            DimensionMismatchCode);
}
