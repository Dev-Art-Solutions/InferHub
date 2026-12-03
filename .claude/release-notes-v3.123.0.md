# InferHub v3.123.0: a batch outlives its hub

Phase 162. A batch runs for hours. In v3.122 a coordinator restart — an update, a crash, a host reboot — lost every batch
and every answer, and the caller's `GET /v1/batches/{id}` answered 404: the work was gone and nothing said how much of it had
been done.

## What changed

- **`Batches:Persistence` = `none` (default) | `file` | `postgres`.** With `file`, under `Batches:DataDirectory` (the image:
  `/data/batches`), the hub keeps each batch's record (status, times, counts, and while it runs each line's `custom_id`),
  **each answer as it arrives**, and the output and error files once the batch ends.
- **The input file is never written.** It is the caller's prompts, and the coordinator does not keep prompts (rule 7). So a
  batch is never resumed — it is ended with what it had.
- **A batch the restart caught comes back `failed` with one `hub_restarted` error.** Its output file holds every line answered
  200; its error file holds the rest in the input's order, the unanswered ones as `hub_restarted`, so the caller resubmits
  exactly those `custom_id`s. Nothing is sent again by the hub. A batch with a cancel asked ends `cancelled`.
- **Ended batches and their files are served after the restart** as before; anything past `Batches:RetentionSeconds` is deleted
  on load, not served.
- **`postgres` keeps the same in the cluster's own database** (tables `batches`, `batch_answers`, `batch_files` in
  `Cluster:Schema`; refused at startup without `Cluster:Enabled`). Any member serves an ended batch, answers
  `503 batch_elsewhere` + `Retry-After` while the member running it is alive, and ends a stopped member's batch the way a
  restart would. **The claim comes before the files**: output file ids are derived from the batch id, so a member that lost the
  conditional `UPDATE` and still wrote would overwrite — then delete — the winner's files. It writes nothing.
- **A Batches panel in the console** (client, endpoint, status, lines answered and failed, where they are kept — never a line)
  and on `/metrics`: `inferhub_batches{status}`, `inferhub_batches_ended_total{status}`, `inferhub_batch_lines_total{outcome}`,
  `inferhub_batch_stored_bytes`, every status present at zero while batches are on. No client or model label.
- `GET /api/admin/batches` also reports `persistence` and `retentionSeconds`.
- A deployment that changes no config behaves as v3.122: `none` writes nothing.

Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty.

## Checked live

A coordinator and a node built from source on this machine's Ollama, `Batches:Persistence=file`, driven by the **official
OpenAI Python SDK (`openai` 3.63.0)**:

- A 3-line batch ran to `completed`; a 150-line batch of long stories on `qwen2.5:0.5b` was started, and the hub was killed
  once six answers had arrived.
- After the restart the small batch was `completed` with a byte-identical output file; its input file was `NotFound`.
- The long batch was `failed`, `hub_restarted`: 27 lines in the output file (every one that had come back before the kill),
  123 in the error file, all `hub_restarted`, the counts unchanged a few seconds later — nothing was sent again.
- A third start logged "Restored 2 ended batch(es) and ended 0"; the console's Batches panel showed both, with the restart
  sentence; the `inferhub_batch*` series were on `/metrics`.
- The data directory held records, answers and output files, and no request body.

## Tests

Suite: 3149 passed, 83 skipped (Postgres, Qdrant, Python, the plan folder). Against a real Postgres 16 the four
`PostgresBatchArchiveTests` pass; the vector Postgres suites fail there because that image has no pgvector, as before. New:
`BatchArchiveTests` (6) — a restart serves an ended batch while its input is gone, an interrupted batch fails with its answers
and nothing is dispatched, the error file's order, the window on load, the validator, the series; `PostgresBatchArchiveTests`
(4, gated) — own rows on load, the claim, a member serving, ending and waiting for another's batch, and a member that loses
the claim writing nothing (red under the old order).

## Not established

- **Two live coordinators over Postgres.** The cluster path is tested against a real Postgres with two archives and two
  registries in one process, not with two running hubs and a member killed mid-batch.
- **A full disk** under `file`: an answer that cannot be written is logged and the batch runs on; not provoked.
- **Very large batches** across a restart (thousands of answers on load).

## Not offered

Resuming a batch (needs the input, which is never kept); batches on a solo node; `/v1/responses` lines.
