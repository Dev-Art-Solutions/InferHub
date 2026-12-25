# InferHub v3.145.0: a query of the wrong length is a 400

Phase 184. A collection holds vectors of one length, the length of the model that filled it. Asking it with a model of another
length is easy to do by accident: `Ingestion:EmbeddingModel` fills a collection, `VectorStore:DefaultEmbeddingModel` asks it, and
nothing makes the two agree. Until now the vector routes answered that with a `400`, while a search, a federated retrieval and a
chat with `X-InferHub-Retrieve` answered with a bare `500` and nothing to say why. Found in 3.135; closed here.

## What changed

The query is checked once, after it is embedded and before any store or node replica is asked. A vector of the wrong length is a
`400` naming the model, both lengths and the collection, and saying which field picks the model:

> embedding model 'all-minilm:22m' gives vectors of 384 dimensions; collection 'docs' holds vectors of 768. Ask with the model
> the collection was filled with (embeddingModel on a search, X-InferHub-Retrieve-Model on a chat)

| Where | Answer |
|---|---|
| `POST /api/collections/{collection}/search` | `400` `{"error": "...", "code": "embedding_dimension_mismatch"}` |
| `POST /api/retrieve/federated` | `200`; that collection's source is `"status": "refused"` with an `"error"`, the other collections answer |
| a chat or generate with `X-InferHub-Retrieve` — Ollama, OpenAI Chat Completions and Responses, Anthropic Messages, Gemini | `400` in the dialect's own envelope (`invalid_request_error` and `code: embedding_dimension_mismatch` on OpenAI's two); the chat is not sent |

- **The same on a solo node**, which runs the same retrieval code.
- **A collection a node owns:** the owner refuses its corpus search with a `400` and the hub passes it on. An owner older than
  3.145 still answers as before (the hub's `503`).
- **`Retrieval:OnMissing=passthrough` does not change it.** That setting is for retrieval that cannot happen *now* — no embedding
  node, no collection. This one never can with that model, and passing the chat through would answer it ungrounded every time.
- A missing collection keeps its own answer (`404` on a search, OnMissing on a chat). A `keyword` search embeds nothing and is
  not checked.

## Upgrading

Nothing to configure. A request that used to get a `500` now gets a `400`; one that worked is unchanged. Each retrieval now reads
the collection's length from the store once (in memory for the `local` provider; one request for Qdrant and pgvector).

## Tests

Coordinator `RetrievalDimensionTests`, 16: the search, the model the caller named, keyword unaffected, federated per source,
six chat dialects never dispatched, OnMissing passthrough still `400`, the right length as before, a missing collection as
before, a node owner's `400` passed on and an older owner's failure still `503`. With the check switched off, 11 of the 16 fail
(the five that pass are the "as before" ones). Mesh `SoloRetrievalDimensionTests`, 3: a solo node's search and chats, and the
owner's corpus search refused with `400`. Whole suite: 3632 passed, 83 skipped (gated), 0 failed.

## Checked live, from source

A hub with `Ingestion:EmbeddingModel=nomic-embed-text:latest` (768) and `VectorStore:DefaultEmbeddingModel=all-minilm:22m` (384),
a node over a CPU-only Ollama: a document ingested into `docs` (768) and another into `small` (384), then a search, a federated
retrieval and chats in three dialects. 9/9. The same script against v3.144.0 built from its tag: 4/9 — the search, the federated
retrieval and the three chats each answered `500` with an empty body.

## Checked on the published images

`inferhub-coordinator:3.145.0` and `inferhub-node:3.145.0`, both revision `664411a`, their `/app` pulled from GHCR and run
natively (binaries, not the containers — the images' OS layers were not exercised), over the same CPU-only Ollama:

- The published coordinator with a node from source, the same nine requests: 9/9.
- The published node in solo mode, its corpus filled with `nomic-embed-text:latest` and asked with `all-minilm:22m`: the search
  `400` with the code, the same search with `embeddingModel` naming nomic `200`, an OpenAI chat with retrieval `400`
  `invalid_request_error`. 4/4.

No Docker was used; the extracted binaries and the rig's data were deleted after the run.

## Not established

- The collection's length is not remembered, so every retrieval reads it from the store.
- A node-owned collection's refusal crossing a real connection was checked by the suites (the owner's executor and the hub's
  mapping, each against the other's contract), not by a live hub with an owner.
- Ingesting into a collection with a model of the wrong length was already a `400` on `local`; not re-checked on Qdrant or pgvector.
- Found while building the rig, not changed: the hub finds a model's holders by its exact name, so a request for
  `nomic-embed-text` does not reach a node whose Ollama lists `nomic-embed-text:latest`.
