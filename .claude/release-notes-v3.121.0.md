# InferHub v3.121.0: text jobs across a coordinator cluster

Phase 160. Text jobs (v3.103) — a long chat submitted, followed by id and read when done — lived on the coordinator that
accepted them. With several coordinators behind a load balancer (active-active, v3.92) that broke in three places, all found in
the code before anything was written:

- a job for a model only another coordinator's nodes held was never passed on: it waited out its 503s for `Jobs:QueueSeconds`
  and failed, while the cluster could answer it (the submit names its model at `request.model`, where nothing looked);
- polling a job id on any coordinator other than the one that issued it was a 404;
- `Jobs:Persistence=file` is a directory on one machine, so a finished answer went with the machine.

And one in standby mode: a standby refused `/v1/jobs` but **accepted** `/api/jobs`, and the job then waited ten minutes on a
coordinator with no nodes.

## What changed

- **A job goes where the model is.** In `Cluster:Mode=active-active`, a submit to `/api/jobs` or `/v1/jobs` for a model no node
  of this member holds, and another member's nodes do, is passed to that member once, as the client; the `202` comes back with
  `X-InferHub-Forwarded-To` and a `Location` any member answers.
- **Its id works on any member.** `GET` / `DELETE` of `/api/jobs/{id}…` and `/v1/jobs/{id}…` (status, `/result`, `/events`) on a
  member that does not hold the job is passed to each other member until one has it — as image job ids already were.
- **`Jobs:Persistence=postgres`** keeps each job's record and a succeeded job's answer in the cluster's own Postgres
  (`Cluster:ConnectionString`, table `text_jobs` in `Cluster:Schema`), for `RetentionSeconds` and not longer. A member that is asked
  for a job nobody holds reads the row: a finished job is served; a job that was running on a member that is gone comes back
  `failed`, code `hub_restarted`, naming that member, and is not sent again — the request is never stored, as with `file`. The fail
  is a conditional write, so of several members failing one job one wins, and a member that finished it a moment earlier is
  believed. A member loads only its own rows at start; once a minute the table is cleaned of what is past the window, including
  rows of members that stopped. Refused at startup without `Cluster:Enabled`, and on a solo node.
- **A job on a member that is alive but did not answer** is a `503` + `Retry-After: 5`, code `job_elsewhere`, naming the member —
  not a 404. Found live (below).
- **A standby refuses `/api/jobs`**, as it refused `/v1/jobs`. `/api/admin/jobs` stays served.
- A deployment that changes no config behaves as v3.120: the forwarding runs only in an active-active cluster, `none` and `file`
  are untouched, and their suites pass unchanged.

## Checked live

Two coordinators built from source, `hub-a` and `hub-b`, active-active over one Postgres 16 with `Jobs:Persistence=postgres`; a
node on `hub-b` only, on this machine's Ollama (`smollm:135m`); a second node on `hub-b` over a stub upstream that streams one word
every half second, to have a job still running when a coordinator is killed.

- `POST hub-a/api/jobs` for `smollm:135m`: `202`, `X-InferHub-Forwarded-To: hub-b`. `GET hub-a/api/jobs/{id}/result`: the answer,
  passed on to `hub-b`; the same from `hub-b` directly. The row: owner `hub-b`, `succeeded`, the answer beside it.
- `POST hub-a/v1/jobs` for the slow model: forwarded, `running`. `hub-b` killed (`Stop-Process -Force`).
  - **The first build answered 404 for the next 15 seconds** — the dead member is still in the peer list until its heartbeat is a
    lease old, the forward fails, and the member that runs the job looked alive. Fixed: `503` + `Retry-After`, `job_elsewhere`,
    naming `hub-b`. Rebuilt and run again: `503 job_elsewhere` at once, then after the lease `503 hub_restarted` — "the
    coordinator 'hub-b' that ran this job stopped while it was running; it was not sent again".
  - The finished `smollm` job, read from `hub-a` after `hub-b` was gone: `200`, the answer word for word, from the Postgres row.
  - The interrupted row afterwards: owner `hub-a`, `failed`.

## Checked on the published image

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.121.0` (revision `86a5553`), two containers `hub-a` and `hub-b` on one
Docker network, active-active over a Postgres 16 container with `Jobs__Persistence=postgres` and an API key; the same two nodes
(Ollama `smollm:135m` and the slow stub) connected to `hub-b` only:

- Both jobs submitted on `hub-a`: `202`, `X-InferHub-Forwarded-To: hub-b`. The finished answer read through `hub-a`, passed on.
- `docker kill p160-hub-b` while the slow job ran: at once `503 job_elsewhere` (`Retry-After: 5`), after the lease `503
  hub_restarted` naming `hub-b`; the finished answer read from `hub-a` alone, from the table. Rows afterwards: `hub-b`
  `succeeded`, `hub-a` `failed`. No record held the prompt.

Only the coordinator image changed; the nodes were built from the same commit.

## Tests

- `ClusterForwardingTests` (Coordinator, real sockets): a text job submit passed on by `request.model` on both prefixes; one this
  member can run, or nobody can, stays; a text job id found on the member that holds it on four routes (status, result, events,
  delete).
- `ClusterRoleTests`: a standby refuses `/api/jobs`, a job's result and `/v1/jobs`; `/api/admin/jobs` stays served.
- `TextJobClusterTests` (new, Shared): the miss path over a stand-in shared archive — a finished job served and held, an interrupted
  one failed naming its member, a live member's job left to it (and named, not 404), a finish that lands first believed, somebody
  else's job and one past the window not found, a local archive never asked, the sweep's once-a-minute expiry with the longest a job
  can live, and the validator.
- `PostgresTextJobArchiveTests` (new, Coordinator, gated on `INFERHUB_TEST_POSTGRES`, run against Postgres 16): two members over one
  database — each loads only its own, the other reads a finished one with its answer; another member's book serves the finished job
  and fails the interrupted one; six members failing one job at once, one winner, and none beats a finish; the expiry; the table's
  columns (no place for a request). An unreachable database costs the archive and throws nothing (ungated).
- Checked that the tests can fail: dropping the `status` condition from the conditional fail turns the race test red; reading the
  top-level `model` instead of `request.model` turns both submit-forwarding tests red.
- The whole solution: 3107 passed, 0 failed with no database; the Postgres-gated job, lease and cluster suites passed against a real
  one. The pgvector suites were not run (the test Postgres had no pgvector; nothing in them changed). One run of
  `TextJobTests.WithNoQueueTimeA503IsTheJobsFailure` failed under the full parallel run and passed in every run after it, alone and
  in the full suite; it does not go through the code this phase changed.

## Not established

- **A merged `GET /api/jobs`** across members — each member still lists its own (a merged list that silently left out a member
  that did not answer would lie).
- **`Idempotency-Key` across members** — a retry that reaches another member starts a second job.
- **Image jobs** stay per member (pictures are not row data).
- **A running job is not resumed elsewhere** when its member stops — nothing holds the request.
- **Standby mode with `postgres`** (a promoted standby reading the old active's finished jobs) is covered by the same code path and
  the archive tests, but was not run live; the live run was active-active.

Zero new packages; `InferHub.Shared.csproj` is still empty.
