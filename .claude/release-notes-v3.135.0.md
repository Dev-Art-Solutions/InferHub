# InferHub v3.135.0: a model named for retrieval answers to the key's list

Phase 174. A client's `AllowedModels` now covers every model the coordinator runs *beside* a request: the embedding
model named on a vector upsert, a document ingest, a search or a chat's inline retrieval, and the model a search
reranks with. Before this release a key limited to `["llama3"]` could still make the fleet run any embedding model, or
a chat on any model through the reranker, by naming it on those routes.

## Upgrading

Nothing to change for a client with no `AllowedModels`. For a client with one:

- A model it **names** on a retrieval route must be on its list, or the route answers as it does for a model the fleet
  does not have.
- The operator's own choices, `VectorStore:DefaultEmbeddingModel` and `Ingestion:EmbeddingModel`, answer every key,
  named or not. A key that never names an embedding model sees no change.

## What changed

| Where the model is named | Outside `AllowedModels` |
|---|---|
| `model` on `/api/vector/{collection}/upsert`, `/query`, `/retrieve` (with `text`) | the route's answer for a model nobody holds |
| `model` on a document ingest | the same |
| `embeddingModel` on `/api/collections/{collection}/search` and `/api/retrieve/federated` | the same, per collection |
| `X-InferHub-Retrieve-Model` on a chat with inline retrieval | the same, under `Retrieval:OnMissing` |
| `model` on a search with `rerank: true` | dropped: the order is kept, as when nobody holds it |

- **One check, where every embedding passes.** The coordinator's embedding dispatcher asks the caller's list before it
  routes. Outside it is the same exception as a model no node holds, so every route, the MCP tools that call them and
  a batch's lines answer with the bytes they already gave for one, and nothing is sent to a node.
- **Not a second admission.** It is the list only: the query of a chat's retrieval is still not counted against the
  key's limits a second time (v3.128).
- **A collection a node owns** is embedded on that node, so the coordinator asks the list before it sends the node
  anything: an ingest is a `404` in the sentence of a model nobody holds, a search what the coordinator's own pipeline
  answers for one.

## Checked live

From source: a coordinator with a local vector store (`VectorStore:DefaultEmbeddingModel=all-minilm:22m`) and two
keys, one limited to `qwen2.5:0.5b`, and a node over a CPU-only Ollama holding `qwen2.5:0.5b`, `all-minilm:22m`,
`nomic-embed-text` and `smollm:135m`. Each refused request was compared with the open key naming a model nobody holds,
names swapped:

- The open key embeds with `nomic-embed-text`: the fleet has it.
- The limited key ingests into and searches its collection with the default model, never naming one.
- The limited key naming `nomic-embed-text` on an ingest, a search, `/api/vector/docs/upsert`, `/query`, `/retrieve`,
  a federated search and a chat's `X-InferHub-Retrieve-Model`: on every one the status and body were the open key's for
  `ghost-embed`, and the coordinator sent no embed for `nomic-embed-text` on its behalf (seven refusals in its log).
- A search with `rerank: true` and `model: smollm:135m` from the limited key: still a search; the reranker logged "no
  rerank model resolved". With `qwen2.5:0.5b` it ran the reranker.

**The same script against v3.134.0:** 6 of 13. The limited key's `nomic-embed-text` was embedded on the node every
time — 768-dimension vectors written against a 384-dimension collection (`400`s), a partial document, `500`s — and the
reranker ran a chat on `smollm:135m` for it.

**The published images.** `ghcr.io/dev-art-solutions/inferhub-coordinator:3.135.0` and `inferhub-node:3.135.0`
(revision `1dfd8cb`), `/app` taken from GHCR and run natively over the same Ollama with a fresh vector store: the same
script, 13 of 13.

Tests: 3 455 passed, 83 skipped (Shared, Coordinator, Node, Mesh, Desktop).

## Not established

- **A collection a node owns**, live. The refusal before the owner is asked is covered by tests only; no node owned a
  collection in the live run.
- **Found, not fixed:** a search, a federated search or a chat's retrieval that names an embedding model the key *may*
  use, but whose vectors have another dimension than the collection's, is a `500` (the vector routes say `400`). It was
  so before this release, for every key.
- An ingest refused for its model leaves a `partial` document record with no chunks, exactly as one naming a model
  nobody holds always has.
