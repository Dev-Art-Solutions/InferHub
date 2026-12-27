# InferHub v3.146.0: `name` and `name:latest` are one model

Phase 185. Ollama lists a model as `nomic-embed-text:latest` and answers to `nomic-embed-text`. The coordinator matched names
exactly, so the short name was a `404` with the model on the fleet. The coordinator's own shipped default,
`VectorStore:DefaultEmbeddingModel: nomic-embed-text`, had the same problem: on an Ollama node, search and ingestion did not work
until somebody added `:latest` to the setting. Found while building the rig for 3.145.

## What changed

A name nobody holds as written is looked for in its other spelling.

- **The name a node lists always wins.** The other spelling is used only when no node, and no member of an active-active cluster,
  holds the one asked for. `llama3:8b` is still another model.
- **The answer carries the name that was asked for**; `X-InferHub-Model` says the one the node lists, as it does for an alias. The
  node is sent the name it lists.
- **Where:** chat and completions in every dialect, embeddings, text jobs, batches, document ingestion, search, `/api/vector`,
  retrieval inside a chat and its reranker, and `GET /v1/models/{id}` (also in Google's shape, also on a solo node).
- **`AllowedModels` may name a model either way.** Outside the list the answer is still the `404` of a model nobody holds.
- **`POST /api/admin/models/{model}/ensure` counts a node that lists `:latest`.** It used to see no holder and send a node a pull.

## Upgrading

Nothing to configure. A request that found a node before finds the same nodes. Three things to know:

- A setting changed to `nomic-embed-text:latest` as a workaround keeps working.
- An alias written for the very name (`"Name": "llama3"`) still answers it, even with `llama3:latest` on a node.
- `AllowedModels: ["llama3"]` now also admits `llama3:latest`, and the reverse.

Usage and metrics are recorded under the name the node lists.

## Tests

Shared `ModelTagTests`; Coordinator `ModelNameTagTests`, plus cases in `RerankerTests` and `ClusterForwardingTests`; Mesh
`ModelAliasTests` for a solo node's lookup. With the lookup switched off, 19 of them fail. Whole suite: 3641 passed, 83 skipped
(gated), 0 failed.

## Checked live, from source

A coordinator with the default embedding model as shipped, and a node over a CPU-only Ollama that lists `phi3:latest` and
`nomic-embed-text:latest`. Asked with the short names: a chat, a streamed OpenAI chat, embeddings, an ingest, a search, a chat with
retrieval, a model lookup, two keys with a list, and `ensure`. 13/13. The same script against v3.145.0 built from its tag: 4/12
(`ensure` was left out there, because that version would have started a real pull). The four that pass are the ones that should not
change: the list, the listed name, another tag, and a model outside a key's list.

## Checked on the published images

`inferhub-coordinator:3.146.0` and `inferhub-node:3.146.0`, both revision `662fd30`, their `/app` pulled from GHCR and run natively
(binaries, not the containers: the images' OS layers were not exercised), over the same CPU-only Ollama:

- The published coordinator with a node from source, the same requests: 13/13.
- The published node in solo mode, asked with the short names: a model lookup, another tag refused, a chat, an ingest and a search
  with `nomic-embed-text`. 5/5.

## Not established

- `ensure` has no automated test; it was checked live.
- An active-active cluster was checked by the suite, with two hosts and real HTTP, not with a live pair of coordinators.
- Still exact: image, audio, video and rerank tool models, Brio and llama.cpp's own routes, organisation grants, community rates, a
  cloud provider's `ModelMap`.
- A solo node whose engine lists a bare `foo` still sends that engine `foo:latest` when asked for it. Ollama always lists a tag, so
  this is about other engines.
