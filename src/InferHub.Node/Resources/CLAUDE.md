# InferHub.Node/Resources — agent context

**Scope: `src/InferHub.Node/Resources/`.** What a node takes of its own machine: the owner's CPU and
GPU ceiling (82), and the card shared between the services on it — one at a time since 85, and since
187 several at once while their declared figures fit a budget in MiB.

> **Read the root `CLAUDE.md` first, then `src/InferHub.Node/CLAUDE.md`.** That file still owns the
> backends, the supervisor, solo mode and profiles (43). The rule that binds hardest here is **48 D1**:
> memory is declared, never detected.

**Split out in phase 187**, for 62's, 67's and 95's reason: the node's file was at 1100 of its 1100
lines, and the card's blocks (82, 85–87) were the coherent subtree 187 adds to. They moved verbatim.

## Related context

- The per-recipe VRAM gate inside one tool (48), which still applies beside 187's: `src/InferHub.Node/Tools/CLAUDE.md`
- How the hub routes to a warm node (86's router half): `src/InferHub.Coordinator/Services/CLAUDE.md`
- `inferhub-node:all`, the image that turns on-demand on (87): `deploy/CLAUDE.md`

## Decisions recorded here

### Phase 82 (`Node:ResourceLimits` — the node's own CPU/GPU ceiling, and the local configuring UI)

Files: `Configuration/NodeOptions.cs` (`ResourceLimitOptions`), `Resources/` (`ResourceGovernor.cs`,
`ResourceMonitor.cs`, `CpuUsageProbe.cs`, `NvmlProbe.cs`, `HardCpuCap.cs`), `LocalApi/ResourceAdmissionGate.cs`,
`LocalApi/LocalResourceLimitsAdminEndpoints.cs`. User-requested (Bulgarian): an optional, node-local
performance ceiling that overrides everything else, plus a local UI to configure it.

**D1 — the one ceiling in this file with NO matching field on `NodeProfile`.** Every other ceiling —
`Tools:Allowed`, `Node:MaxConcurrency`, `Node:Vram` — a hub-sent profile can *narrow further*
(phase-43 D1). `Node:ResourceLimits` is not on the wire at all: the whole point of a per-box
performance ceiling is the operator's own final word over a coordinator they may not fully trust, and
a profile that could narrow it would still be a coordinator with a hand on the dial. Unset (both
percentages null) is byte-identical to v3.46.
> Phase 102's per-runtime *hard* limits are the opposite case and are on the wire — see its D1 in `src/InferHub.Node/Backends/CLAUDE.md`.

**D2 — soft by default: a debounced admission withdrawal, not a throttle on anything running.**
`ResourceGovernorLogic` (pure, table-tested like `VramBudget`) takes a `ResourceSnapshot` plus the
*current* config on every call — not fixed at construction — specifically so D7's live edits reach it
within one poll. `SustainedPolls` (default 3) and `RecoverPolls` (default 2) are independent
debounces, deliberately allowed to differ: tripping and recovering are different questions, and a box
that just stopped being over its cap is not necessarily routable the very next tick.

**D3 — CPU is hand-rolled per platform, not a package (rule 5).** `CpuUsageProbe` calls
`GetSystemTimes` via P/Invoke on Windows and reads `/proc/stat` on Linux — both idle/total deltas,
zero `PackageReference`s. `System.Diagnostics.PerformanceCounter` (the obvious Windows shortcut) is a
separate NuGet package on modern .NET and was rejected for exactly that reason.

**D4 — enforcement reuses phase 69's exact shape, one field over.** `Heartbeat.ResourceThrottled`
(nullable, null = no opinion, same mixed-fleet rule as `BackendHealth`); `NodeRegistry.FindNodesWithModel`
widens its existing serviceability check (`Backend is null or Healthy`) to also require
`ResourceThrottled is not true` — a throttled node still HAS its models, exactly like an unhealthy
one, so it is unserviceable for **new** placement, not evicted. Solo mode gets a parallel
`ResourceAdmissionGate`, consulted first inside `LocalApiEndpoints.WithSlotAsync` (before a
concurrency slot is even taken) — same 503 + `Retry-After` shape as `LocalConcurrencyGate`, so a
client's retry logic cannot tell the two refusals apart.

**D5 — GPU utilization is Linux-only (`NvmlProbe`), same platform scope as `CudaDeviceProbe`
(phase-39 D5) but re-queried every poll rather than cached at boot.** Set with no NVML device
visible, the node logs once and the GPU half never trips — never a startup failure, the same
never-throw posture the CUDA probe itself takes.

**D6 — the hard cap is a second, independent mechanism, Windows only, applied to tool workers
only.** `HardCpuCap` wraps one Windows Job Object (`JOBOBJECT_CPU_RATE_CONTROL_INFORMATION`, hand-rolled
P/Invoke, zero packages) shared by every tool-worker child process this node spawns —
`ToolWorkerProcess.StartAsync` assigns each one right after `Process.Start()`, the only file that
spawns a worker (D1's own reasoning, phase 41, one mechanism over). Configured once, in
`ResourceMonitor.StartAsync`; re-configuring a job's rate after processes are already inside it is
not attempted, so `HardCpuCapPercent` needs a restart to change — the one field on this whole section
that is **not** live.

**D7 — the local configuring UI is a page served by the node itself over `LocalApi`, not a separate
program.** Considered and rejected: a standalone desktop app (a new project, a new build/release
pipeline, Windows-only) — the node process already has a loopback-guarded HTTP server in solo mode
(`LocalApi`), and `LocalApiAuthMiddleware.IsGuardedPath` already protects everything under `/api/`, so
mapping the panel at `/api/admin/resource-limits` inherits that guard for free rather than needing a
second auth story invented for it. Writes go to a new, optional, reload-on-change `node.local.json` —
**never** to the hand-authored `appsettings.json`, which would either destroy its `//Key` comments or
fight the page's own last write. `node.local.json` is pinned to `AppContext.BaseDirectory` explicitly
(not left to the host's default content root) because the admin endpoint writes there too — the two
must agree on one file, and the content root under `dotnet run` is the project directory while
`AppContext.BaseDirectory` is the build output; found live, by actually running a node and posting to
the page, not by a unit test. `ResourceMonitor` reads `IOptionsMonitor<NodeOptions>` fresh every poll
rather than caching `IOptions<NodeOptions>` at construction, which is the whole of what makes a save
reach the governor with no restart. **Trade-off stated in the page itself and in
`appsettings.json`'s own comment:** the page requires `LocalApi:Enabled=true`; a purely meshed node
reaches it only after turning that on (loopback-only by default, so doing so for this alone is safe),
or edits `node.local.json` by hand — same format either way.

Verified live, not just by the unit suite: a solo node run from source with `MaxCpuPercent=1` tripped
within two polls, a chat request got a `503` naming the cap and `Retry-After: 15`, a `POST` to
`/api/admin/resource-limits` raising the cap to 100 reached the running governor within one poll with
**no restart**, and the next chat request passed the gate. `dotnet test InferHub.sln` green
(1631+ tests, four new files: `ResourceGovernorTests`, `ResourceAdmissionGateTests`, plus
`NodeRegistryTests`/coordinator-side additions).

### Phase 85 (`Node:OnDemand` — one GPU service at a time, released between jobs)

Files: `Configuration/NodeOptions.cs` (`OnDemandOptions`), `Resources/GpuArbiter.cs`,
`Backends/OnDemandBackend.cs`, `Backends/OllamaBackend.cs` (`UnloadAllAsync`),
`Tools/ProcessToolRuntime.cs` (`AcquireWithGpuAsync`), `Tools/ToolWorkerPool.cs`
(`ReleaseWorkersAsync`, `ToolWorkerLease.Gpu`). User-requested (Bulgarian): a desktop whose one card
should run audio, then video, then an LLM, and be free for its owner in between.

**D1 — the unit is a *tenant*, not a model.** `ollama` and `tool:<manifest id>` — the things that
hold VRAM *between* requests. Same-tenant requests share the card (their existing concurrency limits
still apply); a different tenant waits for in-flight work to drain, the holder's releaser runs **to
completion**, and only then is the newcomer admitted — the peak is never both. Nothing mid-job is
evicted, phase-48 D2's rule one level up. FIFO across tenants: once somebody waits, new requests for
the holder queue behind them, or a trickle of chat starves a video forever.

**D2 — a tool is released by stopping its processes, not by the idle hint.** The hint (48 D3) keeps a
Python process alive with its CUDA context — a few hundred MB the owner of a desktop card wants back.
Capabilities are *kept* (unlike `SuspendAsync`): the next request starts a worker that re-reports and
re-narrows exactly as at boot. The eager worker an open model set forces (the v3.10.0 deadlock fix) is
still started, asked, and then stopped right after `StartAsync`, **unless it says it is still fetching** (v3.52, `ready.fetching`). Stopping it then killed the download, so an on-demand diffusion node on a fresh volume declared nothing, ever (found by phase 87; see `src/InferHub.Shared/CLAUDE.md`). It is kept and stopped when it re-declares with nothing left. Model pulls (`AcquireToolAsync`) take
no GPU lease — a 24 GB download holding the card for half an hour would be the wrong trade.

**D3 — Ollama is released by unloading only the models *this node* asked for.** The first cut
unloaded everything on `/api/ps`; checking the real box before the first live run found a 22 GB model another program
had loaded through the same Ollama — a desktop's Ollama is shared, and dropping someone else's model
makes them pay its load again. `OnDemandBackend` records each request's `model`, and
`OllamaBackend.UnloadAsync` matches them against `/api/ps` with `llama3` ≡ `llama3:latest`
(`NormalizeModelName`) — never a blind `keep_alive: 0`, which would load a model just to drop it.
Only the local `ollama` backend is wrapped — an upstream is somebody else's GPU.
`OnDemandBackend` is a decorator at the `IInferenceBackend` seam, so mesh jobs, solo endpoints and
retrieval's embeddings all pass through it without knowing. Listing/pulling/deleting take no lease.

**D4 — refusals reuse existing shapes.** A switch that waits past `SwitchWaitSeconds` throws
`GpuBusyException`; on the tool path it becomes `ToolVramExhaustedException` — phase 48's 503 +
`Retry-After`, because "the card is taken" is the same fact to a client. Off (the default) is
byte-identical to v3.49: the arbiter returns a no-op lease and never releases anything.

Tests: `GpuArbiterTests` (Node — sharing, switching order, linger, FIFO, timeout, a failing releaser,
a stream holding the card to its last chunk) and `OnDemandToolTests` (Mesh — a real echo worker
process is gone after the request, the capability is still declared, and the next request restarts it).

> **Phase 86 — the hub learns who holds the card.** `GpuArbiter.Snapshot()` (null when off) rides
> `Heartbeat.OnDemand`; each releaser now registers **what its tenant serves** (`OnDemandBackend` →
> the backend's `Kinds`, a tool → its pool's *current* `Capabilities`, so a given-up pool is warm for
> nothing). The node resolves tenant → kinds (86 D2) so the hub never learns a tool id. `Changed`
> fires on holder/switching transitions, always off the arbiter's lock (queued to the pool), and
> `CoordinatorConnection` sends one coalesced out-of-band heartbeat (50 ms) so the hub is not an
> interval behind. Solo `/api/status` reports the same `onDemand` object. The router half, and why it
> is a preference and never a filter, is `src/InferHub.Coordinator/Services/CLAUDE.md`'s phase-86 block.

> **Phase 87 — the image that turns this on.** `inferhub-node:all` (`Dockerfile.all`) is `:tools` +
> `:diffusion` in one node with `ENV Node__OnDemand__Enabled=true`. It is the only place the default
> differs, and `OnDemandOptions.Enabled` itself stays `false`. It exists because two containers on
> one card are two arbiters. The image decisions are in `deploy/CLAUDE.md`.
> Running it on a fresh volume is what found the killed-fetch bug in D2 above.

### Phase 187 (`Node:OnDemand:BudgetMiB` — the card holds what fits, and frees it by need)

Files: `Configuration/NodeOptions.cs` (`BudgetMiB`, `OnDemandTenantOptions`, `OnDemandClasses`),
`Configuration/NodeConfigurationValidation.cs` (`ValidateOnDemandBudget`), `Resources/GpuArbiter.cs`,
`Shared/Contracts/OnDemandState.cs` (`holders`, `budgetMiB`, `heldMiB`), the hub's `NodeRegistry.OnDemandChanged`
and `PrometheusFormatter`. Track: `plan/roadmap-v3.147-video.md`. Tests: `GpuBudgetTests` (Node), 85's
`GpuArbiterTests` unchanged, `PrometheusMetricsTests` (Coordinator).

**D1 — One algorithm, and budget 0 is a case of it (load-bearing).** Every tenant has a *need*: its
declared figure, or the whole card. With no budget every need is the whole card, so a tenant fits only
on an empty one — 85's single owner, falling out of the same `Fits`. **Rejected: the old arbiter kept
beside a new one**, chosen by the key: two schedulers of one card to keep correct, and 85's tests would
have stopped testing the code that runs when the key is set. 85's tests pass unchanged.

**D2 — The head of the line is never stepped over, unlike 186 D1.** On the hub a job stepped over
loses nothing: what starts behind it runs on a node it could not use. On one card it loses the room:
a small tenant admitted behind a large one takes the MiB the large one waits for, and a stream of
small ones starves it forever. 85 D1's rule (a request for a tenant already on the card queues behind
a waiter) is kept for the same reason.

**D3 — Declared, never detected; no figure is the whole card.** `Backend` is what the local Ollama
holds with the models this node loads through it; `Tools` is keyed by **manifest id**, not by tenant
id — `:` is the configuration section separator, so a `tool:diffusion` key would bind as a section.
A figure nothing would read fails startup (a figure with no budget, a budget with on-demand off, a
figure above the budget, a class word nobody defined), the `Tools:Allowed` reasoning: an owner reads
their own number back and believes it does something. 48's `Node:Vram` still gates recipes *inside*
the diffusion tool; this gates tenants on the card. They are separate numbers on purpose.

**D4 — Only idle tenants are freed: lowest class, then oldest use, and no more than it takes.** The
class is the **tenant's**, declared by its owner (`interactive` · `normal` · `background`), never a
request's. **Rejected: the class of the last request** — the node never learns 126's classes, and one
background job through Ollama would make chat's weights the cheapest to drop. "Use" ends when the last
lease ends. Victims are taken in that order until the head fits, then each is put back if the head
still fits without freeing it (a small one taken first is not freed once a large one had to go). If
the idle ones are not enough, **none is freed**: releasing them would cost their warmth and still not
admit the head; the next lease to end pumps again. Room already on its way back is counted first.

**D5 — The hub learns every tenant, and the wire without a budget is v3.147's.** `Holder` is the
tenant used most recently and `WarmFor` the union of all of them, so a pre-187 hub routes a budgeted
node warm for anything on its card. `holders`, `budgetMiB` and `heldMiB` are written only with a
budget. The registry wakes the console when the holder *set* changes; `/metrics` emits one
`inferhub_node_gpu_holder` per tenant, plus `_budget_mib` and `_held_mib`. **Not done:** the router's
"free" tier still means "nothing on the card", so a budgeted node with room is not preferred over one
that must free something; and principle 5 of the track (read the card after a release, log what did
not come back) is 196's, with the console.
