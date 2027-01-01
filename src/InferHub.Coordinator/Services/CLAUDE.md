# InferHub.Coordinator/Services — agent context

**Scope: `src/InferHub.Coordinator/Services/`.** Where a request goes, how long it may wait for a
place, and how long it may run there: the router's tiers, the request queue's two waits, the
dispatch deadlines. **Split out of `src/InferHub.Coordinator/CLAUDE.md` in phase 110**, which was at
its 1100-line budget — 62 D6, 67 D6, 69 D8 and 81 a fifth time, with phases 86 and 89 moved
**unedited**.

> **Read the root `CLAUDE.md` first**, then `src/InferHub.Coordinator/CLAUDE.md` — its phase 25 D5
> (the bounded queue and `FleetSaturation`) and phase 26 D4/D5 (measured routing) are the ground
> everything here stands on, and they stay there.

## Related context

- The relay a sealed node fetches through (`NodeRelayEndpoints.cs`, `Relay:`) and its cache (`RelayCache.cs`, `Relay:Cache:`) and its supply (`RelaySupply*.cs`, `SupplyJobs.cs`, `Relay:Supply:`): `src/InferHub.Node/Control/CLAUDE.md`, phase 122 D3, phase 123 and phase 124
- Everything else on this host: `src/InferHub.Coordinator/CLAUDE.md`
- What a node declares about its slots (108 D1–D3) and how an engine is asked (109): `src/InferHub.Node/CLAUDE.md`, `src/InferHub.Node/Backends/CLAUDE.md`

## Decisions recorded here

### Phase 86 (the router prefers a node whose card needs no switch) — the node's half is in `src/InferHub.Node/Resources/CLAUDE.md`, phase 85's block

`Heartbeat.OnDemand` (`OnDemandState`: holder, `warmFor` capability kinds, switching, waiting) is
stored on `NodeRegistryEntry` and handed to the router **on `RoutableNode`** — `FindNodesWithModel`
keeps its signature (70 D7's cost: no fifth boolean).

**D3, load-bearing — three tiers ahead of the strategy, and a preference, never a filter.**
`Router.WarmestTier` splits the candidates into *warm* (no state, or `warmFor` has the capability
and not switching), *free* (a state with a null holder), *cold* (another tenant holds the card, or it
is mid-switch), and the existing least-busy/throughput pick plus affinity run over the best
non-empty tier. **No state on any candidate is one tier, which is the identity** — that is the
byte-identity argument and `NoOnDemandStateMeansOneTierAndTodaysPick` is named after it. A request
with no capability is not tiered ("warm for what"). A cold node that is the only holder is still
returned and waits in its own arbiter exactly as in v3.50. Affinity only holds inside the chosen tier:
a conversation's KV cache is worth less than a weight reload. *Rejected:* a weighted load + switch
penalty score — it needs a switch-cost number nobody has measured (48 D1's "usually right" trap).

**D2 — the hub never learns what a tenant is.** The node resolves `tool:diffusion` → `image`/`video`
and sends the kinds; the holder string is only displayed. **The hub never commands the card**
(no prefetch, no evict) — `Node:OnDemand` is the operator's, like 82's cap.

**D5 — visibility.** `/api/status` `onDemand` verbatim (null for a node that does not run on demand);
console pill `gpu <holder>` / `gpu free` / `gpu switching`, neutral not a warning;
`inferhub_node_gpu_holder{node,holder}` = 1, absent for no-state nodes, `holder` bounded by the node's
manifests plus the reserved `none`/`switching`. `Touch` raises `Changed` on holder/switching
transitions only, not on the waiter count.

Tests: `OnDemandRoutingTests` (Coordinator), `PrometheusMetricsTests.OnlyAnOnDemandNodeEmitsAGpuHolderSeries`,
`OnDemandRoutingMeshTests` (Mesh — real SignalR; the pre-3.51 five-field heartbeat routes as before).

### Phase 89 (`Dispatcher:Deadlines` — one dispatch deadline per capability)

**D1, load-bearing — keyed by the capability the job was routed on, empty by default.**
`DispatcherOptions.DeadlineFor` looks the capability up case-insensitively and falls back to
`TimeoutSeconds` (still clamped to 1, never refused); nothing ships in `Deadlines`, so a deployment
that sets nothing times every job exactly as v3.53 did (`TheShippedAppsettingsDeclaresNoDeadline`
reads the real file). *Rejected:* shipping `video: 3600` as a default — right number, but it changes
the behaviour of every hub that upgrades without reading the notes; the appsettings comment gives the
figures instead. *Rejected:* reading the node manifest's `requestTimeoutSeconds` — the hub would be
trusting a node for how long the hub waits, and a mixed fleet would give one capability two deadlines.

**D2 — inference jobs use the router's own reading, `CapabilityKinds.ForJobKind`.** `generate` is
`chat`; the hub's internal kinds (`vector-query`, corpus jobs) have no capability and always take
`TimeoutSeconds`, so a `vector-query` key is not a hidden knob.

**D3 — the expiry names its clock.** `DispatchDeadline.Expired()` says the capability, the seconds
and the key (`Dispatcher:Deadlines:video` or `Dispatcher:TimeoutSeconds`); one warning log line with
the same three. It reaches the caller wherever the old text did (a failed image/video job's
`error.message`, a native stream's error chunk). The blocking chat 504 keeps its fixed text.

**D4 — any capability name is a valid key; a value below 1 fails startup.** Custom tools declare
their own capabilities (40 D1), so the hub does not decide which names exist.

**D5 — `/api/tools/*` and `/v1/audio/*` answer a timeout with a 504.** Before 89 no handler on those
routes caught the `TimeoutException`, so the caller got a bodyless 500. `DispatchDeadlineFilter` does
it once per route family, in that family's error shape (`deadline_exceeded` on OpenAI's), and only
before the response has started.

**D6 — a blocking job the hub gave up on is a failed request on `Metrics`.** Timed out, cancelled or
failed to send: the `finally` now calls `RecordRequestFail`. Before 89 only the registry was told, and
the in-flight gauge climbed by one for every such job; the stream paths always counted it.

**The node's own clocks are separate** (`Ollama:RequestTimeout`, `Upstream:TimeoutSeconds`, a
manifest's `requestTimeoutSeconds`). A hub deadline longer than the node's gains nothing.

Tests: `DispatchDeadlineTests` (Coordinator — lookup, binding, validator, a real `Dispatcher` whose
clock runs out), `ToolMeshTests`/`AudioEndpointTests`/`VideoJobTests` (Mesh — the 504s and a video
job failing on its own deadline; echo worker `--audio-delay-ms`).

### Phase 110 (a request waits at the hub for a free slot) — load-bearing

**D1 — `Queue:SlotWaitSeconds` holds a request while every holder of its model is full, and "full"
is one predicate.** `FleetSaturation.HasNoFreeSlot(registry, model, capability)`: somebody holds the
model, and every holder declared a slot count for it (109's per-model number, else 108's node
number) and runs that many of the hub's jobs for it. `FleetSaturation.HasFreeSlot` is what
`Router.FreeSlotTier` now reads too, so the router and the wait cannot disagree about "free". A node
that declared nothing is always free and nobody waits on its account. The wait runs **after** 25 D5's
cap queue, so `MaxConcurrency` stays that queue's business, and after the provider decision, so a
full slot never bursts (`IsSaturated` still reads caps only — a full slot means "this engine will
queue it", not "the fleet cannot answer"). Why it exists: two one-slot nodes and a third chat — the
router's tier was the identity, so the chat was committed to one engine's queue on arrival and
waited there while the other node went idle. **Considered and rejected: on by default** — a fleet of
two would start holding requests at the hub with no config changed. Default `0` is v3.73 exactly; the
status block's `slotWait` and the `inferhub_queue_slot_*` series are absent until it is set.

**D2 — A slot wait never refuses.** The engine queues; before this phase the request went straight
there and was answered. So the bound running out, `Queue:MaxDepth` being reached, and the caller's
own deadline all end with the request routed as v3.73 would have routed it — `sentAnyway` counts the
first two. **Considered and rejected: `MaxWaitSeconds` and its 503**, right for a declared cap (the
node *refuses* past it) and wrong for a slot (the engine *queues* past it). A caller who leaves is
an `OperationCanceledException`, as everywhere else.

**D3, load-bearing — one waiter per model at the head, and the next goes only once the previous is
counted.** A freed slot is seen by every poller at once; three pollers and one slot send three
requests to one engine, which is the thing the wait exists to stop. So each model (by
`NodeRegistry.ModelKey`) has a `SemaphoreSlim` turnstile; only its holder polls (every 50 ms), and it
keeps the turnstile, as a `SlotTicket`, until `InferenceCore` has **called** `DispatchWithFailoverAsync`.
That call returns its task only after `Dispatcher` has run `IncrementInFlight(connection, model)`,
which happens before its first await on both the blocking and the streaming path — so the moment the
ticket is disposed, the next head sees the slot taken. **If a future change puts an await in front of
that increment, this decision silently degrades to a stampede**; `OneFreedSlotLetsOneWaiterGoNotThree`
is the guard, and it is red with the turnstile removed. **Considered and rejected: per-node
reservations in the queue** — a second in-flight count the router would also have to read, to close
a gap the synchronous increment already closes.

**What it does not reach:** the warm tier (86 D3) still comes first, so a full warm node beats a free
cold one exactly as in v3.72; affinity still holds inside the free tier; tools and solo mode never
pass through here.

Tests: `SlotWaitTests` (Coordinator — three chats over two one-slot nodes through `InferenceCore`
with the real `Router`; the turnstile; the bound sending anyway; off by default; depth; cancel; 109's
number), `QueueTests`, `ModelSlotRoutingTests`.

### Phase 120 (the hub asks one node for its catalogue, estimate and install)

`NodeManagementControl` + `Endpoints/ManagementEndpoints.cs` (`/api/admin/nodes/{id}/fit/catalog|fit|fit/install`). A tool job
to that node alone (capability `manage`); the node's JSON is passed through, its refusal codes (`ManagementJob.StatusOf`)
become the status. Install = the node's agreed `ModelCommand` sent via `ModelCommandCoordinator.SendAsync(..., context)`.
A node without `Management` on its registration (before 3.81) is a 409 without a dispatch. Decisions: `src/InferHub.Node/Backends/CLAUDE.md` Phase 120.

### Phase 125 (the audit trail: who asked, which model, which node answered, when — never what was said)

`AuditTrail.cs` (`Audit:` options + validator, `AuditRecord`, `AuditScope`, the writer and the reader) and
`AuditMiddleware.cs` (the middleware, `GET /api/admin/audit`). The ask came from the "closed system" list of
*What I Build* (item 6): *who asked, which model, which node answered and when, without the content.*

**D1 — What a line holds, and what is kept.** `at`, `event`, `who` (the client id a key resolved to; `admin:` and
the first 8 hex of the admin key's SHA-256, set by `AdminApiKeyMiddleware`; `loopback`; `node` for the relay; `-`
for a key that resolved to nobody), `remote`, `id` (the trace id), `method`, **`path` — never the query string**,
`status`, `ms`, `model`, `capability`, `nodes`, `servedBy`. Never a body, a header value or a hash of any of them
(rule 7; the tests grep the files for a prompt, a query value and both keys). Audited surfaces: `/api`, `/v1`,
`/node/relay`, `/chatgpt-pairing`. **Reads are not actions:** `GET /api/status` and every admin `GET` are
skipped (the console polls them; they would bury the lines that matter) — except a refused one (401/403 is kept
on every method: a wrong key is the line an auditor wants first) and a read of the trail itself (who looked at who
did what is part of who did what). The middleware is **first** in the pipeline for the same reason: a request the
guards turn away never reaches anything after them. **Considered and rejected: the remote address as an option**
— a trail that cannot say where a stolen key was used from is not a security record.

**D2, load-bearing — the scope rides an `AsyncLocal`, written where the fact is known.** The middleware begins an
`AuditScope`; `InferenceCore.DispatchAsync` says the model and capability as asked (`AuditScope.Asked`, so a
request a provider answered or that was refused at admission still names its model); each of `Dispatcher`'s four
dispatch entries says the node (`AuditScope.Dispatched`), so **a failover appends** — `nodes` is every node a job of
the request was sent to, in order, and the last one answered it if `status` is 2xx. No endpoint passes anything
along: forty-odd endpoints reach the dispatcher, and one that forgot would be a silent gap. `Close()` is called
when the line is written; anything later (an image job's background dispatch that outlives its 202) is dropped,
not half-reported — **an async image or video job's node is therefore not on the submit's line** (named, not fixed).

**D3 — Off the request path, and a dropped line is counted.** One `BackgroundService` reads a bounded channel
(10 000) and appends to `audit-yyyy-MM-dd.jsonl` (UTC; flushed after each batch; a line that does not parse —
a torn tail after a crash — is skipped by the reader). `Write` never blocks and never throws: a full queue, or a
directory the writer cannot open, drops the line and counts it (`inferhub_audit_dropped_total`, a warning at most
once a minute). **`FullMode.Wait`, not `DropWrite`**: under `DropWrite` `TryWrite` answers true for a line it threw
away. **Considered and rejected: writing inline** — a slow disk would become every request's latency; **and
Postgres** — the files are the record an auditor can copy off the box without the hub running.

**D4 — Reading it.** `GET /api/admin/audit?from&to&who&node&model&event&status&limit` behind the admin key:
newest first, exact case-insensitive matches (`node` matches any node a failover tried), `limit` default 100, at
most 1000; reads day files newest-first and stops at the limit. With the trail off it answers 200 `enabled:false`
naming the key, so a console can ask without knowing.

**D5 — Rule 4's eighth exception.** Off by default (`Audit:Enabled`); when off the middleware passes straight
through without allocating a scope, nothing is created, `/api/status` has no `audit` key and `/metrics` no
`inferhub_audit_*`. Day files older than `RetentionDays` (default 90, 1–3660) are deleted at start and at each day
change — only files the trail named. Losing the directory loses history, never an answer. The image sets
`Audit__DataDirectory=/data/audit`. Each coordinator of a cluster (phase 32) writes its own trail.

**D6 — The fleet's door.** `NodeHub` writes `node.registered` (node id, name), `node.refused` (a wrong or missing
enrollment secret, `who` `-`) and `node.disconnected` (looked up before the registry forgets the connection), each
with the remote address and the connection id. The hub socket itself is not a request line: it lives for days.

Tests: `AuditTrailTests` (Coordinator — the real guards over a real socket, the file, the window, the filters, the
privacy grep, the scrape), `AuditTrailMeshTests` (real SignalR: a node registers, runs a job through the real
`Dispatcher`, a stranger is refused, the node leaves).

### Phase 126 (priority classes: when capacity runs short, essential work keeps running and background work waits)

`PriorityGate.cs` (`Priority:` options + validator, `PriorityClasses`, the gate) and three hooks: `InferenceCore.DispatchAsync`
(the background hold, the class into the capacity wait, essential past the slot wait), `RequestQueue.WaitForCapacityAsync(model,
priority, …)`, and `ClientContext.From` (the class, once per request). Chat and generate on both dialects only: embeddings
(`IEmbeddingDispatcher`, since 167), tools and audio are not classed here; images and video are, in their own queue, since 186.

**D1 — Three classes, set by the operator per client.** `Auth:Clients[].Priority` = `essential` | `normal` (default) |
`background`; a misspelt one fails startup (`ApiKeyOptionsValidator`) because the mistake would otherwise run silently as
normal. Anonymous and flat `Auth:ApiKeys` are normal. Off by default (`Priority:Enabled`): `ClassOf` answers `normal` for
everyone, `ClientContext.Priority` is null, no hook runs, `/api/status` has no `priority`, `/metrics` no `inferhub_priority_*`,
the audit line no `priority`. **Considered and rejected: numeric priorities** — a number invites a scheduler, and three names
are what an operator can reason about at 03:00.

**D2 — A request may lower its class, never raise it.** `X-InferHub-Priority` (same shape as 65's provider steer: it only
narrows). A batch job on an essential key can say `background`; a background key saying `essential` is ignored, as is an
unknown value. The class is on the audit line (125) while priority is on.

**D3, load-bearing — "capacity running short" is free places, and background never takes the last `ReserveSlots`.**
`FreePlaces(model, capability)` sums, over the nodes `FindNodesWithModel` routes to *now* (so a failed, paused, cordoned or
throttled node has already left the sum), the lesser of `MaxConcurrency − LocalInFlight` and the model's slots left (108/109).
Background work is held while that sum is `≤ ReserveSlots` (default 1) or while a higher class waits for the model; it polls
every 100 ms and goes when there is room, or answers 503 after `BackgroundMaxWaitSeconds` (default 600 — it is paused, not
refused). So when nodes fail or fill, background is what pauses first, with no "failure" signal of its own to get wrong.
**A node that declares neither a cap nor slots makes the sum unbounded (null) and nothing is held** — the hub cannot reserve
what it cannot count; every Ollama node declares slots (108), so in practice this is a node with neither and an unknown engine.
**Considered and rejected: stopping running background jobs** to make room — a half-generated answer is lost work, and a
preempted stream is a failure the caller sees; named as not done.

**D4 — A wait does not go ahead of a higher class.** `RequestQueue.WaitForCapacityAsync` (25 D5, the declared-cap queue)
registers each waiter with the gate by (model key, rank); a waiter is admitted only when the fleet is not saturated **and**
no higher class waits for the same model. Counts only — no second queue, the poll that existed decides.

**D5 — Essential skips the hub's slot wait.** 110's wait exists to be polite to an engine's FIFO; holding essential work at
the hub behind it would invert the point, so with priority on an essential request goes to the engine at once (it lands ahead
of everything the hub is still holding). Normal and background wait as in 110. The 110 D3 turnstile is untouched.

Tests: `PriorityTests` (Coordinator — the real `Router` and `RequestQueue` through `InferenceCore`: off by default; the reserve
held and released; a node removed makes background wait while essential and normal run; the 503; an unbounded node; the
header table; essential first in the capacity wait — red with D4's condition removed; essential past the slot wait; the
validators; the scrape).

### Phase 150 (a long answer is a job: submitted, followed by id by the caller, the node and the hub, read when done)

`TextJobs.cs` (`Jobs:` options + validator, `JobWatch`, `TextJob`, `TextJobRegistry`, the sweeper), `Endpoints/JobEndpoints.cs`
(`/api/jobs`, `/api/admin/jobs`), `Dispatcher.ReportProgress` + `NodeHub.ReportJobProgress`; on the node `CoordinatorConnection.FollowAsync`
and `Control/NodeJobBoard.cs` (`/api/control/jobs`); contracts `InferenceJob.Watch`, `InferenceJobProgress`. User-requested: a
long-running job the node and the coordinator both follow and update, for split models too, that the caller can follow.

**D1, load-bearing — a job is the streamed request `InferenceCore` already runs, held by the hub instead of by a connection.**
`TextJobRegistry.RunAsync` calls `InferenceCore.DispatchAsync` with `stream: true` and reads the pieces itself, so admission, the
client's lease, routing, the queues, priority, pre-stream failover, organisations, providers and metering are the blocking
route's, once (21 D3). A group of 133–142 is a model like any other to that path, which is why a job on a split model needed
nothing of its own. **Considered and rejected: a second queue with its own pump, as image jobs have (47 D5)** — a card renders
one picture at a time and needed one; chat already has 25 D5's queue and 110's slot wait, and a second would disagree with them.

**D2 — the status reaches the dispatcher on an `AsyncLocal`, and the node is asked by a field on the job.** `JobWatch` rides the
flow as `AuditScope` does (125 D2): `Dispatcher.DispatchStreamAsync` keeps it on the pending stream (so a failover's second
dispatch carries it too), tells it the node, and takes the job's deadline from it. `InferenceJob.Watch` is the id the caller
holds — a dispatch's own id changes on failover — and a node reports only on a job that has it: `ReportJobProgress` at once
(`preparing`), when its engine's first piece arrives (`generating`), and every 2 s, with a count and never the text. A node
before 3.103 ignores the field and the status simply has no `node.reportedAt`; a hub before 3.103 never sets it (40 D1).
`ReportProgress` takes a report only from the connection the job was sent to. **Rejected: every node reporting on every stream**
— an old hub has no such method, and nobody reads it.

**D3 — what a status holds is names, counts and times; the request and the answer are held apart, in memory only.** Rule 7:
`Describe` has no field either could occupy and nothing logs them. Rule 4: nothing is written; a restart loses every job, a
finished one goes after `Jobs:RetentionSeconds` (600) or on `DELETE`, a failed or cancelled one keeps no part of an answer, and
the hub holds `Jobs:MaxJobs` (256) at most — the oldest finished goes first, and with none finished a submit is a 503.
`GET …/result` while the job runs is a 202 with the text so far (`done: false`), so a caller that reconnects reads it.
A job is its submitter's: another client's id is the 404 of an id that never existed (25 D4); `/api/admin/jobs` lists all, with
the client id and no content. **Rejected: `Persistence=file` as image jobs have (56)** — a text answer on disk is a prompt's
other half, and the retention question 56 answered for pictures has not been asked for text.

**D4 — a job waits out a 503.** Full fleet, a group reassembling (137 D2), every holder paused by its owner (116): the blocking
route answers these with `Retry-After`; a job goes back to `queued`/`waiting` with the sentence as `detail` and tries again
(1–10 s) until `Jobs:QueueSeconds` (600) from its submission, then fails with that 503. Anything else (404, 402, 429, 403) fails
at once. **A job that has produced a piece is never sent again** (47 D7): a node lost mid-answer is `failed`/`node_lost`.

**D5 — its own deadline.** `Jobs:DeadlineSeconds` (3600) replaces `Dispatcher:TimeoutSeconds` for a job's dispatch and the expiry
names that key (89 D3) — a caller submits a job because the answer takes long, and a 70B across three machines passes 300 s.

**D6 — for a split model the status shows the group.** `group` is `ShardPeerPublisher.GroupStatus()` for the job's model, read
when the status is asked: ready or why not, and per member its layers and `sentMiB` of `expectMiB` (142 D2); the head adds the
same as the `detail` of its `preparing` reports. Nothing new is measured.

**Not done, named:** solo mode has no `/api/jobs` (404; **served since 159**); `/v1` has no job dialect (**since 157**); retrieval headers on a submit are a 400, not
applied; in a cluster (132) a job lives on the hub that accepted it (**since 160 any member finds it and passes a submit on**, `src/InferHub.Coordinator/Cluster/CLAUDE.md`); no `/metrics` series and no `/api/status` block (the
console's Jobs panel reads `/api/admin/jobs`).

Tests: `TextJobTests` (Coordinator — the real `InferenceCore` and queue: the 503 wait, pieces to answer, the node's error piece,
node lost, whose report counts, the cap, retention, the privacy of `Describe`), `TextJobMeshTests` (Mesh — HTTP to a real node:
`preparing` exists only because the node said so, the events stream, a cancel reaching the backend, a node leaving).

### Phase 152 (the fleet page: nodes grouped, the last hour of traffic, and what needs a hand)

`NodeGroups.cs` (`Fleet:Groups`, `NodeGroup`, `NodeGroupRegistry`), `TrafficHistory.cs` (`Fleet:Traffic`, the sampler),
`Endpoints/FleetEndpoints.cs` (`/api/admin/fleet`, `/api/admin/traffic`, `/api/admin/groups[/{name}[/cordon|/uncordon]]`) and
`wwwroot/fleet.html` + `fleet.js`. User-requested: work on the coordinator's UI for managing the nodes, grouping them, following
the traffic and monitoring.

**D1, load-bearing — a group changes no routing.** It is a name over node ids and/or an exact match on every label pair given
(a node is a member when either holds — the profile selector's no-pattern rule, 43 D2, and an empty group matches nothing). The
page sums traffic by it and a group cordon acts on it; the router, the queues and admission never read it. **Considered and
rejected: groups as placement** ("serve this model only from rack-a") — that is a policy with refusals, failover and a 503
wording of its own, and the label-and-profile machinery (43) already narrows what a node does; a second, looser mechanism over
the same nodes would disagree with it. **Rejected: profiles as groups** — two profiles matching one node is a conflict that
applies neither (43 D4), and a node in two groups is the normal case.

**D2 — rule 4's tenth exception, when `Fleet:Groups:Persistence=file`.** One `groups.json`, written whole to a `.tmp` and moved
over; a file that does not parse stops the hub rather than starting empty and overwriting it on the next save. `none` (default)
holds them as long as the hub. Membership is never stored: it is computed on each read from what the nodes report, so a node
back under a new connection, or with new labels, is in the right groups with nothing to heal. Losing the file costs regrouping,
never a wrong answer. The image sets `Fleet__Groups__DataDirectory=/data/groups`. No `postgres`: in a cluster (32/132) each hub
keeps its own book — named, not solved.

**D3 — the traffic history is the hub's own counters, sampled; it measures nothing new.** `TrafficHistory` reads
`Metrics`' per-node completed/failed (the numbers `/metrics` exposes, 28 D2) and the registry's in-flight every
`Fleet:Traffic:SampleSeconds` (10) and keeps `Minutes` (60) of differences in memory. **The first sample is a baseline only** —
a difference against nothing would put every request since boot into the first ten seconds. A node that left with nothing
done leaves no point (28 D5), but the history remembers its labels so its past still sums into its group. `/api/admin/traffic`
buckets to about sixty points; in-flight is a gauge, so a bucket shows its busiest sample, not a sum; **a bucket no sample fell
in is `covered: false` and the page draws a gap**, never a quiet zero. **Rejected: reading Prometheus** — the page must work on a
hub with nothing beside it; **rejected: per-request timings** — no field on the dispatch path carries a duration today, and
adding one is a dispatcher change for a chart (named as not done).

**D4 — "needs attention" is a sentence per node, and two levels.** `warn` (no heartbeat for 20 s, backend unreachable/wedged,
throttled, ≥ 20% of ≥ 5 requests failed in the window, conflicting profiles, sealed with egress open) is what the tile counts,
together with a defined group's members named by id that are not connected (`absent`); `info` (cordoned, paused by its owner, at
its cap, no model, an update available) is shown and not counted — a strip that cries about every cordon is a strip people learn
to ignore (45 D1). A group's capacity is a number only when every member declared one (126 D3's reasoning).

**D5 — a group cordon is the per-node cordon, once per connected member.** Each node gets its own `IAuditLog` entry, by
`"<actor> (group <name>)"`, so its row in the console says why; members not connected are listed as `absent` and untouched.
Bulk update and bulk model actions are not offered: those can fail per node, and a page that half-applied them would need the
per-node results the console's panels already show.

**Not done, named:** no `/metrics` series for groups (a label set an admin edits is a cardinality nobody bounded); no latency or
tokens per node in the history; the history is lost on restart; the console's SSE stream does not carry the page (it polls every
5 s, only while open).

Tests: `FleetTests` (Coordinator — membership, the file surviving a restart, the validator, the baseline sample, the window, the
report by label with attention, absent members, buckets and coverage, the HTTP cordon with its audit line, and that every field
`fleet.js` reads is on the payload).

### Phase 155 (a burst waits its turn: looking for a free slot and counting it are one step)

`RequestQueue.WaitForFreeSlotAsync` and `FleetSaturation.AnyHolderCountsSlots`. Found in 147 (`src/InferHub.Node/Backends/Shards/CLAUDE.md`,
*Found, not changed*): with `Slots=2` and four chats at once the hub held none, because each looked for a free slot before any was counted.

**D1, load-bearing — an arrival takes 110 D3's turnstile too, wherever somebody holding the model counts slots.** Before 155 a request
that *saw* a free slot left with `SlotTicket.None`; only one that saw none queued at the turnstile. So 110 D3 made the waiters leave one at a
time and nothing made the arrivals do so: four requests that read the counts together all found the slot free and all went. Now every
request for such a model takes the turnstile, looks, and keeps it as its ticket until `InferenceCore` has called the dispatch (the
synchronous increment of 110 D3), so the next arrival sees the slot counted. `InferenceCore` routes again under the ticket, as it already did
for a waiter. A model whose every holder declared nothing never waits (110 D1) and never passes the turnstile either; `SlotWaitSeconds` 0
returns before any of this. **Cost, stated:** requests for a slot-counting model start their dispatches one at a time — the synchronous part
only, microseconds. **Considered and rejected: a lock around the check alone** — the count happens in `Dispatcher`, after routing, so the
lock must last until the dispatch is called, which is what the ticket already is; **and per-node reservations**, 110 D3's reason.

**D2 — `waited` still means "found no free slot".** A request standing behind another's dispatch for microseconds did not wait; one standing
behind the line's head while the fleet is full did. A request behind the head looks every 50 ms while it stands there (it never sends — only
the head does) and counts itself once, so a burst's `waited` is the number of requests the hub held.

Measured (a hub and a node from source, `Node:ModelSlots=2`, an OpenAI-shaped stub upstream answering in 3 s and counting what it runs):
four chats at once — HEAD ran **4** in the engine, `waited 0`; 155 ran **2**, `waited 2`, `admitted 2`, `sentAnyway 0`. Eight — **2** at a time,
`waited 6`. Not measured: a real engine (the stub only counts), several nodes, a cluster.

Tests: `SlotWaitTests.FourChatsAtOnceOverTwoSlotsSendTwoAndHoldTwo` (a registry whose first four reads wait for each other — red on 3.115:
four sent), `WhereNobodyCountsSlotsNoRequestEvenPassesTheTurnstile`, `ANodeThatDeclaredNothingIsAlwaysFreeSoNobodyWaits`.

### Phase 157 (a text job outlives its hub, and speaks OpenAI's shape)

`TextJobArchive.cs` (`ITextJobArchive`, `NoTextJobArchive`, `FileTextJobArchive`, `ArchivedTextJob`), `Jobs:Persistence` +
`Jobs:DataDirectory` in `TextJobs.cs`, `TextJob.Restore`/`ToArchive`/`Dialect`, and `JobEndpoints` mapped twice (`/api/jobs`,
`/v1/jobs`). User-requested: jobs that survive a coordinator restart — the question 150 D3 said had not been asked.

**D1 — rule 4's twelfth exception, `Jobs:Persistence=file`, off by default.** `none` writes, opens and lists nothing (the
archive is `NoTextJobArchive` and the registry's checks are on `Enabled`), so 3.117's behaviour is the default exactly. Under
`file`, `{id}.json` is the record and `{id}.answer.json` a succeeded job's answer (the Ollama-shaped result, rendered into a
dialect only when read), a file per job for 56 D4's reason — `DELETE`, the sweep and the cap are each a `File.Delete`. Written on
arrival, on each dispatch, and at the end; never per piece (a disk write per token is a dispatcher's latency). An unknown value
fails startup. The image sets `Jobs__DataDirectory=/data/jobs`. **This reverses 150 D3's rejection, and on 56's terms**: the
answer is content, so turning it on answers a retention question — kept `RetentionSeconds` and not one second longer.

**D2 — the window and the cap are applied on load, before any route answers.** The registry reads the archive in its
constructor (56 D2): a job past the window is deleted before it can be served, the newest `MaxJobs` are kept, a `.tmp` left by
a crash and an answer with no record are deleted. A record that says `succeeded` with no answer beside it comes back
`failed`/`answer_lost` (410), not as an empty answer. The answer is written before its record, so the disk never says
"succeeded" ahead of the answer.

**D3, load-bearing — the request is never written, so an interrupted job is never sent again.** `ArchivedTextJob` has no field
a message, a prompt or a system text could occupy (25 D3: a field is an invitation). A job the restart caught `queued` or
`running` comes back `failed`, code `hub_restarted`, 503 + `Retry-After: 1`, with a sentence telling the caller to submit it
again — and is written back as that, so the next start reads a failed job. **Considered and rejected: keeping the request until
the first piece, to resume a queued job** — it would be the first prompt on this hub's disk, and 47 D7 already says a job is
sent once; what a caller loses is a resubmit, and it is told so.

**D4 — a job speaks the dialect it was submitted in.** `"dialect": "openai"` on `/api/jobs`, or any route under `/v1/jobs`
(where it is the default; the bearer guard already covers `/v1`, 21 D2): `request` is the body `/v1/chat/completions` or
`/v1/completions` takes, `kind` is `chat.completions` or `completions` (or inferred from `messages`), translated once by
`RequestTranslator` (rule 6 — the node sees Ollama's). `/result` answers with `ResponseTranslator`'s object, id
`chatcmpl-<job id>`; while it runs, 202 with the text so far and `finish_reason: null`. Errors are OpenAI's envelope with
`DispatchError`'s vocabulary. The status (`GET …/{id}`, events) is the same JSON on both prefixes, with `dialect` on it.
**Rejected: OpenAI's Responses API with `background: true`** — a second request and answer model on this hub for one feature,
when the chat-completion object is the one every OpenAI SDK already reads.

**Not done, named:** solo mode still has no jobs (**it has since 159**, below); in a cluster (132) each hub keeps its own archive and a promoted standby
answers 404 for the old primary's jobs (56 D5's line); no `postgres` (**since 160 `Jobs:Persistence=postgres` keeps them in the cluster's
Postgres**, 160 D2–D3 in `src/InferHub.Coordinator/Cluster/CLAUDE.md`).

Tests: `TextJobArchiveTests` (Coordinator — a second registry over the same directory: the answer back, an interrupted job
failed and never dispatched, the window and the cap on load, delete and sweep unlink, the prompt on no file, a lost answer,
none creates nothing, the validator), `TextJobMeshTests` (Mesh — `/v1/jobs` over a real node in OpenAI's shape, a second hub
reading the first one's answer).

### Phase 159 (a solo node runs text jobs, with the hub's code)

`src/InferHub.Shared/Jobs/` (`TextJob.cs` — the model and `JobsOptions` with its `Problems()`; `TextJobArchive.cs`; `TextJobBook.cs`;
`TextJobWire.cs`), the hub's `TextJobRegistry` and `JobEndpoints` over them, and on the node `LocalApi/LocalTextJobRunner.cs` +
`LocalApi/LocalJobEndpoints.cs`. User-requested: the solo half 150 and 157 named as not done. 158's `Idempotency-Key` (v3.119, on the
hub only) moved into the shared code with it, so a solo node honours it too.

**D1, load-bearing — the job, its store and its wire moved into `InferHub.Shared`; what runs a job stayed per host.** `TextJobBook` holds
the caps, the archive, the window on load, the cancel and the idempotency check; `TextJobWire` holds the submit body, the status JSON,
both dialects' answers and the error shape. So "how long is an answer kept", "what does a restart do" and "what does a caller see" have
one answer on both hosts (46 D6, 47's `ImageJobStore` precedent). The hub still runs a job through `InferenceCore` with `JobWatch`; a
solo node runs it on its own `InferenceExecutor`. **Considered and rejected: a second registry in `LocalApi/`** — two copies of
157 D2's window and v3.119's lock order, diverging the first time one is fixed. Rule 2 holds: no ASP.NET in the move (status codes are
ints, logging is an `Action<string>`, the validators stay per host and report `JobsOptions.Problems()`); the routes and the events
loop are each host's (37 D6). `InferHub.Shared.csproj` is still empty.

**D2 — on a node the wait is the slot gate.** 150 D4's "a job waits out a 503" becomes: with `Node:MaxConcurrency` set, a job that
finds every slot taken stays `queued`/`waiting` ("all N of this node's slots are busy") and tries again, until `Jobs:QueueSeconds`,
then fails with that 503. With no cap there is no gate (37 D9) and a job goes straight to the engine. `Jobs:DeadlineSeconds` is the
job's own clock, as on the hub. The status names the node (`Node:Name`, its id) at `sent`; there are no node reports, the node is the
host.

**D3 — what a solo node does not offer.** No admin listing (37 D5): `GET /api/jobs` lists the box's jobs and says `persistence`. One owner
(38 D9): every job is `solo`'s. A retrieval header is the same 400 as on the hub. An `Idempotency-Key` request is the route and the
body — there is no steer, priority or conversation to make two submits differ. The restart sentence now says "the server" on both hosts;
the code stays `hub_restarted`, which clients already read.

Tests: `TextJobWireTests` (Shared), `TextJobTests` + `TextJobArchiveTests` (Coordinator, unchanged in behaviour), `SoloTextJobTests`
(Mesh — real Kestrel through the node's own composition root: follow and read, `/v1/jobs`, the gate waited out, a cancel reaching the
engine, the next process reading the answer and failing what was cut, idempotency, refusals).

### Phase 161 (a file of requests in, a file of answers out: OpenAI's Batch API on the fleet)

`Batches.cs` (`Batches:` options + validator, `BatchFile`, `Batch`, `BatchRegistry` — the store, the check, the runner — and the sweeper),
`OpenAi/BatchEndpoints.cs` (`/v1/files`, `/v1/batches`, `/api/admin/batches`), `DispatchDeadlineScope` (in `DispatcherOptions.cs`, read by
`Dispatcher.DispatchAsync`), `EmbeddingAttribution` (in `EmbeddingDispatcher.cs`), and the batch half of `ClusterForwardingMiddleware`.
User-picked from five candidates: batches in OpenAI's shape, so `client.batches.create(...)` in every SDK works against a hub.

**D1, load-bearing — a line is the blocking request `InferenceCore` already runs, sent by the hub on its submitter's behalf.** Chat and
completions lines go through `InferenceCore.DispatchAsync` (`stream: false`) with the create call's `ClientContext` and steer, so admission,
the client's limits, routing, the queues, the slot wait, organisations (entered again in the run, 130), providers and metering are the
route's own (21 D3); an embeddings line goes through `IEmbeddingDispatcher` as `/v1/embeddings` does — admitted since 167 (D1 there),
and is metered to the submitter through `EmbeddingAttribution`, because the funnel's `IHttpContextAccessor` has no request in a batch and
would have metered it as `anonymous`. A line runs on `Batches:LineDeadlineSeconds` (3600) through `DispatchDeadlineScope`, not on the 300 s a
caller at a socket gets (89 D3's naming: the expiry says that key). **Considered and rejected: a batch as N text jobs** — a client's
`Jobs:MaxActivePerClient` (16) would refuse a batch of seventeen, and each would keep a status nobody reads; **and a queue of its own**, 150 D1's reason.

**D2 — `Parallel` lines at once, at `background` priority, and "not now" is waited out.** A batch holds a `SemaphoreSlim(Parallel)` (4), so
one batch cannot take the fleet. While priority is on (126) its lines run at `Batches:Priority` (`background`, or `normal`; never `essential`,
the validator refuses it) or at the client's class if that is lower — a batch only lowers (126 D2). A line answered 503 (fleet full, a group
reassembling, nobody sharing) or 429 (the client's own rate or concurrency limit) waits `Retry-After` (1–30 s) and goes again until the window
(`WindowSeconds`, 86400 — OpenAI's `24h` is the only `completion_window` accepted); any other status is that line's answer, in the error file.
A line that produced an answer is never sent again (47 D7). When the window ends, the lines not answered are `batch_expired` and the batch is
`expired`; a cancel ends the ones in flight through their token (the node is told, 107) and starts no other, `batch_cancelled`.

**D3 — everything is in memory, bounded, and dropped on time: rule 4 holds, and rule 7 is the reason.** A batch's input is a file of prompts
and its output a file of answers. Nothing is written — a restart loses every file and batch, and the docs say so; 157 D3's "the request is
never written" is why there is no `Persistence` here. `MaxStoredBytes` (512 MiB) bounds every file held, inputs and outputs; an upload past it is
a 503 naming the key, and **nothing is evicted to make room** — a caller's unread answers are not the hub's to drop. A batch's own output is
kept even past the cap (it was paid for); the next upload is what is refused. `MaxFileBytes` (32 MiB) bounds one upload, read section by
section with `MultipartReader` and counted as it arrives, because `ReadFormAsync` would spill it into an `ASPNETCORE_*.tmp` (53's finding). A
line's request is dropped the moment it has its answer, and both are dropped when the files are written. Files and finished batches go after
`RetentionSeconds` (86400) or on `DELETE`. A file and a batch are their submitter's: another client's id is the 404 of none (25 D4).
`/api/admin/batches` lists every batch with its client and counts, never a line. Nothing logs a line or an answer (`NoPromptAndNoAnswerReachesTheLog`).

**D4 — the create call checks the file, and a bad file is a `failed` batch with `errors`, as OpenAI answers.** Each line: a JSON object, a
unique `custom_id`, `method: POST`, `url` equal to the batch's `endpoint`, a `body` with a `model`; at most `MaxRequestsPerBatch` (10 000). Up to
100 errors, by line number. The batch is never half-run: one bad line fails it before anything is sent. A body the translator refuses at run
time (a remote `image_url`, 29 D2) is that line's 400, not the batch's. `MaxActivePerClient` (4) unfinished batches per client, then 429.

**D5 — in an active-active cluster a batch and its files are found on the member that holds them (132 D4, 160 D1).** `GET`/`DELETE
/v1/files/{id}…`, `GET /v1/batches/{id}` and `POST …/cancel` for an id this member does not hold go to each live member until one does not
answer 404; a `POST /v1/batches` whose `input_file_id` is not held here goes to the member that holds it (body rewound, as 132 D3's). Lists stay
per member (132 D6); a standby refuses all of it already, under `/v1` (32 D6).

**Not done, named:** persistence (D3 — deliberately; **since 162 `Batches:Persistence` keeps the record, the answers and the output files, never the input**); a solo node has no batches; no console panel and no `/metrics` series (**both since 162**); `/v1/responses`
lines; a batch's lines are not retried on another member when a member stops (the batch is lost with it, like everything in its memory; **since 162, under `postgres`, another member ends it with the answers it had**).

Tests: `BatchTests` (Coordinator — the file check by line, a failed batch sends nothing, the files in the input's order, `Parallel`, a 503
waited out, the window, a cancel, an embed metered to its submitter, tenancy, the storage cap, retention, the log, the validator),
`ClusterForwardingTests` (D5), `OpenAiAuthTests` (the routes under the guard), `BatchMeshTests` (Mesh — multipart upload to answers through a
real node two at a time, a cancel reaching the backend, a bad file, off).

### Phase 162 (a batch outlives its hub: the answers kept, the requests never)

`BatchArchive.cs` (`IBatchArchive`, `NoBatchArchive`, `FileBatchArchive`, `ArchivedBatch`, `ArchivedBatchAnswer`, `ArchivedBatchFile`),
`PostgresBatchArchive.cs`, `Batches:Persistence` + `Batches:DataDirectory`, `BatchRegistry`'s restore, `Interrupted` and `Adopt`, the
console's Batches panel and the `inferhub_batch*` series. User-picked from four candidates; the user also chose what is kept (the answers,
not the input) and both stores (file and postgres).

**D1 — rule 4's twelfth exception widened to batches, `Batches:Persistence`, off by default.** `none` writes, opens and lists nothing
(`NoBatchArchive`), so 3.122 is the default exactly. Under `file` or `postgres` the archive keeps a batch's record (names, times, counts,
and while it runs each line's `custom_id`), each answer of a running batch **as it arrives** (the output line OpenAI's file would hold),
and the output and error files. **Never the input file** — 161 D3's reason and 157 D3's, and the user's choice: a batch's input is a file
of prompts, and nothing here has a field one could occupy (`ThereIsNoColumnALinesBodyCouldOccupy`). The answers are content, so turning
it on answers a retention question: `RetentionSeconds` and not one second longer, applied again on load. **The `custom_id` is kept and
is not a prompt**: it is the caller's label for a line, the key OpenAI's own output file carries beside every answer, and the only way to
name the lines a restart left unanswered. It is never logged (rule 7's metadata line, 42 D5). **Considered and rejected: keeping the
input to resume a batch** — the first prompts on a coordinator's disk, offered to the user and declined; **and an answer written only at
the end** — the restart this phase exists for is exactly the one that comes before the end.

**D2, load-bearing — a batch the restart caught ends now, with the answers it had, and nothing is sent again.** On load (157 D2: before
any route answers) an unfinished batch becomes `failed` with one error `hub_restarted` naming how many lines were answered; its output file
holds the lines answered 200 and its error file the others, in the input's order, every line with no answer carrying
`hub_restarted` — "submit it again". A batch whose cancel had been asked becomes `cancelled`, its unanswered lines `batch_cancelled`, as
the cancel would have ended it. A line in flight at the restart may have run on a node; its answer is lost and it is named as unanswered —
the caller pays a resubmit, never a duplicate it did not ask for (47 D7). Ended batches are served again; a file or a batch past the
window is deleted on load. **A graceful stop is the same restart** (`HubStopping`, on `ApplicationStopping`, before the server closes
the node connections): no line starts, a non-200 that comes back is not kept, a batch with lines left is not ended. 3.123.0 lacked it,
and under `docker restart` the lines it kept starting came back `404 model_not_found` — kept as answers, and, given time, `completed`.

**D3 — the output files have ids made from the batch's, and only the member that ended the batch writes them.** `OutputFileId` is the
batch id hashed with `output` / `error`, so writing them twice — a crash between the files and the record on one host — writes the same
file and leaves no orphan holding answers nobody can reach. In a cluster the conditional `UPDATE` is the claim and comes **first**: a
member that loses it writes nothing, because the files it would write share their ids with the winner's (or the owner's, finished a
moment earlier) — found in review, before any test: the first draft wrote, lost, and deleted the winner's files. A member that dies
between its claim and its files leaves a record naming files that are not there (named, not fixed). A running batch's answers go when its ended record is written
(`file`: the `.answers.jsonl` is deleted; `postgres`: in the same command). The file layout is a file per thing (56 D4): `DELETE` and the
window are each a `File.Delete`, and the loader removes a `.tmp`, answers with no record and bytes with no record.

**D4 — `postgres` is the cluster's own database, as 160 D2's jobs are, and a member reads what another wrote.** Tables `batches`,
`batch_answers`, `batch_files` in `Cluster:Schema` over `Cluster:ConnectionString`; the validator refuses `postgres` without
`Cluster:Enabled`. A member loads only its own rows. A batch or file this member does not hold — 161 D5 already asked the live members —
is read from the tables: an ended batch is served with its files; an unfinished one whose member is alive is a `503` + `Retry-After`
(`batch_elsewhere`), never the 404 that tells a caller to give it up; one whose member is gone is ended as D2 says, by
`UPDATE … WHERE ended_at_utc IS NULL`, so one member wins and a member that finished it a moment earlier is believed. Whoever is up
expires the shared tables once a minute (ended past the window; unfinished older than the window plus a line's deadline past it).
Lists stay per member (132 D6). **Considered and rejected: a sweep that ends every dead member's batches** — 160 D3's reason.

**D5 — the console and the scrape show batches, never a line.** The Batches panel reads `/api/admin/batches` every 5 s (client, endpoint,
status with the first error's sentence, answered/failed/total, storage and where batches are kept — `persistence` and `retentionSeconds`
are now on that payload). `/metrics` while `Batches:Enabled`: `inferhub_batches{status}` for all eight statuses and
`inferhub_batches_ended_total{status}` for the four terminal ones, both present at zero like the image queue's (51 D2 — a hub that runs
batches and holds none is saying something), `inferhub_batch_stored_bytes`, `inferhub_batch_lines_total{outcome}`. No client or model
label: an admin reads those off the panel, and a client id per series is a cardinality nobody bounded (152's reason).

**Not done, named:** a solo node has no batches; `/v1/responses` lines; `GET /v1/batches` lists this member's batches only; a batch is
not resumed on another member — it is ended there with its answers.

Tests: `BatchArchiveTests` (Coordinator — a second registry over the same directory: an ended batch and its files served and the input
not, an interrupted batch failed with its answers in order and nothing dispatched, a third start failing nothing twice, cancel asked ends
cancelled, the window on load, a delete unlinks, the validator, the scrape), `PostgresBatchArchiveTests` (gated — own rows on load, one
winner, never beats a finish, another member's registry serves, ends and waits, `AMemberThatLosesTheClaimWritesNothingSoTheOwnersFilesStand` —
red with the files written before the claim — and no column a body could occupy).

### Phase 167 (an embedding takes the door a chat takes: the client's limits, the wait for a full fleet, a second node)

Until v3.128 `/api/embed`, `/api/embeddings`, `/v1/embeddings` and a batch's embeddings line called `IEmbeddingDispatcher` and nothing
else: no `AdmissionControl` (a client limited to one model embedded with any other; a spent `TokensPerDay` refused nothing, though the
meter had counted every token), one `Route` and one send (a fleet at its declared cap got the embed anyway; a node leaving was a 502
with another holder idle), and a model whose only holder had a dead backend was the 404 that 69 D3 removed for chat. Named in 154 and
161. Code: `Endpoints/EmbedEdge.cs`, `Services/EmbeddingDispatcher.cs`.

**D1, load-bearing — admission is at the edge, once per request somebody sent; the dispatcher admits nothing.** `EmbedEdge.RunAsync` is
the door: the trail's model (125), the class (126), `AdmissionControl.TryAdmit`, the lease held for the dispatch, and one `Outcome` for
every ending, which each caller words in its dialect — the three routes, a batch line (with the create call's `ClientContext`, 161 D1)
and the MCP `embed` tool. The dispatcher is also what retrieval calls for a chat's query *inside* a request `InferenceCore` already
admitted; admitting there would count that request twice, and with `MaxConcurrent: 1` it would refuse itself. **Considered and
rejected: an "already admitted" mark on the flow** — a second thing to keep true on every path in. **Not admitted here, named:** ingestion's
chunk batches and `/api/vector`'s text upsert and query — since 183 admitted at their route (183 D1), not in this door.

**D2 — the wait and the second node are the dispatcher's, so every embed gets them.** Every holder at its declared `MaxConcurrency` →
`RequestQueue.WaitForCapacityAsync` (25 D5: `Queue:MaxWaitSeconds`, `MaxDepth`), then `EmbeddingUnavailableException` — a 503 +
`Retry-After` at the edge. It is an `InvalidOperationException` on purpose: `IngestionPipeline` already sends a failed batch again and
`RetrievalPipeline` already has a failure path, and neither should learn a new type from the coordinator (rule 2). `/api/vector` and
the documents route answer it as 503 rather than their 400. No slot wait (110): an embed is short, and Ollama serves it beside a chat.

**D3 — an embed whose node left is sent again, once, to another holder.** It keeps nothing on its node and the caller has received
nothing; a new job id, the chat's failover counters (`RecordFailoverAttempted`/`Succeeded`). The dispatcher also calls
`Metrics.RecordModelServed` now — it never had, so a model used only for embeddings looked idle to 78's scale-in.

**D4 — the class rides the flow with the client.** `EmbeddingAttribution` (161) carries `(Client, Priority)`; the edge enters it from
`ClientContext.PriorityClass`, a batch run from its line context. With `Priority:Enabled` a background embed is held by
`PriorityGate.HoldBackgroundAsync` as a background chat is (126 D3) and waits behind a higher class in the queue (126 D4). An embed the
hub makes for itself with no class on the flow is `normal`.

**D5 — outside the allowlist and "nobody holds it" are one 404, in these routes' sentence.** 25 D4's byte-identical rule: the edge
answers an allowlist refusal with `NoEmbeddingNodeException`'s own message, not admission's `model 'x' not found`, which on these routes
would tell the two apart. `HoldersThatCannotAnswerNowAreA503NamingWhyNotA404`: when `Route` finds nobody and the registry holds the
model only on nodes that cannot take it (unhealthy 69, over a cap 82, paused 116), the answer is `InferenceCore.WhyNoHolderServes`' 503.
A model that is held and declares no `embed` stays a 404 — it never becomes servable by waiting.

**Not done, named:** a solo node's `/api/embed` (no clients with limits there); a provider arm for embeddings (65 D5 stands); `429`
from the per-minute token window counts an embed's tokens after it ran, as a chat's (25 D4).

Tests: `EmbedAdmissionTests` (Coordinator — the three routes refuse outside the allowlist with the bytes of a model nobody holds and
send nothing, a rate limit's second embed is a 429 with `Retry-After`, a spent budget a 402 in OpenAI's envelope, the lease given back
after an answer and after a failure, a full fleet waited out and a bound that ends in the 503, a node that left and a second that
answered, no second node, a background embed that leaves the last place, an embed counted as its model served), `BatchTests`
(`AnEmbeddingLineOutsideItsSubmittersAllowlistIsA404AndIsNeverSent`).

### Phase 171 (a name a client knows, answered by a model the fleet has) — load-bearing

`Models:Aliases`, a list of `{ Name, Models }`, read by `ModelAliasTable` (`InferHub.Shared/Models`) on the hub (`ModelNames`) and
on a solo node (`LocalModelNames`). A list and not a map: configuration reads a `:` in a key as a path, so `"qwen3:8b": […]` would
silently become something else. Exact beats a pattern, the longest pattern beats a shorter one, `*` only as the last character; a
section that does not validate stops the start, and an edit that does not keeps the last table that did.

- **D1 — a name that is a model is that model.** Held by any node, even one that cannot take it now, mapped at a provider, or held by
  a cluster member: never redirected. **Rejected: an alias that wins** — a typo in config would swap the model under clients that
  asked for it by its own name.
- **D2 — resolved once, at `InferenceCore.DispatchAsync` (and `EmbedEdge.RunAsync`, and the local API's `LocalJob.JobAsync`); all that
  follows runs on the real name**: allowlist, budget, routing, a provider's policy, metering, audit. Nothing downstream knows an alias
  exists. A busy model is waited for as always; the next target is taken only when nobody can serve the one before, and never after
  dispatch. A job a hub sends a node is never renamed by the node.
- **D3 — an allowlist is about models, not names.** A target outside the caller's is passed over; with none inside, the name is the
  404 of a name nobody has. A cloud model answers only where the operator listed it *and* a provider maps it (rule 6's spirit:
  egress is written down).
- **D4 — an embedding uses the first target or fails.** Vectors of two models cannot be compared, and a silent second choice would
  put numbers that mean nothing into an index.
- **D5 — the answer carries the asked name; `X-InferHub-Model` carries the real one**, set before the first byte and only when they
  differ. A client that checks the echoed name keeps working, and nobody is misled about what answered.
- **D6 — a solo node's unknown model is a 404**, as on a hub; it was a 502. Only when the error says so *and* the backend's list
  lacks the model: either alone is also said by failures that are the server's.

Not aliased: image, audio, video and rerank models, Brio, a collection's embedding model. Members of a cluster need the same section.
**Found live:** Codex asking for an OpenAI model sends `additional_tools` built round a grammar tool, so it stays 169 D6's 400; it
works through an alias OpenAI does not have (`model = "smart"`).

Tests: `ModelAliasTableTests` (Shared), `ModelAliasTests` (Mesh), `ClusterForwardingTests` (Coordinator).

### Phase 172 (the weights follow the demand: one more copy of a busy model, on a node whose owner agrees) — load-bearing

`AutoScaling:Replicate` (off), ticked by phase 76's `AutoScalerService` (so `AutoScaling:Enabled` and `DryRun` gate it too);
the work is `ModelReplicator`. 76 named the pull it would not make "a separate, riskier feature"; this is that feature, bounded.

- **D1 — the signal is demand a copy would have met: a request that found every node serving its model busy.**
  `Metrics.RecordModelSaturated`, in `InferenceCore.DispatchAsync` once a node is chosen: the model is at its declared cap
  (`Queue.IsSaturated`) or no holder has a free slot (`FleetSaturation.HasNoFreeSlot`). Read as a per-tick delta against
  `PressureThreshold`, like 76's counter. **Rejected: 76's capability-unavailable count** — it measures a disabled copy, not
  a full one. **Rejected: a model nobody holds** — a 404 is a name, and a caller must not be able to make the fleet download
  whatever it types. Embeddings are not counted (167's dispatcher waits on its own).
- **D2 — only a model the operator listed is ever copied.** `Models`, exact or a prefix ending in `*`, matched as Ollama
  resolves names (`:latest`). Empty copies nothing. **Rejected: every model** — a pull costs a disk and a network for minutes.
- **D3 — a copy already on a disk before a copy over the network.** A saturated model first gets 76's toggle on a node that
  holds it disabled; only then a pull. A candidate is uncordoned, healthy, unthrottled, not paused, manages models, holds no
  copy and runs no pull of ours; least busy first. Bounded by `MaxReplicas` (copies on disk plus pulls running) and
  `MaxConcurrentPulls` fleet-wide (default 1).
- **D4 — the node's owner decides, by the question their app asks.** The scaler sends 120's `install` (link = the model,
  engine = `Replicate:Engine`, default `ollama`, never `force`) and sends the pull the node agreed to. So
  `Node:Management:AllowFromHub`, `MaxModelGiB`, `KeepFreeGiB` and the fit estimate all apply, judged by the node. A node
  older than 3.81 cannot be asked and is skipped. **Rejected: a raw phase-26 pull** — it reads none of the owner's terms, and
  the hub knows nothing about the node's free disk. A refusal costs that (node, model) the cooldown, and the next node is asked.
- **D5 — a copy under another name is no copy.** If the node would install a different name, nothing is pulled: the fleet would
  route nothing new to it. A pull that never reports its end (node gone, or past `PullTimeoutMinutes`) stops holding a place.
- **D6 — the scaler deletes only what it placed, and never the last copy that serves.** With `RemoveIdleCopies`, a placed copy
  that served nothing for `ScaleIn:IdleMinutes` is deleted while another node still serves the model. What it placed is kept in
  memory only: **a restart turns every copy it made into an ordinary one, which it then never deletes.** **Rejected: persisting
  the record** — deleting weights on the strength of a file that outlived the fleet it described is the worse failure.
- **D7 — a placed copy is idle from when it arrived.** Scale-in (78) and removal count idleness from the later of the last
  answer and the arrival, or a fresh copy on a long-running hub would be disabled at once.

Seen in `GET /api/admin/autoscaling` (settings, pulls running, copies placed, the last 50 decisions with a reason each) and the
audit log (`model.replicate:*`, `model.remove-copy:*`, actor `auto-scaler`). Not a console panel. Each cluster member scales the
nodes connected to it. Tests: `ModelReplicatorTests` (Coordinator).

### Phase 173 (a batch runs on a node of its own: OpenAI's Batch API with no coordinator) — load-bearing

`/v1/files` and `/v1/batches` on a solo node (`LocalApi:Enabled`), by `LocalBatchRunner` + `LocalBatchEndpoints` in
`src/InferHub.Node/LocalApi/`. 159 did this for text jobs; this is the same move for 161/162.

- **D1 — the book moved into `src/InferHub.Shared/Batches/`; each host keeps only what sends a line.** `BatchBook` holds the
  files, the batches, the parse, the run loop, the window, the output and error files, the sweep, 162's restore and 162 D4's
  adoption; a `BatchLineSender` delegate answers one line `(status, body, retryAfter)`. The hub's `BatchRegistry` keeps its API
  and sends through `InferenceCore`/`EmbedEdge` (entering the batch's organisation and attribution per line, where it used to be
  per batch — same flow, smaller scope); the node's sends through its `InferenceExecutor`. Options, `FileBatchArchive` and the
  vocabulary moved with it; `PostgresBatchArchive` and the endpoints stayed. Shared stays dependency-free: plain options with
  `Problems()`, `info`/`warn` delegates, int statuses. The sentences that named "the hub" name the host (`"node"` on a node);
  the code `hub_restarted` is the same on both, as 159's is. **Rejected: a smaller second copy in the node** — two copies of the
  error file's order and of `hub_restarted` drift the day one is amended (159 D1's reason).
- **D2 — a full node is waited out, as a full fleet is.** A line that finds the slot gate (37 D9) or the resource cap (82) full
  is a 503 with that gate's `Retry-After`, which 161 D2's loop already waits out until the window ends. **Rejected: failing the
  line `server_busy`** — a batch is "whenever you can", and a busy laptop is the normal case. The node's executor answers a
  cancelled call with a failed result where the hub's dispatch throws, so the runner throws on a cancelled token: a cancel, the
  window or the node's stop is never written as the line's answer (a test caught exactly that: `batch_cancelled` came out a 502).
- **D3 — the wire is one: `BatchWire`.** The file object, the batch object, the list page and both error bodies are rendered
  there for both hosts. The multipart form is read by each host (ASP.NET's `MultipartReader` is not Shared's to use); what each
  hands the book is the same three values.
- **D4 — `Batches:Persistence=file` on a node is the hub's `FileBatchArchive`** under `Batches:DataDirectory` (images:
  `/data/batches`); `postgres` fails the node's start-up naming the key. No priority (126), organisations (130) or providers on
  the node; `Batches:Priority` is read by the hub only. No admin listing (37 D5): `GET /v1/batches` already lists every batch.

Tests: `SoloBatchTests` (Mesh); the hub's `BatchTests`, `BatchArchiveTests`, `PostgresBatchArchiveTests`, `BatchMeshTests`
unchanged in meaning.

### Phase 174 (a model named for retrieval answers to the key's list) — load-bearing

167 D1 named the gap: ingestion's chunks and `/api/vector`'s text upsert and query were "scoped by collection, still open to
any embedding model" — and so were `/search`'s `embeddingModel`, federated retrieval's, a chat's `X-InferHub-Retrieve-Model`,
and the chat model `/search` hands the LLM reranker (`model` with `rerank: true`), which ran a chat on any model the fleet
held. A key limited to `["llama3"]` could make the fleet run all of them. Code: `Services/ModelAllowlist.cs`,
`EmbeddingDispatcher.DispatchEmbedAsync`, and the node-owned branches of `SearchEndpoints`, `FederatedRetrievalEndpoints`,
`IngestionEndpoints`.

- **D1, load-bearing — the embedding check is in the dispatcher, because every hub embed passes there.** The caller is
  `EmbeddingAttribution.Client`, else the request's client (the same lookup the meter always used, now made before the
  dispatch). Outside the list throws `NoEmbeddingNodeException(model)` before routing, so every route — the three vector
  routes, ingestion, search, federated, a chat's retrieval, the MCP tools through their sub-requests — answers with the bytes
  it already gives for a model nobody holds (25 D4), and nothing is sent. It is an allowlist check only: no lease, no
  budget, so 167 D1 (a chat's retrieval is not admitted twice) stands. **Rejected: a check per route** — seven places to keep
  true, and the eighth route would be the hole.
- **D2 — the operator's choices answer every key.** `VectorStore:DefaultEmbeddingModel` and `Ingestion:EmbeddingModel` pass
  for any client, named or not: a collection's vectors come from them whoever asked, and a key limited to its chat models
  must still search the collections 31 gave it. **Rejected: checking the default too** — it breaks every existing RAG key,
  for a model the key did not choose. The edge (167) still admits `/api/embed` with the default against the list, as before.
- **D3 — a rerank model outside the list is dropped, as one nobody holds is.** `/search` and `/api/retrieve/federated` set
  `model` to null before the pipeline; `LlmReranker` then uses `Retrieval:RerankModel` or keeps the order — what it did for a
  model no node holds. Not a 404: a search with a reranker it cannot have is still a search.
- **D4 — a node-owned collection is asked at the hub, before the owner is.** The owner embeds with its own engine, so the
  dispatcher never sees the model. Ingest → `404` in `NoEmbeddingNodeException`'s sentence; search → what the hub's pipeline
  gives for a model nobody holds (`Retrieval:OnMissing`: `424` with that sentence, or no hits); federated → `unavailable`
  (or `ok`, 0). Given for any model outside the list, held or not. Not byte-identical to the owner's own answer for an
  unknown model (that answer is the node's); it tells nothing about what the fleet holds.

**Not done, named:** a solo node (no keys with limits there); aliases on the retrieval routes (171: a collection's
embedding model is not aliased). Budgets and rate limits on ingestion and `/api/vector` came in 183.

Tests: `RetrievalAllowlistTests` (Coordinator — five routes outside the list give the bytes of a model nobody holds and send
nothing, the same routes on the list embed, the default for a limited key, the rerank model dropped, a node-owned ingest,
search and federated corpus refused before the owner is asked, the dispatcher's refusal and its two operator defaults).

### Phase 183 (ingestion, the vector routes and search take the client's limits) — load-bearing

Until v3.143 the five routes that make the fleet embed for a caller — a document ingest, `/api/vector/{c}/upsert|query|retrieve`
with `text`, `/api/collections/{c}/search`, `/api/retrieve/federated` — were metered at the funnel (25 D3) and admitted by
nothing: a key whose `TokensPerDay` was spent kept filling a collection, and `MaxConcurrent`/`RequestsPerMinute` did not exist
there. 167 and 174 named it. Code: `Endpoints/RetrievalAdmission.cs`, `AdmissionControl.TryAdmitRetrieval`.

- **D1, load-bearing — admitted at the route, by an endpoint filter the route opts into, and a test finds the route that did
  not.** The dispatcher cannot do it: 167 D1 — it also embeds a chat's query inside a request already admitted, and would
  count that request twice (`MaxConcurrent: 1` refusing itself). So the door is per route, which is what 174 D1 rejected for
  the allowlist ("the eighth route would be the hole"); the hole is closed by `RetrievalAdmissionTests.EveryRouteThatWrites
  OrSearchesACollectionTakesTheDoor`, which lists every POST under `/api/vector/{collection}/`, `/api/collections/{collection}/`
  and `/api/retrieve` from the endpoint table and fails on one without the marker. A filter is in the route's own delegate,
  so an MCP tool (165's sub-requests) passes it once. **Rejected: an "already admitted" mark on the flow**, 167 D1's reason.
- **D2 — every limit but the allowlist, and only where the fleet works.** `TryAdmitRetrieval` is `TryAdmit` with no model:
  budget, rate, tokens per minute, concurrency, held until the handler returns. The model is the dispatcher's to check, with
  the operator's defaults exempt (174 D1/D2); asking the list here would refuse a limited key the collections 31 gave it. A
  `vector` the caller computed is a store operation and is not admitted; neither is a read (`GET` documents, chunks, records).
  A search in `keyword` mode is admitted though nothing is embedded — one rule per route rather than one per body.
- **D3 — the refusal is in the route's own shape.** `{"error", "retryAfterSeconds"}` with `Retry-After`: these routes answer
  every other failure that way (167's 503), and a client of `/api/vector` has never read an OpenAI or Ollama envelope. The
  status and the sentence are `AdmissionControl`'s, so 25 D4 (402 before 429, UTC midnight) holds unchanged.

**Not done, named:** a solo node (no client limits); the trail (125) and priority classes (126) for these routes — they are
not chats; the 500 a search, a federated retrieval or a chat's retrieval gave for an allowed embedding model of the wrong
dimension (the vector routes give 400) — found in 174, closed by 184 below.

Tests: `RetrievalAdmissionTests` (Coordinator — six routes over real Kestrel: a 429 with `Retry-After` that sends nothing, a
402 after an embed metered by the real dispatcher, the slot given back, a caller's vector not admitted, a limited key on the
operator's default, a node-owned ingest refused before the owner is asked, no limits as before, reads not admitted, and the
route table guard).

### Phase 184 (a query of the wrong length is the caller's 400, everywhere) — load-bearing

Until v3.144 a query embedded by a model whose vectors were not the collection's length reached the store, which threw (the
local store an `ArgumentException`, Qdrant and pgvector their own errors), and nothing on the search, federated or chat paths
caught it: a `500`. The vector routes had said `400` since phase 14. The usual cause is two operator settings that disagree —
`Ingestion:EmbeddingModel` filled the collection, `VectorStore:DefaultEmbeddingModel` asks it. Code: `RetrievalPipeline.EmbedAsync`,
`RetrievalRefusedException` (both `src/InferHub.Shared/Vector/RetrievalPipeline.cs`).

- **D1, load-bearing — checked once, in the shared pipeline, after the embed and before any store or replica.** The length is
  asked of the store (`GetCollectionAsync`) and compared with the vector. One place serves the hub, a solo node and the owner
  of a node-owned collection, and every provider and the node replicas alike. **Rejected: catching each store's error** —
  three providers and a replica each fail differently, and a fourth would be the hole. The cost is one store read per
  retrieval (in memory for `local`). A missing collection keeps its own answer (`KeyNotFoundException` → OnMissing, as
  before). A `keyword` search embeds nothing and is not checked.
- **D2 — a 400 whatever `Retrieval:OnMissing` says.** OnMissing is for retrieval that cannot happen *now* — no embedding node,
  no collection. This one can never happen with this model; passing a chat through would answer it ungrounded on every request
  with nothing to say why. So it is its own exception, not a `RetrievalUnavailableException`, and every surface answers it in
  its own shape: `{"error","code"}` on a search, the dialect's 400 envelope on a chat (`invalid_request_error`,
  `code: embedding_dimension_mismatch` on OpenAI's two), and the chat is never dispatched. The sentence names the model, both
  lengths and the collection, and says which field picks the model.
- **D3 — federated marks the one source `refused`, with an `error`, and the others answer.** One collection filled by another
  model is not a reason to fail the fan-out, and `unavailable` would read as an outage.
- **D4 — a node-owned collection's owner refuses with `InferenceResult.Status` 400** (`RefusalStatus`), and the hub's
  `NodeCorpusDispatcher` passes exactly 400 on as the same refusal. An owner older than 3.145 sends no status, and any other
  status (a 404 for a model it lacks) is still the 503 it was.

**Not done, named:** the length is not remembered per collection, so a store read happens on every retrieval; ingestion into a
collection with a model of the wrong length was already a 400 on `local` and is unchanged (other providers not re-checked).

Tests: `RetrievalDimensionTests` (Coordinator — search, the model named, keyword unaffected, federated per source, six chat
dialects never dispatched, OnMissing passthrough still 400, the right length as before, a missing collection as before, a
node owner's 400 passed on and an older owner's failure still 503; 11 of 16 fail with the check switched off),
`SoloRetrievalDimensionTests` (Mesh — a solo node's search and chats, and the owner's corpus search refused with 400).

### Phase 185 (`name` and `name:latest` are one model) — load-bearing

Ollama lists `nomic-embed-text:latest` and answers to `nomic-embed-text`. The hub matched names exactly, so a client's bare name was
a `404` with the model on the fleet — and so was the hub's own shipped `VectorStore:DefaultEmbeddingModel`, `nomic-embed-text`: a
search on default settings was a `424`. Found building 184's rig. Code: `ModelTag` (`InferHub.Shared/Models`), `ModelNames.AsListed`.

- **D1, load-bearing — a name is resolved, the registry still matches exactly.** `AsListed` gives the name as somebody lists it:
  itself when held so written (even by a node that cannot take it now), its other spelling when only that is held. It sits where
  171 resolves an alias, so admission, routing, metering and the job itself carry the listed name — an engine that lists `foo` is
  never sent `foo:latest` — and 171 D5 holds: the body has the asked name, `X-InferHub-Model` the listed one. A request that found
  a node before finds the same nodes. **Rejected: a looser `ModelNamesMatch`** — every reader of the registry (grants, rates,
  replication) would widen at once, the node would get a name it does not list, and two engines listing `foo` and `foo:latest`
  would start sharing one name's traffic. Never a provider: its map is the consent (22 D5).
- **D2 — three doors besides 171's.** `EmbeddingDispatcher` (retrieval and ingestion do not pass `EmbedEdge`), `LlmReranker` (the
  chat's model before its own dispatch resolves it), and `ClusterForwardingMiddleware`, which now asks with no alias configured too.
  Also `GET /v1/models/{id}` and Google's, on the hub and a solo node (the id is the one asked), and `ensure`, which counted a node
  listing `:latest` as without the model and sent another one a pull.
- **D3 — the allowlist reads both spellings as one model, and a refusal still tells nothing.** `ModelAllowlist.Allows` is now the
  only reader of `AllowedModels`; without it `["llama3"]` would refuse the `llama3:latest` that `llama3` became. When the other
  spelling is held and outside the list the name is left as asked, so the `404` is that of a model nobody holds.
- **D4 — an alias for the very name still answers it.** `{ "Name": "llama3", "Models": ["qwen3"] }` beside a held `llama3:latest` is
  what that hub did before, and an upgrade must not change which model answers. Differs from a solo node, where the held model wins
  (171). An alias's targets may be written either way.

**Not done, named:** images, audio, video, Brio, llama.cpp's routes and the cross-encoder (tool names carry no tag); organisation
grants, community rates and a provider's lists stay exact; a solo node on an engine that lists `foo` still sends it `foo:latest`.

Tests: `ModelTagTests` (Shared), `ModelNameTagTests`, `RerankerTests`, `ClusterForwardingTests` (Coordinator), `ModelAliasTests`
(Mesh, the solo lookup). 19 fail with the lookup switched off. `ensure` was checked live only.

### Phase 186 (the media queue: classes of work, and one job that cannot start no longer stops the rest) — load-bearing

First phase of the video track. `ImageJobRegistry` (pictures, edits, clips: one queue, one media job per node) stopped at the first
job it could not place, offered the router one node to leave out, and lost a pump asked for while another ran. `PumpAsync`, `Pass`,
`ImageJobStore.Line`, `IRouter.Route(excludeNodeIds)`, `ImageEndpointSupport.PriorityOf`. No new config needed for D1 and D2.

- **D1, load-bearing — a job no free node can take is stepped over, and that costs it nothing.** 47 D5 stopped there on purpose,
  fearing shortest-job-first. It is not: the walk goes from the head, so whatever starts behind a job runs on a node that job could
  not have used. That holds only because **the busy nodes are read once, at the start of a walk**: a node freed half way belongs to
  the next walk, which starts at the head again. The router is given every busy node to leave out, not one; with one, a third idle
  machine was missed whenever the two busy ones ranked above it (it had chats in flight, or they were 86's warm ones). **Rejected: a
  limit on how often a job is stepped over** — the track's index asked for one, and there is nothing for it to bound.
- **D2 — a pump asked for during a pump runs after it.** `asked` is counted up before the lock is tried and compared after it is let
  go. The sweeper also pumps, every 5 s, while something is queued: a node that joins, returns or is uncordoned raises no event here.
- **D3 — with `Priority:Enabled` the line is by class, then arrival, and nobody is overtaken for ever.** 126 D1 and D2 decide the
  class. A job older than `Priority:MediaMaxOvertakenSeconds` (1800) goes before every class, oldest first. A running job is never
  stopped (126 D3). The order lives in the store, so `queuePosition` and the pump cannot disagree. **Rejected: `ReserveSlots` for
  media** — a node runs one media job, so on a fleet with one card a reserve of one means background never runs. The price: an
  essential clip can wait for one background clip to end; 190's segments make that wait short.
- **D4 — `MaxQueueDepth` counts a job's own class and above.** Otherwise 32 background clips are a 503 for essential work, which is the
  inversion the classes exist to prevent. The queue can then hold up to three times the depth.

`inferhub_priority_*` counts media jobs with the rest: held once when a walk passes it by, waiting until it starts or ends, released
when it starts. It is never timed out: a job already has its 202. The job document has `priority` only while classes are on.

**Not done, named:** tools and audio have no class; a solo node has one client and one line, unchanged; OpenAI's video object has no
place for a queue position or a class, so a clip's are read from `GET /api/videos/jobs`.

Tests: `MediaQueueTests` (Coordinator, the real router), `ImageJobRetentionTests` (Shared, the line and the depth), `ImageJobTests`
(Mesh, the header over HTTP). Stopping at the head, one exclusion, no second pump and no classes were each put back in turn; each
fails at least one.

### Phase 190 (one long clip, many machines: segments a node plans, placed like jobs, joined on one node) — load-bearing

`Images:Video:Segments` (off; `MaxSegments` 24, `MaxAttempts` 2). `SegmentedClip` holds one clip's pieces — the plan, then a segment
per window, then the join — and `ImageJobRegistry` places each piece like a job: `Line`, `PlacePiece`, `RunPieceAsync`. The worker's
half (how a clip is cut, a segment's window, the crossfade) is `python/CLAUDE.md`, phase 190.

- **D1 — off, nothing changes; on, a clip that fits is v3.150's job exactly.** Only a restyle or an inpaint without `seconds` is
  planned. An explicit `seconds` edits the start of a clip, and an extension is a chain (each piece would start from the one before),
  so neither is cut. A plan that says `whole` sends the caller's payload unchanged, so a short clip pays one probe. **Rejected: a
  per-request field** — the caller would need the recipe's longest offer, which the hub does not have (46 D6).
- **D5, load-bearing — a lost node costs its segment, not the clip.** 47 D7 still holds for every other job. A piece whose node
  disappeared waits again, with a fresh dispatch id, up to `MaxAttempts` sends in all; a worker's refusal ends the clip at once,
  because it will refuse again. One seed for every segment, fixed at submit (the caller's or one drawn once), so a re-sent segment is
  the same render. **Metered once**: the megapixel-steps of the segments that came back, summed, and the joined clip's seconds; the
  join and the plan denoise nothing. A lost attempt's card minutes are the operator's, as a lost unsegmented job's are. **Rejected:
  retrying the whole clip** — the argument 47 D7 made against retrying is exactly the cost this avoids.
- **D6 — pieces wait in their clip's place in the line.** `Line` merges the store's queued jobs with the waiting pieces of running
  clips, by class, then arrival (186 D3's overtaking limit applies). With no clip running it is `ImageJobStore.Queued` unchanged. A
  higher class starts at the next segment boundary; nothing running is stopped. A cancel asks every running piece's node; a clip
  cancelled between pieces ends at once. Progress is the segments' steps summed over all of them, and never goes back when one is
  re-sent. A clip holds **one** admission lease while it uses several nodes (25's limit counts requests, not cards).

**Not done, named:** no solo node (one card would run the segments in turn); no cloud provider takes a piece; the hub holds the
delivered segments in memory until the join (at most `MaxSegments × Images:MaxResponseBytes`); the seam is a linear crossfade, not a
model; **no speed figure** — one card here, two nodes over it prove the segments travel, not that they are faster.

Tests: `VideoSegmentTests` (Mesh: two nodes each take a segment, a node taken away mid-segment costs one re-send and the bill still
says two segments, a cancel stops the running segments and meters nothing, a fitting clip and segments off, the ceiling and a bad
mask refused by the plan), `VideoSegmentContractTests` (Shared: a plan with a gap or out of order is refused, the payloads).

### Phase 191 (lip sync on the segments: a second kind of clip the hub can cut)

`SegmentedClip` and the three payloads take an `ISegmentableClip` (seed, the parts the join's sound comes from, an optional
edit operation) instead of a `VideoEditRequest`; `ImageJobRegistry.Segmentable` answers for a restyle or inpaint without
`seconds` (190 D1) and for every `LipSyncRequest`. The plan, the placing, the re-send and the meter are 190's unchanged. What
differs is the node's: a lip sync's plan has no overlap and its join lays the **voice**, not the source's sound, so
`SoundParts` names `audio` there and `video` for an edit, and the join payload carries the request's `consent` because the
worker refuses a join without it. The decisions are `python/CLAUDE.md`, phase 191. **Rejected: a second orchestrator for lip
sync** — the segments were built before 191 so that it would not need one. Tests: `LipSyncTests` (Mesh, four segments on
two nodes, each frame billed once), `LipSyncContractTests` (Shared).
