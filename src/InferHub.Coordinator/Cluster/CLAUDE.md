# InferHub.Coordinator/Cluster — agent context

**Scope: `src/InferHub.Coordinator/Cluster/`.** The multi-coordinator lease, the split-brain fence,
the standby's refusal set and the signals a load balancer in front of two hubs needs; since 160, text jobs across members.

> **Read the root `CLAUDE.md` first**, then `src/InferHub.Coordinator/CLAUDE.md` — this is a subtree
> of that host and every rule there still binds.

**Split out in phase 69 (69 D8), for 62 D6's and 67 D6's reason and no other:** the coordinator's
file was at 1076 of 1100 and a phase cannot land its decisions in a file with one line of headroom.
Phase 32 is the largest coherent subtree the backend-health phase had nothing to do with, and it
moved **whole and unedited**.

## Related context

- The host this belongs to: `src/InferHub.Coordinator/CLAUDE.md`
- The node that reconnects when leadership moves: `src/InferHub.Node/CLAUDE.md`

## Decisions recorded here

### Phase 32 (multi-coordinator: standby hub & warm failover) — also load-bearing

**D1 — Standby and active share the *same* Postgres, so rule 4 is untouched.** There is no new
source of truth: the lease row is a mutual-exclusion token, never state anyone reads to answer a
request, and the vector store and usage ledger are the same external stores both hubs already
used. The coordinators are interchangeable readers/writers of one durable store, not two
authorities. Everything else on a hub (registry, affinity, metrics, audit) is *derived* and
rebuilds as nodes reconnect — which is exactly why a promoted standby needs no migration step.
**HA targets `postgres` only.** Under `local` the raw store is per-hub; clustering it is future
work, and `Cluster:Enabled=true` over a `local` store would be two authorities wearing one name.

**D2 — A lease row, not a PG advisory lock.** The obvious alternative was rejected on purpose: an
advisory lock is scoped to a *session*, so a pooled connection dropping silently releases
leadership with nothing to observe, and it carries no expiry and no fence a partitioned holder can
reason about **locally**. [PostgresClusterLease](src/InferHub.Coordinator/Cluster/PostgresClusterLease.cs)
is one conditional upsert — `ON CONFLICT DO UPDATE … WHERE holder = me OR expires_at <= now()`,
`RETURNING` — decided entirely by the database clock, so there is no read-then-write window two
coordinators can both walk through. The fence counter bumps only on a change of holder, never on a
renewal: a bumped fence is how an operator knows leadership actually moved.

**D3 — The split-brain guard is local, and the trade is deliberate.** A partitioned active hub
cannot *be told* it lost the lease — by definition it cannot reach the database that knows. So
[ClusterLeaseService](src/InferHub.Coordinator/Cluster/ClusterLeaseService.cs) demotes when this
instance has not **proved** leadership within the TTL, measured on its own clock from the last
successful renewal. That is the same deadline Postgres uses to hand the lease over, so the two
windows cannot overlap with both hubs serving. The consequence — an unreachable database demotes a
healthy primary after one TTL, taking the mesh down — is correct and is not to be softened: a
request the mesh cannot attribute to a single leader is worse than a `503` a load balancer routes
elsewhere. `Cluster:RenewIntervalSeconds` is validated at ≤ TTL/3 so ordinary packet loss cannot
flap leadership. A clustered hub starts **standby** and is promoted only on a real acquisition;
starting active would give every cold boot a two-primary window.

> **The deadline is checked *before* any I/O, and the attempt is bounded by what is left of it.**
> Found by pulling the plug on Postgres under the running stack: the round-trip itself burned
> Npgsql's connect timeout, so demotion landed at **23s on a 15s TTL** — and the row frees at 15s.
> That 8s gap is a window in which the standby holds the lease and the old primary still believes
> it leads: precisely the split brain the fence exists to prevent. The loop's sleep is clamped to
> the remaining time too, so tick granularity cannot add slack either. A fence that can be
> outrun by its own health check is not a fence, and only running it found that —
> `SplitBrainTests.TheFenceDoesNotWaitForTheRoundTripToComplete` pins it.

**D4 — Node failover is enforced in the middleware, not in the hub, because a `HubException` from
`OnConnectedAsync` does not fail the client's `StartAsync`.** Found live: by the time
`OnConnectedAsync` runs the handshake has completed, so throwing (or `Context.Abort()`-ing) leaves
the node believing it connected, only to be dropped a beat later with no reason attached — it
cannot tell "standby, try the next endpoint" from "hub is broken". So `/hubs/node` is in
[ClusterRoleMiddleware](src/InferHub.Coordinator/Cluster/ClusterRoleMiddleware.cs)'s refusal set and
a standby answers the *negotiate* with the same `503` clients get. `NodeHub` keeps its own check as
defence in depth. **Do not "simplify" the middleware entry away** — the hub check alone does not
work, and `FailoverTests` crosses the real wire precisely so that cannot regress unnoticed.

**D5 — The hub does not become a load balancer; it becomes honest.** Client failover is a TCP/HTTP
LB or DNS in front of both hubs. What InferHub owes that front is signals: `X-InferHub-Role` on
every response, `role` on `/health`, and a `503` + `Retry-After` on inference against a standby, in
the caller's own dialect (OpenAI envelope on `/v1`, per phase 21/29). **`/health` stays `200` on a
standby** — a standby *is* healthy, it just is not leading, and reporting otherwise has an
orchestrator restart-loop the instance that is supposed to be waiting quietly. Drain on the role or
the inference `503`. Unlike phase-25 admission (which lives in `InferenceCore` because it needs the
model name), the role decision needs nothing from the body, so it belongs in the pipeline before
routing, deserialization or a queue wait.

**D6 — What a standby refuses is a short, explicit list, and status is not on it.** Inference,
ingestion, search, the vector data plane and the node hub. `/health`, `/api/status`, `/metrics`,
`/api/admin/*` and the status page stay served, because "why is nothing being served?" has to be
answerable *from* the instance that stopped serving. A standby that goes dark is a standby nobody
can diagnose.

**D7 — `IF NOT EXISTS` is not atomic, and this is the first phase where that is reachable.** The
existence check and the catalog insert are separate steps, so two coordinators booting at the same
instant both pass the check and one dies on a unique index in `pg_extension` / `pg_namespace` /
`pg_class`. Everywhere else in InferHub bootstrap happens once on one hub, so the race never fired;
here simultaneous startup is the *normal* case, and an HA pair that crashes half of itself on a cold
boot is not HA. [ConcurrentDdl](src/InferHub.Coordinator/Postgres/ConcurrentDdl.cs) is the one place
that retries it — the other session winning **is** success — and **all three** Postgres bootstraps
(the lease, the vector store, the usage ledger) go through it.

> **This shipped broken in v3.0.0, in the two paths that were noted-but-not-fixed.** The lease was
> hardened during the phase; the note said "if the vector store or the usage ledger ever bootstrap
> concurrently, they need the same treatment" — and then v3.0.0 tagged without doing it. Pulling the
> published images and cold-booting two hubs against an empty database, `hub-a` exited 139 on
> `pg_extension_name_index` while `hub-b` came up fine, and the error text blamed a missing
> privilege, sending the operator after a DBA for a problem that was a race. Fixed in v3.0.1.
> `ConcurrentBootstrapTests` races eight of each against a real Postgres and fails without the
> retry. **A hazard you have written down but not fixed is still shipped** — and D7 exists because
> that class of thing is only ever found by running the artefact.

**Rule 5 survived again.** Phase 32 added **zero** new dependencies: the lease is `Npgsql`, already
recorded for the `postgres` vector provider, and the standby refusal is `System.Text.Json`.


### Phase 131 (one identity across the cluster, automatic failback) — also load-bearing

**D1 — In a cluster the node CA and its record live in the cluster's Postgres, not in a hub's files.** Phase 32 D1 says a
promoted standby needs no migration, and until 3.91 that was false for phases 127 and 130: the CA key, the certificates
issued, pending tokens and every node's organisation sat in `Identity:DataDirectory` on the hub that issued them. With
`Identity:Require` a failover locked every certified node out of the coordinator meant to take over. Now
[INodeIdentityStore](../Auth/NodeIdentityStore.cs) picks `PostgresNodeIdentityStore` (table `node_identity`, schema
`Cluster:Schema`) whenever `Cluster:Enabled`, else `FileNodeIdentityStore` with the 3.87 layout unchanged. One shared
truth, not two copies kept in sync: rule 4 again. Upgrading keeps the nodes: when the cluster has no CA yet, the first
hub to boot moves its own CA and record in, in one transaction (both or neither; a record beside another hub's CA would
verify nothing). Another hub's files stay on its disk and are not merged; its nodes re-enroll.

**D2 — Writes are optimistic, by a version column.** Every write is `UPDATE … WHERE version = @read`; a write that lost
reloads and re-applies (bounded retries) instead of overwriting what another hub just wrote. Two hubs booting on an
empty record race to create the CA the same way: the loser discards its key and uses the winner's.
`SharedIdentityTests` boots six at once (one CA) and writes ten tokens from two hubs at once (all ten kept).

**D3 — A standby serves the record's reads and refuses its writes.** `/node/identity` joins the refusal set (D6), and
non-GET `/api/admin/identity` and `/api/admin/site/nodes` answer `503` there. A shared-store authority reloads while it is
not active and again whenever the fence changes, so a hub that becomes active never trusts a copy cached before another
hub revoked something.

**D4 — Failback is opt-in and moves leadership once, not back and forth.** `Cluster:PreferredInstance` names the hub that
should lead when healthy. Every member heartbeats a row in `{Table}_members` (database clock, like the lease). Another
member does not contend while the preferred is alive (seen within `LeaseTtl`); an active one that is not preferred
releases the lease and steps down only after the preferred has been alive `FailbackAfterSeconds` without a break, and a
break restarts that clock. The validator refuses a failback shorter than the lease: back for less than a lease's life is
not yet healthy. Unset, nothing changes.

**D5 — A sealed node's relay follows the coordinator it is connected to.** `SealedEgress.RelayBase` used the first of
`Coordinator:Endpoints`, so after a failover downloads went to the hub that had just failed. The connection now tells it
which hub it reached, and only one of the node's own coordinators can become the relay.

**D6 — D7's retry also covers a deadlock.** Bootstrap that `ALTER`s a table after creating it can deadlock when several
sessions boot at once (`40P01`). The victim was rolled back whole, so `ConcurrentDdl` re-runs it like a duplicate.
`ConcurrentBootstrapTests` hit this with eight usage-ledger bootstraps.

### Phase 132 (active-active, first step: every member serves, and a request finds its node on any of them)

**D1 — `Cluster:Mode=active-active` keeps the lease machinery and drops the lease.** Each member writes its own row in
`{Table}_members` every renew interval (`AdvertiseAsync`: database clock, `AdvertiseUrl`, what its nodes serve) and that
write is its proof. D3's fence is unchanged and measured the same way, from the last proof: a member that cannot write
its heartbeat within the TTL stops serving and drops its nodes. Nothing contends for the lease, so a member never waits
for another; `Fence` stays 0. `standby` stays the default and is byte-identical to 3.91.

**D2 — A node connects to one member, as before.** No member refuses the handshake, so a node stays on the first of its
list that answers; spreading nodes is the operator's (a different `Coordinator:Url` or endpoint order per node). The
node needs no change.

**D3 — (load-bearing) A request goes to another member only when no node of this one can serve it.**
[ClusterForwardingMiddleware](ClusterForwardingMiddleware.cs) runs after the role check and the organisation scope and
asks the router's own question (`FindNodesWithModel`, scoped). Only then, and only if a live member advertises the model
to that organisation, is the request passed on: once (`X-InferHub-Forwarded-By` is never forwarded again), with every
header (the client's key: the serving member authenticates, limits, meters, audits and scopes it as if called
directly), the answer streamed back as it comes (`X-InferHub-Forwarded-To`). A member that does not answer leaves the
request to this one, which gives the answer it would have given anyway. Order: this member's nodes, another member's
nodes, then cloud providers. Advertised models are the serving question's (69 D2, 82, 113: no unhealthy, throttled,
paused or cordoned holder); the listings show them after this member's own.

**D4 — A job id is found wherever it was issued.** `GET`/`DELETE /api/images/jobs/{id}…` for an id this member does not
hold goes to each other member in turn until one does not answer 404 (`missing` in the counter). Job lists stay per
member.

**D5 — Every member writes the identity record.** 131 D2's versioned writes make that safe; a copy is trusted for two
seconds (no leadership change marks the moment to re-read), and **every change starts from a fresh read**: found by
`SharedIdentityTests` — a revocation on one member decided from a copy older than another member's enrollment found no
certificate and wrote nothing, which no version check can catch. A revocation drops the node on the member that issued
it (127 D5); [ClusterRevocationSweep](ClusterRevocationSweep.cs) drops it on the member it is connected to, within a
renew interval.

**D6 — What stays per member, said plainly.** Client limits and queues (`AdmissionControl`, `RequestQueue`): a client
behind a balancer can reach each member's limits. Job lists, the relay's cache and supply, priority. Models a node
serves as a tool (voices, image models) are capabilities, not advertised models, so they are not passed on. Corpus
failover would promote a standby whose owner is on another member, so it is refused at startup with active-active.

### Phase 160 (a text job is found on any member, and outlives the member that ran it)

`ClusterForwardingMiddleware` (text job submits and ids), `ClusterRoleMiddleware` (`/api/jobs`), `Services/PostgresTextJobArchive.cs`,
and the miss path in `src/InferHub.Shared/Jobs/TextJobBook.cs`. User-picked from what 150 and 157 named as not done: "in a cluster a
job lives on the hub that accepted it". The job itself is 150/157/159's, in `src/InferHub.Coordinator/Services/CLAUDE.md`.

**D1, load-bearing — a text job is passed on and found exactly as an image job is (132 D3–D4).** A submit to `/api/jobs` or
`/v1/jobs` names its model at `request.model`, so the middleware reads it there; a job for a model no node of this member holds and
a live member advertises goes there, once, as the client, and the `202` with its `Location` comes back. `GET`/`DELETE` of a
`/api/jobs/{id}…` or `/v1/jobs/{id}…` this member does not hold (`TextJobRegistry.Holds`, memory only) goes to each member in turn
until one does not answer 404. The job then lives — runs, is cancelled, is kept — on the member that accepted it. **Found in 160**:
before it, a job for a model only another member's nodes held waited out its 503s for `Jobs:QueueSeconds` and failed, while the
cluster could answer it. **Considered and rejected: choosing the member through the shared store** — that is a scheduler, and D3
of 132 sends a request elsewhere only when this member's nodes cannot serve it.

**D2 — `Jobs:Persistence=postgres` is rule 4's twelfth exception in the cluster's own database, and only there.** Table
`text_jobs` in `Cluster:Schema` over `Cluster:ConnectionString` — the database the members already share for the lease and the
identity record (131 D1), not a connection string of its own. The row is 157's record and answer plus the member that last wrote it
(`owner`); there is no column a request could occupy (`ThereIsNoColumnARequestCouldOccupy`), so 157 D3 holds: an interrupted job is
failed, never sent again. A member loads only its own rows at start (157 D2's window and cap on them); the sweep also expires the
shared table once a minute — finished past the window, and unfinished rows older than `QueueSeconds + DeadlineSeconds` past it,
which no job lives to be — because a member that stopped never sweeps its own again. The validator refuses `postgres` without
`Cluster:Enabled`, and a solo node always (`JobsOptions.Problems(clusterPostgres)`). Like the file archive it never throws into a
job: an unreachable database costs the archive, and a cluster that cannot reach it has fenced itself within a lease (32 D3).

**D3 — a member asked for a job nobody holds reads the shared row: finished is served, unfinished on a member that is gone is
failed.** `TextJobBook.Find` on a miss asks a *shared* archive (never a local one). Somebody else's job is the 404 it always was
(25 D4); a finished one past the window is deleted, not served; a finished one is held here from then on. An unfinished one whose
member is alive (`OwnerAlive`: a live peer in active-active) is its member's to answer for — D1 already asked it, so reaching here means it did not answer: a `503` + `Retry-After`
(`job_elsewhere`) naming the member, never the 404 that tells a caller to give the job up. **Found live**: a member killed mid-job
stays alive in the peer list for a lease (15 s), and the first build answered 404 for exactly that window. One whose member
is not (in standby mode nobody else serves; a member that stopped heartbeating has fenced itself, 132 D1) becomes `failed` /
`hub_restarted`, 503, naming that member — written by `UPDATE … WHERE status IN (queued, running)`, so six members failing one job
have one winner and a member that finished it a moment earlier is believed (`TheConditionalFailHasOneWinnerAndNeverBeatsAFinish`).
**Considered and rejected: a sweep that fails every dead member's jobs** — it needs a definition of "dead" the next member to
boot can disagree with; asked when somebody asks, the answer is about the job they are holding.

**D4 — a standby refuses `/api/jobs` as it refused `/v1/jobs`.** 32 D6's list carried `/v1` and so half the pair: a standby
accepted a job on `/api/jobs` and waited out its 503s on a coordinator with no nodes. `/api/admin/jobs` stays served (32 D6).

**Not done, named:** `GET /api/jobs` lists this member's jobs only (132 D6 — a merged list that drops a member that did not answer
would lie quietly); an `Idempotency-Key` retry that reaches another member is a second job; image jobs stay per member (56 D5);
a running job whose member stops is not resumed elsewhere (157 D3).

Tests: `ClusterForwardingTests` (a submit on both prefixes passed on by `request.model`, ids found on four routes), `ClusterRoleTests`,
`TextJobClusterTests` (Shared — the miss path over a stand-in archive, the sweep's expiry, the validator), `PostgresTextJobArchiveTests`
(gated on `INFERHUB_TEST_POSTGRES` — two members over one database, the race, the expiry, the columns; an unreachable database ungated).

> **Phase 162 (batches in the cluster's Postgres)** — `Batches:Persistence=postgres`, tables `batches`, `batch_answers`, `batch_files`, a
> dead member's batch ended by the member asked for it, with 160 D3's conditional fail as the claim: `src/InferHub.Coordinator/Services/CLAUDE.md` 162 D3–D4.
