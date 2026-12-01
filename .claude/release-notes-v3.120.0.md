# InferHub v3.120.0: text jobs on a node with no coordinator

Phase 159. Text jobs (v3.103) — a long chat submitted, followed by id and read when done — were a coordinator feature. A node
running on its own answered `/api/jobs` with a 404, so the owner of a single box had no way to hand it a long answer and come
back for it. v3.118 and v3.119 then added persistence, OpenAI's shape and `Idempotency-Key`, all on the coordinator only.

## What changed

- **A solo node serves `/api/jobs` and `/v1/jobs`.** Same bodies, same status JSON, same answer in both dialects
  (`chat.completion` under `/v1/jobs`), same cancel, same events stream, same refusals. `Idempotency-Key` makes a retry the same
  job on a node too. `Jobs:Persistence=file` keeps a finished answer across a restart with the same rules: the window counted again
  on load, the request never written, an interrupted job back as `hub_restarted`.
- **It is the coordinator's own code.** The job, its store (caps, archive, window, idempotency) and everything a caller sees (the
  submit body, the status, both dialects, the error shape) moved into the shared library; the coordinator and the node each run
  a job their own way on top of it — the coordinator through its routing, a node on its own engine. So the two cannot disagree
  about what a caller gets or how long an answer is kept.
- **On a node the wait is its slot gate.** With `Node:MaxConcurrency` set, a job that finds every slot taken stays `queued`
  ("all 1 of this node's slots are busy") and goes when one frees, for up to `Jobs:QueueSeconds`.
- One owner per node: `GET /api/jobs` lists every job on the box (with `persistence`); there is no `/api/admin/jobs` on a node.
- The node images set `Jobs__DataDirectory=/data/jobs`; the node's `appsettings.json` has the `Jobs` section, defaults as on
  the coordinator.
- The restart sentence now says "the server restarted while this job was …" on both; the code is still `hub_restarted`.
- Nothing changes for a coordinator: its suites for jobs, persistence and idempotency pass unchanged.

## Checked live

A node built from source, solo, on this machine's Ollama with `smollm:135m`, `Jobs:Persistence=file`, `Node:MaxConcurrency=1`,
an API key:

- `POST /v1/jobs` with `Idempotency-Key`, sent twice: one job id, one job; it succeeded with a `chat.completion`.
- Two 3 000-token generates: the first `running`/`generating`, the second `queued`/`waiting` behind the one slot.
- Node stopped and started: the first answer came back word for word; the two cut jobs came back `hub_restarted`, one "while
  this job was running", one "while this job was queued", neither sent again. The prompt was in none of the files. `DELETE`
  removed the answer's files.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-node:3.120.0` (revision `638f45a`), solo, on a named volume at `/data`, with
`Jobs__Persistence=file`, `Node__MaxConcurrency=1`, an API key and this machine's Ollama: the same run as above — one job for two
submits under one key, the second long job `queued` behind the first, and after `docker stop` + `docker start` the answer back word
for word and both cut jobs `hub_restarted` (running, queued). `/data/jobs` held the files, owned by `app`; the prompt was in none.

The first CI run of the tag failed on two timing tests unrelated to this phase (`EgressCheckMeshTests`, then
`PriorityTests.WaitingForCapacityAHigherClassGoesFirst`, which also failed once on v3.108); both pass locally, and the third run
was green.

## Tests

- `SoloTextJobTests` (new, Mesh): a job followed and read through the node's own composition root over real Kestrel; `/v1/jobs`
  with the request translated at the edge; the gate waited out; a cancel reaching the engine; the next process reading the answer
  and failing what was cut; idempotency; refusals.
- `TextJobWireTests` (new, Shared): the submit body in both dialects, refusals, the OpenAI answer while running and when done,
  the error shapes, the status never carrying content.
- The coordinator's `TextJobTests`, `TextJobArchiveTests` and `TextJobMeshTests` (including v3.119's idempotency tests) unchanged
  in what they assert.
- The whole solution: 3081 passed, 74 skipped (Postgres, Qdrant and other gated suites), 0 failed.

## Not established

- **A cluster** still keeps jobs per coordinator (v3.118).
- **The Windows setup** does not ask about jobs; a Windows-service node reads the `Jobs` section from its settings like any key.
- **A retrieval header on a job** is still refused rather than applied, on both.

Zero new packages; `InferHub.Shared.csproj` is still empty.
