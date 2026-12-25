using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Vector;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// The retrieval query playground (phase 24). <c>POST /api/collections/{collection}/search</c> runs a
/// query in a chosen mode and returns the ranked chunks — the same retrieval the RAG path would do,
/// but visible. Client-scoped like ingestion (it reads a collection a client owns), so it rides the
/// same bearer guard as <c>/api/collections/...</c> and never needs an admin key.
/// </summary>
public static class SearchEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static IEndpointRouteBuilder MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/collections/{collection}/search", SearchAsync).RequireCollectionScope().AdmitsRetrieval();

        // Phase 165: what a client may search, in the shape a solo node's GET /api/collections has had since 38 — the
        // collections the caller's scope reaches (31), and the names a node owns (44), which the hub searches one hop away.
        app.MapGet("/api/collections", async (HttpContext http, IVectorStore store, CollectionOwnership ownership, CancellationToken cancellationToken) =>
        {
            var client = BearerApiKeyMiddleware.ClientOf(http);
            var collections = (await store.ListCollectionsAsync(cancellationToken))
                .Where(c => CollectionAccessPolicy.CanAccess(client, c.Name))
                .ToArray();
            var nodeOwned = ownership.NodeOwned().Keys
                .Where(name => CollectionAccessPolicy.CanAccess(client, name) && collections.All(c => c.Name != name))
                .Order(StringComparer.Ordinal)
                .ToArray();
            return Results.Json(new { collections, nodeOwned }, JsonOptions);
        });
        return app;
    }

    private static async Task<IResult> SearchAsync(
        string collection,
        SearchQuery query,
        IVectorStore store,
        RetrievalPipeline pipeline,
        NodeCorpusDispatcher corpora,
        HttpContext context,
        Microsoft.Extensions.Options.IOptions<VectorStoreOptions> vectorOptions,
        Microsoft.Extensions.Options.IOptions<InferHub.Shared.Ingestion.IngestionOptions> ingestionOptions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.Query))
        {
            return Results.Json(new { error = "query is required" }, JsonOptions, statusCode: StatusCodes.Status400BadRequest);
        }

        if (query.Mode is not null && !RetrievalModes.TryParse(query.Mode, out _))
        {
            return Results.Json(new { error = $"invalid mode '{query.Mode}'; expected vector, keyword or hybrid" }, JsonOptions, statusCode: StatusCodes.Status400BadRequest);
        }

        // Phase 174 D3: the model a search reranks with is run beside the request, and answers to the key's allowlist. One
        // outside it is dropped, which is what a model nobody holds already did: the order is kept, nothing says why.
        var client = BearerApiKeyMiddleware.ClientOf(context);
        query = query with { Model = Services.ModelAllowlist.Allows(client, query.Model) ? query.Model : null };

        // Phase-44 D5. A node-owned collection is searched on its owner, through the owner's copy of
        // the same shared pipeline — so the mode, the k clamping, the fusion and the rerank fallback
        // are the ones this endpoint has always described, run one hop away.
        if (corpora.IsNodeOwned(collection))
        {
            // 174 D4: the owner embeds the query itself, so the hub's dispatcher never sees the model; it is asked here, and
            // refused as the hub's own pipeline refuses a model nobody holds (Retrieval:OnMissing).
            if (!Services.ModelAllowlist.MayEmbed(client, query.EmbeddingModel, vectorOptions.Value, ingestionOptions.Value))
            {
                var refusal = new NoEmbeddingNodeException(query.EmbeddingModel!).Message;
                return string.Equals(vectorOptions.Value.Retrieval.OnMissing, "error", StringComparison.OrdinalIgnoreCase)
                    ? Results.Json(new { error = refusal }, JsonOptions, statusCode: StatusCodes.Status424FailedDependency)
                    : Results.Json(new SearchResponse(collection, query.Mode ?? "vector", []), JsonOptions);
            }

            try
            {
                var remote = await corpora.SearchAsync(
                    new CorpusSearchJob(
                        collection,
                        query.Query!,
                        query.K,
                        query.Mode,
                        query.Rerank,
                        query.Model,
                        query.EmbeddingModel),
                    cancellationToken);

                return Results.Json(
                    new SearchResponse(collection, query.Mode ?? "vector", remote.Select(ToHit).ToArray()),
                    JsonOptions);
            }
            catch (RetrievalRefusedException ex)
            {
                // Phase 184: the owner refused the query as the hub's pipeline would — its 400, passed on.
                return Results.Json(new { error = ex.Message, code = ex.Code }, JsonOptions, statusCode: RetrievalRefusedException.Status);
            }
            catch (NodeCorpusUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, JsonOptions, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }

        // A missing collection is a plain 404 here, decided before any embedding runs — the RAG
        // path's OnMissing (error vs passthrough) is a chat-request policy, not a playground one.
        if (await store.GetCollectionAsync(collection, cancellationToken) is null)
        {
            return Results.Json(new { error = $"collection '{collection}' does not exist" }, JsonOptions, statusCode: StatusCodes.Status404NotFound);
        }

        var retrieval = new RetrievalRequest(collection, query.K, query.EmbeddingModel, query.Mode, query.Rerank);

        IReadOnlyList<VectorMatch>? matches;
        try
        {
            matches = await pipeline.SearchAsync(retrieval, query.Query!, query.Model, cancellationToken);
        }
        catch (RetrievalRefusedException ex)
        {
            // Phase 184: the caller's to fix, so a 400 whatever OnMissing says.
            return Results.Json(new { error = ex.Message, code = ex.Code }, JsonOptions, statusCode: RetrievalRefusedException.Status);
        }
        catch (RetrievalUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message }, JsonOptions, statusCode: StatusCodes.Status424FailedDependency);
        }

        var hits = (matches ?? Array.Empty<VectorMatch>()).Select(ToHit).ToArray();
        return Results.Json(new SearchResponse(collection, query.Mode ?? "vector", hits), JsonOptions);
    }

    private static SearchHit ToHit(VectorMatch match)
    {
        string? documentId = null;
        int? page = null;
        if (match.Metadata is { } metadata)
        {
            metadata.TryGetValue("documentId", out documentId);
            if (metadata.TryGetValue("page", out var rawPage) && int.TryParse(rawPage, out var parsed))
            {
                page = parsed;
            }
        }

        var text = ChunkText.Extract(match.Payload);
        var snippet = text.Length <= 280 ? text : text[..280];
        return new SearchHit(match.Id, match.Score, documentId, page, snippet);
    }

    public sealed record SearchQuery(
        [property: JsonPropertyName("query")] string? Query,
        [property: JsonPropertyName("mode")] string? Mode = null,
        [property: JsonPropertyName("k")] int? K = null,
        [property: JsonPropertyName("rerank")] bool? Rerank = null,
        [property: JsonPropertyName("model")] string? Model = null,
        [property: JsonPropertyName("embeddingModel")] string? EmbeddingModel = null);

    private sealed record SearchResponse(string Collection, string Mode, IReadOnlyList<SearchHit> Hits);

    private sealed record SearchHit(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("score")] double Score,
        [property: JsonPropertyName("documentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DocumentId,
        [property: JsonPropertyName("page"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Page,
        [property: JsonPropertyName("text")] string Text);
}
