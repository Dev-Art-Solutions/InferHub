# InferHub v3.122.0: a file of requests in, a file of answers out

Phase 161. A caller with ten thousand prompts to run overnight had two choices on InferHub: send ten thousand requests, or
submit ten thousand text jobs (v3.103) and keep their ids. Each one was admitted, routed and metered, but nothing on the hub
knew they belonged together, nothing kept them out of the way of interactive traffic unless an operator had made the key
`background` (v3.86), and `client.batches.create(...)` in every OpenAI SDK answered 404.

## What changed

The coordinator speaks OpenAI's Batch API, as far as a batch needs it:

- **`/v1/files`** — `POST` (multipart, `purpose=batch`), `GET` (list), `GET /{id}`, `GET /{id}/content`, `DELETE /{id}`.
- **`/v1/batches`** — `POST {input_file_id, endpoint, completion_window: "24h", metadata}`, `GET /{id}`, `GET` (list, with
  `limit` and `after`), `POST /{id}/cancel`. Endpoints: `/v1/chat/completions`, `/v1/completions`, `/v1/embeddings`.
- **A line is an ordinary request**, sent by the hub on behalf of the key that created the batch: the same admission, client
  limits, routing, queues, slot wait, organisations, providers and metering as the route it names. An embeddings line is
  metered to that key too, not to `anonymous`.
- **`Batches:Parallel` (4) lines per batch at once**, and with priority classes on, at `background` (`Batches:Priority`;
  never above the client's own class).
- **A 503 (fleet full, nobody sharing) or a 429 (the client's own limit) is waited out** until the batch's window
  (`Batches:WindowSeconds`, 24 h) ends; what is unanswered then is `batch_expired` and the batch `expired`. A cancel stops the
  lines in flight — the node is told — and starts no other (`batch_cancelled`).
- **The output file holds the 200s, the error file the rest**, each in the input's order, in OpenAI's line shape.
- **A bad file is refused whole**: the create call checks every line and answers a `failed` batch with `errors` by line number
  (`duplicate_custom_id`, `mismatched_endpoint`, `invalid_json_line`, …). Nothing is sent.
- **Everything is in memory.** Files are prompts and answers: kept `Batches:RetentionSeconds` (24 h) or until `DELETE`, all of
  them bounded by `Batches:MaxStoredBytes` (512 MiB — an upload past it is a 503 and nothing is dropped to make room), one upload
  by `MaxFileBytes` (32 MiB), read section by section so the upload does not touch the disk either. A restart loses every file
  and batch. Nothing logs a line or an answer.
- `GET /api/admin/batches` lists every batch with its client and counts, never a line.
- Active-active clusters: a batch, its files and a create that names an input file are found on the member that holds them.
- A line runs on `Batches:LineDeadlineSeconds` (3600), not on `Dispatcher:TimeoutSeconds`; the blocking dispatch now takes a
  deadline from the flow when one is set (`DispatchDeadlineScope`), which nothing but a batch line sets.
- A deployment that changes no config: every existing route behaves as in v3.121. `/v1/files` and `/v1/batches` are new routes,
  under the bearer guard (checked by `OpenAiAuthTests`).

Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty.

## Checked live

A coordinator and a node built from source, on this machine's Ollama, driven by the **official OpenAI Python SDK (`openai`
3.62.2)** — `files.create` → `batches.create` → `batches.retrieve` → `files.content`, nothing InferHub-specific in the script:

- 12 chat lines on `qwen2.5:0.5b` ("What is 3+3? Answer with the number only.") and one line for a model nobody has, three at a
  time: `completed` in 10.6 s, `{completed: 12, failed: 1, total: 13}`; answers `'2'`, `'4'`, `'6'`, `'8'` … with `usage` per
  line; the missing model in the error file with `status_code: 404`, `model_not_found`.
- 5 embedding lines on `all-minilm:22m`: `completed` in 2.0 s, 384 dimensions each.
- A file whose line names `/v1/completions` for a chat batch: `failed`, `errors: [mismatched_endpoint, line 1]`.
- 20 long stories, cancelled after 4 s: `cancelled`, 5 answered and kept, 15 `batch_cancelled`.
- `batches.list(limit=2)` paged with `has_more: true`; the SDK's typed models read every object without complaint.
- `grep` of both processes' logs for the prompts: nothing. Accepted and finished lines name the batch, the count and the client.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.122.0` (revision `3493281`) in Docker with an API key, a node built from
source on the host's Ollama, the same SDK script with the key:

- 12 chat lines and one missing model: `completed` in 3.0 s, 12 answers (`'2'`, `'4'`, `'6'`, `'8'` …) and one 404; 5 embedding
  lines: 384 dimensions each; the bad file: `failed`, `mismatched_endpoint` on line 1; 20 long stories cancelled: 3 kept, 17
  `batch_cancelled`; the list paged.
- `/v1/batches` without the key: 401.
- After the upload, `/tmp` in the container held no `ASPNETCORE_*` file, and `find /` found none anywhere; the container's log
  named the batches and their counts and no prompt.
- Container and image removed afterwards.

## Tests

Suite: 3143 passed, 79 skipped (Postgres, Qdrant, Python, the plan folder). In the full parallel run three failed and passed
when run again: the two `ChatGptBackendTests` that fail locally after `appsettings.json` of the coordinator changes (the known
test-bin collision; CI builds clean), and `SoloTextJobTests.UnderPersistenceFileTheNextProcessReadsTheAnswerAndFailsWhatWasCut`,
which read a job file while the archive was writing it (Windows file sharing under load; passed three times out of three
alone). New: `BatchTests` (22), `BatchMeshTests` (4), seven `ClusterForwardingTests` cases, four `OpenAiAuthTests` routes.

## Not established

- **A batch under load from other clients with priority on.** That a line runs as `background` is tested on the context it is
  sent with; a fleet where interactive traffic overtakes a running batch was not measured.
- **A real active-active cluster.** The forwarding is tested over real sockets with stand-in members, not two coordinators.
- **Very large files.** The live run used files of a few kilobytes; 32 MiB of lines and 10 000 lines in flight over hours were
  not run.
- **OpenAI SDKs other than Python.**

## Not offered

Batches on a solo node; `/v1/responses` lines; keeping files and batches across a restart (deliberately — the request is never
written, as with text jobs); a console panel and `/metrics` series for batches.
