# InferHub v3.118.0: a job kept across a restart, and asked in OpenAI's shape

Phase 157. Text jobs (v3.103, `/api/jobs`) lived in the hub's memory only. Updating the coordinator, or a crash, turned
every job id a caller held into a `404` that reads like a job that never existed, and an answer nobody had fetched yet was
gone. And a job could only be submitted in Ollama's body, so an OpenAI SDK user had to speak a second dialect for it.

## What changed

- **`Jobs:Persistence=file`.** Each job's record, and a finished job's answer, are kept under `Jobs:DataDirectory`
  (`/data/jobs` in the image). A hub that starts reads them back before it answers its first request, so a caller holding
  a job id gets its answer after a restart.
- **The answer is kept `Jobs:RetentionSeconds` and not one second longer**, counted again on load: a hub that was down for a
  day deletes yesterday's answers before serving anything. `Jobs:MaxJobs` is applied on load too. `DELETE` removes the files
  at once; the retention sweep does the same.
- **The request is never written.** A job the restart caught waiting or generating comes back `failed`, code `hub_restarted`,
  `503` with `Retry-After: 1`, and a sentence telling the caller to submit it again. It is not sent a second time: the hub
  kept no copy of what was asked. That is the same line durable image jobs (v3.24) drew.
- **`none` is the default** and writes nothing: no directory is created, and a restart loses every job, exactly as in 3.117.
  An unknown value stops the hub at startup instead of quietly meaning `none`.
- **`/v1/jobs`.** The same jobs, submitted with the body `/v1/chat/completions` or `/v1/completions` takes
  (`kind`: `chat.completions` or `completions`, or inferred from `messages`), answered with the object those routes return:
  `chat.completion` with id `chatcmpl-<job id>`. While it runs, `/result` is a `202` with the text so far and
  `finish_reason: null`; errors are OpenAI's envelope. `"dialect": "openai"` does the same on `/api/jobs`. A job answers in the
  shape it was submitted in, whichever prefix reads it. The node still gets Ollama's request.
- The console's Jobs panel says whether jobs are kept on disk; `/api/admin/jobs` has `persistence`; each status has `dialect`.

## Checked live

A coordinator and a node built from source, the node on this machine's Ollama with `smollm:135m`,
`Jobs:Persistence=file`:

- `POST /v1/jobs` → `succeeded`, two files on disk (record and answer). Hub stopped and started: the status, the
  `chat.completion` result (`"Hello! How can I help you today?"`, 200) and `/api/admin/jobs` `persistence: file` all back.
- A 4 000-token generate, hub stopped while it was `generating`: after the start it is `failed`, `hub_restarted`, 503,
  and was not dispatched again. The prompt was in none of the files. `DELETE` of the finished job left only the other
  job's record.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.118.0` (revision `50afdb4`) on a named volume at `/data`, with
`Jobs__Persistence=file` and API keys, a node from the release build beside it on `smollm:135m`: a `/v1/jobs` chat
finished, `/data/jobs` held its two files owned by `app`, and after `docker restart` the same `chat.completion` came back
(200) and `/api/admin/jobs` said `persistence: file`. `DELETE` left `/data/jobs` empty.

## Tests

- `TextJobArchiveTests` (new, Coordinator): a second registry over the same directory reads the answer back; an
  interrupted job comes back failed, is never dispatched, and is written back as failed; the window and the cap on load
  delete the files; delete and the sweep unlink; the prompt is on no file and the answer only in its own; a record whose
  answer is gone says `answer_lost`; `none` creates nothing; the validator refuses an unknown value; a leftover `.tmp` and
  an orphan answer are deleted on load.
- `TextJobMeshTests` (Mesh): `/v1/jobs` over a real node in OpenAI's shape, read from both prefixes, OpenAI errors; a second
  hub over the first one's directory answers the job and `DELETE` empties it.
- The whole solution: 3063 passed, 74 skipped (Postgres, Qdrant and other gated suites), 0 failed.

## Not established

- **A cluster.** Each hub keeps its own directory; a standby that takes over answers `404` for the old primary's jobs. No
  `postgres` archive.
- **Solo mode** still has no jobs.
- **`pieces` of an interrupted job** is the count when it was last written (its dispatch), not when the hub stopped — the
  archive is written on arrival, on dispatch and at the end, never per piece.
- **A full disk** costs the archive (a warning in the log), never the job; not exercised outside the unit's error path.
- The status answered "succeeded" a moment before the files were on disk; a hub killed in that moment loses the answer, and
  the job comes back `hub_restarted`.

Zero new packages; `InferHub.Shared.csproj` is still empty.
