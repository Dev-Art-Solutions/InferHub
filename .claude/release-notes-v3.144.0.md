# InferHub v3.144.0: retrieval takes the client's limits

Phase 183. A client's limits — `MaxConcurrent`, `RequestsPerMinute`, `TokensPerMinute`, `TokensPerDay` — have held for chat since
2.7 and for `/api/embed` since 3.128. The routes that fill and search collections were left out: the embeddings they made were
counted against the client and refused nothing. A key whose daily token budget was spent could go on ingesting a library, and a key
limited to one request per minute could search as often as it liked. Now those routes take the same door, once per request.

## What changed

Each request below is checked before anything is embedded, with the answers a chat gets (25 D4): `429` with a window-accurate
`Retry-After` for a rate or concurrency limit, `402` with `Retry-After` at UTC midnight for a spent daily budget.

| Route | Checked |
|---|---|
| `POST /api/collections/{collection}/documents` — hub- or node-owned | always |
| `POST /api/vector/{collection}/upsert`, `/query`, `/retrieve` | when the body has `text`; a `vector` you computed is a store operation and is not checked |
| `POST /api/collections/{collection}/search`, `POST /api/retrieve/federated` | always |

- The body is `{"error": "...", "retryAfterSeconds": n}`, the shape these routes give every other refusal.
- **`AllowedModels` is not asked a second time.** The model is checked where it is embedded (3.135), and the operator's
  `VectorStore:DefaultEmbeddingModel` and `Ingestion:EmbeddingModel` still answer every key — a key limited to its chat models
  still searches the collections it was given.
- Reading a collection (`GET` of documents, chunks, records) is not checked. A search in `keyword` mode is checked though nothing
  is embedded: one rule per route.
- The query a chat with inline retrieval embeds is still part of that chat and is admitted once, with the chat.
- An MCP tool that ingests or searches runs the same route, so it passes the same check, once.
- A test reads the coordinator's route table and fails if a POST under `/api/vector/{collection}/`, `/api/collections/{collection}/`
  or `/api/retrieve` does not take the door — the route somebody adds next will not be the hole.

## Upgrading

Clients with no limits see no change: one dictionary lookup per request. A client **with** limits now spends its
`RequestsPerMinute` and `MaxConcurrent` on ingests, searches and text queries as well as on chats. If a key drives a bulk
ingest beside interactive chat, give the ingest its own key.

## Tests

Coordinator `RetrievalAdmissionTests`, 19, over real Kestrel with the real embedding dispatcher and meter: a 429 with
`Retry-After` that sends nothing to the fleet and a 402 after a metered embed, on each of the six routes; the slot given back;
a caller's vector not admitted; a limited key on the operator's default model; a node-owned ingest refused before the owner is
asked; no limits as before; reads not admitted; the route-table guard. With the filter switched off, 14 of the 18 behaviour
tests fail (the four that pass are the "as before" ones).

## Checked live, on the published coordinator

`inferhub-coordinator:3.144.0`, revision `9e38f4a`, its `/app` pulled from GHCR and run natively (binaries, not the container —
the image's OS layer was not exercised), with a node from source over a CPU-only Ollama holding `all-minilm:22m`:

- Six keys at `RequestsPerMinute=1`, one per route: each route answered `200`, then `429` with `Retry-After` and `retryAfterSeconds`.
- On an already spent key, a ready-made `vector` upsert and a document listing were `200`.
- A key at `TokensPerDay=1`: a search `200`, then a text query `402` with `Retry-After`.
- A key limited to `qwen2.5:0.5b` searched with the operator's default embedding model; a key with no limits searched five times in a row.

12/12. The same script against the published 3.143.0 (revision `f160bd0`): 5/12 — every one of the seven limits let the request through.
No Docker was used; the extracted binaries and the rig's data were deleted after the run.

## Not established

- A solo node has no client limits, so nothing changed there.
- These routes do not write to the audit trail (125) or run in priority classes (126); they are not chats.
- A search, a federated retrieval or a chat's retrieval with an allowed embedding model of the wrong dimension still answers
  `500` (the vector routes answer `400`). Found in 3.135, still open.
- `MaxConcurrent` was checked by sequential requests (the slot comes back); two requests racing for one slot were not raced
  over HTTP — the counter is the one chat has used since 2.7.
