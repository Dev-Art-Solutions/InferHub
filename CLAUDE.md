# CLAUDE.md

Guidance for Claude Code here. Only what is non-obvious — README.md has the pitch and config reference.

## What this is

InferHub is a self-hosted, Ollama-compatible inference mesh. A **coordinator** runs on an
always-on, GPU-less host and exposes Ollama-shaped HTTP endpoints; **nodes** run on GPU
machines, reach out to the coordinator over SignalR, and execute prompts against a local
inference backend (Ollama today, pluggable). No port forwarding on the node side.

## Solution layout

```
src/
  InferHub.Shared/        Contracts + Ollama DTOs + the upstream dialects behind IUpstreamDialect
                          (OpenAi/ since phase 22, Anthropic/ since 63, Gemini/ since 64 — both ends speak them),
                          and since phase 38 the whole *pure* retrieval core: Vector/ (IVectorStore,
                          LocalVectorStore, InvertedIndex, HybridSearch, RetrievalPipeline) and
                          Ingestion/ (TextExtractor, Chunker, DocumentIndex, IngestionPipeline).
                          Phase 44 added Vector/Qdrant/ — free only because phase-33 D2 hand-rolled the
                          connector (QdrantVectorStore, QdrantClient, QdrantIdMap) instead of the gRPC client.
                          Still a plain class library with ZERO package references — see rule 2.
  InferHub.Shared.Postgres/  Phase 71. PostgresVectorStore/PostgresSchema/the bootstrap DDL, shared by the coordinator
                          and a node on LocalApi:Retrieval:Provider=postgres. SEPARATE from InferHub.Shared (which
                          stays package-free) because pgvector needs Npgsql/Pgvector at the class itself.
  InferHub.Coordinator/   ASP.NET Core web app (Sdk.Web). HTTP + SignalR hub + routing. Keeps the external
                          vector providers, replication/healing, endpoints, Metrics and PdfTextExtractor.
  InferHub.Node/          Worker service (Sdk.Worker). SignalR client + backend driver. LocalApi/
                          is solo mode (phase 37); Retrieval/ is solo RAG (phase 38); Control/ is the
                          control API, sharing modes and the private corpus (112–114). Two
                          Dockerfiles: the plain one (multi-arch, ~340 MB) and Dockerfile.ollama
                          (phase 39 — amd64, ~4 GB, Ollama inside the container).
  InferHub.Node.WindowsService/  Windows-service host. References InferHub.Node, adds AddWindowsService + install scripts;
                          since phase 101 also the setup's `configure` verb, `update`, and the applier that runs the next setup.
tests/
  InferHub.Tests.Common/       fixtures and hosts. A library, not a test project.
  InferHub.Tests.Shared/       pure: contracts, renderers, stores, the context contract
  InferHub.Tests.Coordinator/  endpoints, routing, vector, cluster, metrics, console
  InferHub.Tests.Node/         backends, supervisor, tool runtime, solo, profiles
  InferHub.Tests.Mesh/         real Kestrel + real SignalR + real child processes
  InferHub.Tests.Desktop/      the desktop app's client core (no window)
                               See tests/CLAUDE.md. Split in phase 52 (D3).
deploy/
  docker/                 Compose stack (coordinator + node), Postgres overlay, runbook.
  postgres/               Postgres+pgvector for the gated integration tests.
  windows/                Node-as-a-Windows-service install scripts; installer/ is the Inno Setup setup (phase 101).
desktop/                  InferHub Desktop (phase 115): Avalonia app + package-free Core, its own desktop/v* release.
.github/workflows/        CI: build+test and docker image build on PRs; GHCR publish on v* tags.
plan/                     Phase build-briefs. Not shipped; lives in repo for context.
tools/
  InferHub.Eval/          Retrieval eval harness (phase 24). Standalone console, no project refs, NOT in the images.
  InferHub.Migrate/       Cross-provider vector migration (phase 35). Standalone console; references the
                          Coordinator to compose real stores through the one composition root. NOT in the images.
  InferHub.SignIn/        `inferhub-signin`, the ChatGPT sign-in helper for a remote coordinator (phase 103).
                          References only InferHub.Shared; attached to releases, NOT in the images.
```

- TFM: `net10.0`, `Nullable enable`, `LangVersion latest` — set in [Directory.Build.props](Directory.Build.props).
- Solution version is also in `Directory.Build.props` (`<Version>`); bump it when tagging a release.
- `InferHub.Coordinator`, `InferHub.Node` and `InferHub.Migrate` grant `InternalsVisibleTo` to all
  five test assemblies — tests can reach internals. **Add a test project and you must add it there
  too**, or it fails at compile time, which is the right failure.

## Build / test / run

```powershell
dotnet build InferHub.sln
dotnet test  InferHub.sln                      # everything, in parallel, as CI does
# or just the slice you changed — the point of phase 52
dotnet test  tests/InferHub.Tests.Shared       # ~2s
dotnet test  tests/InferHub.Tests.Coordinator  # ~5s
dotnet test  tests/InferHub.Tests.Node
dotnet test  tests/InferHub.Tests.Mesh         # the slow, honest one

# two terminals for a local end-to-end:
dotnet run --project src/InferHub.Coordinator    # http://localhost:5080
dotnet run --project src/InferHub.Node           # talks to Ollama on :11434
```

Loopback skips auth by default (`Auth:RequireAuthForLoopback=false`) — local curl just works. Set keys via env vars or user-secrets (`dotnet user-secrets`); never commit secrets into `appsettings.json`.

## Where the rest of the context is

**This file holds what is true everywhere. Everything else lives next to the code it constrains,**
and your editor loads it when you work in that subtree — so an agent fixing a Python worker no
longer pays for the Qdrant connector's UUID mapping and the cluster lease's split-brain fence.

| Working in | Also read | Holds |
|---|---|---|
| `src/InferHub.Shared/` | `src/InferHub.Shared/CLAUDE.md` | contracts, the OpenAI/Ollama dialects, the retrieval core, the vector stores, the image and video envelopes, the upstream dialects (OpenAI, Anthropic and Gemini) · phases 24, 29, 33, 34, 40, 46, 47, 57, 61, 63, 64, 70 |
| `src/InferHub.Shared.Postgres/` | `src/InferHub.Shared/CLAUDE.md` (its "Phase 71" note) | the Postgres+pgvector store and bootstrap, shared by the coordinator and a node · phase 71 |
| `src/InferHub.Shared/ChatGpt/`, `src/InferHub.Coordinator/ChatGpt/`, `src/InferHub.Node/Backends/ChatGpt/`, `tools/InferHub.SignIn/` | `src/InferHub.Shared/ChatGpt/CLAUDE.md` | Sign in with ChatGPT: the Responses dialect, the OAuth flow, the encrypted store, the coordinator's pairing, the node's own sign-in · phase 103 |
| `src/InferHub.Shared/CloudMedia/`, `src/InferHub.Coordinator/Services/MediaProviders.cs`, `src/InferHub.Node/Tools/CloudMediaRuntime.cs` | `src/InferHub.Shared/CloudMedia/CLAUDE.md` | pictures, voices and transcripts from OpenAI and Google with an API key, and video from Google (Veo, Omni): the shared client, the hub's `Media` map and policy, the node's `CloudMedia` section · phases 104, 105 |
| `src/InferHub.Shared/Quota/`, `src/InferHub.Coordinator/Services/CoordinatorQuota.cs`, `src/InferHub.Node/Quota/` | `src/InferHub.Shared/Quota/CLAUDE.md` | provider limits: a ChatGPT plan's five-hour and weekly windows, rate limits, spend against a budget, on the hub and on every node · phase 106 |
| `src/InferHub.Coordinator/` | `src/InferHub.Coordinator/CLAUDE.md` | endpoints, routing, admission, cluster, the console, the cloud providers; Anthropic's Messages API answered at `/v1/messages`, on a solo node too · phases 21–23, 25, 26, 30, 32, 45, 51, 57, 59–65, 69, 70, 168 |
| `src/InferHub.Coordinator/OpenAi/`, `src/InferHub.Shared/OpenAi/ResponsesDialect.cs`, `src/InferHub.Shared/Gemini/GenerateContentDialect.cs`, `src/InferHub.Coordinator/Endpoints/GeminiEndpoints.cs`, the node's `LocalResponsesEndpoints.cs` and `LocalGeminiEndpoints.cs` | `src/InferHub.Coordinator/OpenAi/CLAUDE.md` | OpenAI's Responses API answered at `/v1/responses`, and Google's Gemini API at `/v1beta` and `/v1/models/{model}:{method}`, on a solo node too — typed stream events, thinking, functions; nothing kept, so nothing chained; hosted tools withheld and named · phases 169, 170 |
| `src/InferHub.Coordinator/Vector/` | `src/InferHub.Coordinator/Vector/CLAUDE.md` | the three vector providers, replication and healing, collection ownership, cross-provider migration, federated retrieval · phases 31, 35, 44, 75 (split out in phase 62) |
| `src/InferHub.Coordinator/Observability/` | `src/InferHub.Coordinator/Observability/CLAUDE.md` | `/metrics`, the `Metrics` registry, the OTLP push exporter · phases 28, 66, 81 (split out in phase 81) |
| `src/InferHub.Coordinator/Cluster/` | `src/InferHub.Coordinator/Cluster/CLAUDE.md` | the multi-coordinator lease, the split-brain fence, the standby's refusal set, the node identity record shared across the cluster, failback to a preferred hub, active-active members that pass on what their nodes cannot serve; a text job found on any member and kept in the cluster's Postgres · phases 32, 131, 132, 160 (split out in phase 69) |
| `src/InferHub.Coordinator/Services/`, `src/InferHub.Shared/Models/`, `src/InferHub.Node/LocalApi/LocalModelNames.cs`, `src/InferHub.Shared/Jobs/`, `src/InferHub.Node/LocalApi/LocalTextJobRunner.cs`, `src/InferHub.Shared/Batches/`, `src/InferHub.Node/LocalApi/LocalBatchRunner.cs` | `src/InferHub.Coordinator/Services/CLAUDE.md` | where a request goes and how long it waits there: the warm tier, the slot wait, dispatch deadlines; a node asked for its catalogue, estimate and install; the audit trail — who asked, which model, which node answered; priority classes — background waits, essential runs; text jobs — a chat followed by id, by the caller, the node and the hub; node groups, the traffic history and the fleet page; a burst that waits its turn; a text job kept across a restart and asked in OpenAI's shape; text jobs on a solo node, with the hub's code; a file of requests in and a file of answers out — OpenAI's Batch API on the fleet; a batch kept across a restart, its answers and never its requests; an embedding that takes the door a chat takes — the client's limits, the wait for a full fleet, a second node; model aliases — a name a client asks for, answered by a model the fleet has; a busy model's weights copied to one more node whose owner agrees, and the copy removed when idle; batches on a solo node, with the hub's code; a model named for retrieval — an embedding, a reranker — checked against the key's list; ingestion, the vector routes and search under the client's limits; a query of the wrong length refused with a 400 everywhere; `name` and `name:latest` one model; the picture and video queue in class order, a blocked job stepped over; a long clip's segments placed like jobs, a lost node costing one segment; a lip sync cut the same way · phases 86, 89, 110, 120, 125, 126, 150, 152, 155, 157, 159, 161, 162, 167 (split out in phase 110), 171, 172, 173, 174, 183, 184, 185, 186, 190, 191 |
| `src/InferHub.Coordinator/Mcp/`, `src/InferHub.Coordinator/Users/`, `wwwroot/users.html`, `src/InferHub.Shared/Mcp/`, `src/InferHub.Node/LocalApi/LocalMcpEndpoints.cs` | `src/InferHub.Coordinator/Mcp/CLAUDE.md` | people with roles and their own keys — viewer, user, operator, admin and roles of your own, in the two key guards; the coordinator as an MCP server at `/mcp` — every model the caller may use, chat, embed, the fleet — and its own OAuth sign-in for claude.ai and ChatGPT connectors; every service — pictures, speech, video, retrieval, any tool — as tools, on a solo node too, and a stdio bridge; a long call's progress as a stream, and a cancel that stops it · phases 154, 165, 166 |
| `src/InferHub.Coordinator/Community/`, `src/InferHub.Shared/Community/`, `src/InferHub.Node/Community/` | `src/InferHub.Coordinator/Community/CLAUDE.md` | machines of people nobody here knows: a request reaches one only when its sender said so, an account that is a key, and the points an answer earns in a double-entry, hash-chained book; a door of their own for strangers' machines, and signed receipts that catch a rewritten book; points that buy compute — a token an account's key signs, held first and paid after, granted only by the operator; work checked — known answers and second opinions, earnings that wait, a failed check that takes them back; a batch or a document scattered, so that no account gets more than its share; names, addresses and numbers replaced by placeholders before a request leaves, and back in the answer; a signed statement of the whole book per period, a proof per account, and payouts written back · phases 175, 176, 177, 178, 179, 180, 182 |
| `src/InferHub.Node/` | `src/InferHub.Node/CLAUDE.md`; for `Resources/`, `src/InferHub.Node/Resources/CLAUDE.md` | backends and the upstream dialects a node can drive, the Ollama supervisor, solo mode, profiles, the Windows setup and self-update, jobs side by side, one model's slots · phases 36–39, 43, 53, 67, 101, 107, 108; `Resources/`: the owner's CPU/GPU ceiling, the card shared on demand and its budget in MiB · 82, 85–87, 187 |
| `src/InferHub.Node/Backends/`, `src/InferHub.Node/Fit/`, `src/InferHub.Shared/Fit/` | `src/InferHub.Node/Backends/CLAUDE.md` | colibri and its Brio, `Backend:Engines` — ollama, llama.cpp and colibri on one node, started and stopped by the hub — and the llama.cpp router: models pulled, loaded and unloaded from the hub, `/v1/llamacpp/*`, `/v1/rerank`; colibri's catalogue — many models, loaded on demand, picked from the hub; Hugging Face links downloaded by the node (GGUF for llama.cpp, converted for colibri); Strata — an install's sizes as a catalogue, installed from a link by its own setup; hard limits per runtime and the limits each engine is told; the slots each loaded model runs; will a model fit — a link and a context in, the engines that can run it with the arithmetic, the install with that context; the catalogue — trending and popular models from Hugging Face and Ollama's library, ordered by what fits; the same three asked by the hub on the owner's terms; a picture or video model from a link, answered by the recipes and written from one; a long context on the slot, in RAM and in slot files on disk, kept by use · phases 93, 94, 95, 96, 97, 98, 99, 102, 109, 111, 118, 119, 120, 121, 153 (split out in phase 95) |
| `src/InferHub.Node/Backends/Shards/`, `src/InferHub.Shared/Fit/GroupFit.cs`, `src/InferHub.Shared/Fit/ShardOffer.cs`, `src/InferHub.Shared/Fit/ShardSeed.cs`, `src/InferHub.Shared/Fit/ShardPlacement.cs`, `src/InferHub.Coordinator/Services/NodeShardRegistry.cs`, `src/InferHub.Coordinator/Services/ShardRelay.cs`, `src/InferHub.Coordinator/Services/ShardContribution.cs`, `deploy/lab/shards/` | `src/InferHub.Node/Backends/Shards/CLAUDE.md` | one model split by layers across several nodes: the group estimate and the shard lab; a node offering a slice of its memory to groups (`Node:Shards`) and the mTLS tunnel between them; a group the coordinator assembles, answering like any model, and surviving a member leaving; community groups across owners; the coordinator's relay for nodes with no direct path; the track's verification on published images; a 70B no node holds, and a load that says how far it is; a member that loads its layers from its own copy of the file; a group the coordinator places itself from the files, the offers and the round trips; a request that waits for its group and is sent again when a member vanished, and a member that takes its place back; a draft model on the head for a group far apart, measured past the 141 rule first; several requests at once, counted by the group's own engine; which node gave how much memory and how many tokens to groups, shown and never enforced; the whole of 142–148 verified again on published images, and a member that stops cleanly; a community group whose ends stay on the operator's own node, and the attack on the middle that rebuilt every token · phases 133, 134, 135, 136, 137, 138, 139, 140, 142, 143, 144, 145, 146, 147, 148, 149, 181 (split out in phase 142) |
| `src/InferHub.Node/Control/`, `src/InferHub.Node/LocalApi/LocalControlEndpoints.cs`, `src/InferHub.Node/Configuration/SealedMode.cs`, `src/InferHub.Node/Backends/SealedOllama.cs`, `src/InferHub.Node/Tools/SealedHuggingFace.cs`, `src/InferHub.Coordinator/Services/RelayCache.cs`, `src/InferHub.Coordinator/Services/RelaySupply.cs`, `src/InferHub.Coordinator/Services/SupplyJobs.cs`, `src/InferHub.Coordinator/Auth/NodeCertificateAuthority.cs`, `src/InferHub.Node/Identity/`, `src/InferHub.Node/Configuration/SealedNetwork.cs`, `src/InferHub.Coordinator/Endpoints/SiteEndpoints.cs`, `src/InferHub.Coordinator/Services/OrganisationPolicy.cs` | `src/InferHub.Node/Control/CLAUDE.md` | a node as its own unit: the control API (`/api/control`), sharing modes (always · idle · paused) and terms (hours, daily allowance, models kept for the owner), the private corpus, a node sealed to its network and the hub's relay it downloads through, the relay's cache, and the models and node releases it supplies — fetched once or imported offline, a sealed node updating from them; a certificate per node from its coordinator; firewall rules that match a sealed node and a check that it is sealed; the closed-site checklist and node plan; organisations and the grants between them; a sealed node's tool workers fetching their weights through the hub · phases 112, 113, 114, 116, 117, 122, 123, 124, 127, 128, 129, 130, 151, 163 |
| `desktop/` | `desktop/CLAUDE.md` | InferHub Desktop — attach to a node or run its own, its own release · phase 115 |
| `src/InferHub.Node/Tools/` | `src/InferHub.Node/Tools/CLAUDE.md` | the tool runtime, STT/TTS, the image and video catalogues, the VRAM budget and the licence gate · phases 41, 42, 48, 55–58, 70 (split out in phase 67) |
| `python/` | `python/CLAUDE.md` | the worker protocol, recipes, the diffusion worker; a worker run natively on Windows that answers its first request; a clip from a picture, a clip with sound, weights off the card by recipe; a clip restyled, edited under a mask or extended; a long clip planned, cut into segments and joined; a clip's mouth moved to a voice, with consent, marked as AI, sharpened if the owner asks · phases 49, 50, 55, 57, 58, 70, 164, 188, 189, 190, 191 |
| `tests/` | `tests/CLAUDE.md` | the four test projects and the testing discipline |
| `deploy/`, any Dockerfile | `deploy/CLAUDE.md` | the five images and the permissions trap; the shard engine measured against other engines · phase 141 |
| `plan/`, writing any plan | `plan/CLAUDE.md` | the brief format, the release checklist, the budget · phase 54 |

**A decision lives in exactly one of those files** and is pointed at from the others (52 D2).
`ContextContractTests` fails if one is lost, duplicated, or pointed at and missing.

## Design rules to preserve

These come from `plan/00-overview.md` and the way the code is shaped today. Treat them
as load-bearing:

1. **Pluggable backends stay backend-agnostic.** Anything Ollama-specific belongs in
   `Backends/OllamaBackend.cs` or behind `IInferenceBackend`. Do not let
   `OllamaClient` types leak into `Worker`, `CoordinatorConnection`, or the coordinator.
2. **Core stays host-agnostic.** `InferHub.Shared` is a plain class library and no ASP.NET types
   go in it, or in node *configuration*. **Amended in phase 37:** ASP.NET now appears in
   `InferHub.Node`, confined to `LocalApi/` and only when solo mode is on. What the rule was
   protecting survives — the shared contracts and the options classes are still plain — and rule 5
   survives with it, because `Microsoft.AspNetCore.App` is a `FrameworkReference`, not a package.
   If you find yourself putting an `IResult` or an `HttpContext` anywhere else on the node, stop.

   **Phase 38 tested the rule properly and it held.** The retrieval core moved into
   `InferHub.Shared` so a solo node runs the same code rather than a second copy — and a plain
   class library cannot see `ILogger` or `IOptions<T>` without taking two packages. It did not take
   them: [IVectorLog](src/InferHub.Shared/Vector/IVectorLog.cs) is the two-method logging seam each
   host adapts in three lines, and the pipelines take **plain options objects** while the
   `IValidateOptions<T>` validators stay per-host. `InferHub.Shared.csproj` is still an empty
   `<Project Sdk="Microsoft.NET.Sdk">`, and it must stay that way: the day it grows a
   `PackageReference` is the day "the shared library is free" stops being true.
3. **Build-free UI.** Static assets only. Reusing CSS variables across `status.html` and
   `console.html` is intentional.
4. **No persisted state, *except* the vector store.** Registry, affinity, audit log, and
   metrics are all in-memory; a coordinator restart still resets the fleet view. The
   one exception is the vector store, which now has **two providers** selected by
   `VectorStore:Provider` (`local` default, `postgres` since phase 20):
   - **`local`** — the phase-13 shape. Vector records persist to `VectorStore:DataDirectory`
     as a plain raw store (append-only ops log + periodic compacted snapshots), the in-memory
     index is rebuilt from it on startup, and (phase 15) assigned node replicas persist under
     `Vector:ReplicaDirectory`. The hub's raw store is authoritative; node replicas are derived.
   - **`postgres`** — an **external** durable store (PostgreSQL + pgvector). The coordinator
     holds **no** vector state on disk, and **node replication / self-healing are deliberately
     off** because Postgres is already the source of truth. Pushing a second derived copy onto
     the fleet would be a second write path and a second truth.

   The invariant that survives both: **one source of truth per deployment, and node replicas
   are only ever derived from it — never a second authority.** This is what phase 38 refuses to
   boot past: a node cannot run its own authoritative corpus (`LocalApi:Retrieval:Enabled`) while it
   is also meshed, because it would then hold a derived copy *and* an authority under the same
   collection names. See phase-38 D1 — that startup failure is this sentence, enforced.

   > **Phase 44 sharpened that sentence, and the sharper one is the invariant now: *one authority
   > per collection name, and the hub knows who it is.*** A node may hold an authoritative corpus
   > **only** where the hub assigned it and recorded the ownership
   > ([CollectionOwnership](src/InferHub.Coordinator/Vector/CollectionOwnership.cs)), which is what
   > lets replication and healing skip those names and a hub-side create of one be a `409`. The
   > phase-38 startup failure is unchanged — a node that sets `LocalApi:Retrieval:*` **by hand**
   > while meshed still refuses to boot. What changed is that "who owns this name" became a thing
   > the hub records rather than a thing it assumes. See phase-44 D1.
   Everything else stays in-memory;
   if you find yourself adding a database or on-disk format outside those directories/providers,
   stop and rethink. The default is `Enabled=false`, so deployments that don't opt in keep the
   original no-persistence contract unchanged.

   **Second recorded exception (phase 25): the usage ledger**, when `Usage:Persistence=postgres`.
   Deliberately its **own** connection string, not coupled to `VectorStore:Postgres` — a
   deployment may want durable usage without a Postgres vector store, or the reverse. The "one
   source of truth" rule is not violated because usage records are **append-only facts about work
   already done**, not a second copy of any live state. If the ledger ever starts being *read* to
   drive behaviour (routing, admission, anything), that reasoning has stopped being true and the
   design has drifted — stop. (Admission windows are fed in-memory by `UsageMeter`, never from
   the ledger.) Default is `none`: in-memory, reset on restart, like every other counter.

   **Fourth recorded exception (phase 56): image jobs**, when `Images:Jobs:Persistence=file`.
   Phase 47 held them in memory and set the condition for becoming an exception; phase 56 met it, and
   the paragraph that refused it is kept here because its argument is what bounds the feature:

   > *"The moment a result survives a restart, 'where are my pictures kept' stops having the answer
   > 'nowhere, for five minutes' and becomes a data-retention question somebody has to own."*

   So the answer is written down rather than avoided, and the exception is the narrowest one in this
   list. **`none` is the default** and is byte-identical to v3.23 — nothing is created, opened or
   listed. Under `file`: a finished job's record and bytes live under `Images:Jobs:DataDirectory` for
   `RetentionSeconds` **and not one second longer** — the window is applied *on load*, so restarting
   a hub is never a way to keep a picture longer than it allows. Read-once unlinks the file in the
   same operation it drops the bytes, so the API's promise and the disk's contents cannot disagree.
   And **nothing durable holds the request** — no prompt, no negative prompt, no uploaded picture, no
   mask (rule 7) — which is *why* an interrupted job comes back `failed` / `hub_restarted` and is
   never resumed rather than being re-dispatched. There is deliberately no `postgres`: image bytes
   are not row data. See phase 56 in `src/InferHub.Shared/CLAUDE.md`.

   This is still the rule's own test rather than a hole in it: what is stored is bounded, expiring,
   deletable by the caller reading it once, and off unless somebody turned it on.

   **Third recorded exception (phase 43): node profiles**, when `Fleet:Profiles:Persistence` is
   `file` or `postgres`. A profile that evaporates on hub restart is useless for the thing it was
   asked to do. The rule survives for phase-30 D2's reason: **a lost profile costs the fleet
   reverting to the operator-configured default on each box — never a wrong answer, and never a
   capability nobody granted**, because the node's own config remains the authority for what is
   *possible* and a profile is only a preference over it. See phase-43 D1/D3. Default is `none`.

   **Fifth recorded exception (phase 103): ChatGPT sessions.** A host that signs in to ChatGPT keeps its
   host id and its tokens (AES-GCM, owner-only) under `ChatGpt:DataDirectory` / `<Node:DataDirectory>/chatgpt`.
   Nothing is written until the ChatGPT panel or a sign-in asks; losing it costs a sign-in, never a wrong answer. See 103 D1/D7. **Sixth (phase 123): the relay cache**, `Relay:Cache:Enabled` (off): blobs by the sha256 their upstream named, bounded by `MaxGiB`/`KeepFreeGiB`; losing it costs a download, never a wrong answer. See 123 D4. **Seventh (phase 124): the relay's supply**, `Relay:Supply:Enabled` (off): models (and, since 151, node releases) an admin fetched or imported, by sha256 with the upstream's answers recorded; never evicted (under `Only` it is the fleet's source), removed by the admin; losing it costs a fetch or an import, never a wrong answer. See 124 D6. **Eighth (phase 125): the audit trail**, `Audit:Enabled` (off): one JSON line per audited request and node event, never content, in day files deleted after `RetentionDays`; losing it loses history, never an answer. See `src/InferHub.Coordinator/Services/CLAUDE.md` 125 D5. **Ninth (phase 127): node certificates**, `Identity:Enabled` (off): the coordinator's CA key and the record of the certificates it issued; losing it costs every node an enrollment, never a node let in. See `src/InferHub.Node/Control/CLAUDE.md` 127 D6. In a cluster (phase 131) it is not a file: it lives in the cluster's Postgres, so it is not this list's. See `src/InferHub.Coordinator/Cluster/CLAUDE.md` 131 D1. **Tenth (phase 152): node groups**, `Fleet:Groups:Persistence=file` (off): one `groups.json` of names over node ids and labels; membership is computed, never stored; losing it costs regrouping, never a wrong answer. See `src/InferHub.Coordinator/Services/CLAUDE.md` 152 D2. **Eleventh (phase 154): users**, `Users:Enabled` (off; then `Persistence=file` by default): `users.json` (ids, roles, key hashes) and `oauth.json` (registered clients, hashed refresh grants); losing it costs re-issuing keys and signing in again, never a request let in. See `src/InferHub.Coordinator/Mcp/CLAUDE.md` 154 D3. **Twelfth (phase 157): text jobs**, `Jobs:Persistence=file` (off): a job's record and a succeeded job's answer, kept `RetentionSeconds` (applied on load), never the request — an interrupted job comes back `hub_restarted`, not sent again; losing it costs a resubmit, never a wrong answer; since 159 a solo node keeps the same, with the same code; since 160 `postgres` keeps the same in a coordinator cluster's own database, and only there; since 162 `Batches:Persistence` (`file` | `postgres`, off) keeps a batch's record, each answer as it arrives and its output files on the same terms — never the input file, so a batch the restart caught ends `hub_restarted` with the answers it had; since 173 a solo node keeps `file` the same, with the same code. See `src/InferHub.Coordinator/Services/CLAUDE.md` 157 D1–D3, 159 D1, 162 D1–D4, and `src/InferHub.Coordinator/Cluster/CLAUDE.md` 160 D2. **Thirteenth (phase 175): the points book**, `Community:Enabled` (off; then `Persistence=file` by default): `points.jsonl`, counts per account, model and window, never a request and never who sent it (since 177 also grants and per-window spends, never a payer beside a node; holds are memory; since 178 so is an earning waiting for its check); unlike the others losing it costs something — what people earned — so it is append-only, a book that does not add up stops the start, and it is nobody's input to routing; since 176 the key that signs its receipts lives beside it; since 182 `statements.jsonl`, one signed statement per period, checked against the book on start. See `src/InferHub.Coordinator/Community/CLAUDE.md` 175 D4, 176 D5.
5. **No new heavy dependencies.** The dependency surface is deliberately minimal (ASP.NET Core,
   SignalR, OllamaClient on the node, xunit for tests). There are exactly **two** recorded
   exceptions, feature-scoped and inert unless the feature is on:
   - **`Npgsql` + `Pgvector`** (phase 20) back the `postgres` vector provider. No connection is
     opened unless `VectorStore:Enabled=true` **and** `VectorStore:Provider=postgres` (coordinator)
     or `LocalApi:Retrieval:Enabled=true` **and** `LocalApi:Retrieval:Provider=postgres` (node).
     **Amended in phase 71:** this pair is no longer coordinator-only. `PostgresVectorStore`,
     `PostgresSchema` and the bootstrap DDL sequence live in a new, separate project,
     `InferHub.Shared.Postgres` — referenced by both `InferHub.Coordinator` and `InferHub.Node`,
     each of which also keeps its own direct `PackageReference` (the coordinator needs
     `NpgsqlDataSource`/`NpgsqlConnection` at its own composition root; the node needs them to build
     its own `NpgsqlDataSource` in `RetrievalHost`). This is a **new** project rather than an
     addition to `InferHub.Shared` on purpose — see that project's csproj comment and
     `src/InferHub.Shared/CLAUDE.md`'s "Phase 71" note for why `InferHub.Shared.csproj` itself had to
     stay untouched.
   - **`PdfPig`** (phase 23) backs PDF text extraction. It lives behind `IPdfTextExtractor`, is
     referenced by exactly one file
     ([PdfTextExtractor.cs](src/InferHub.Coordinator/Ingestion/PdfTextExtractor.cs)), and no code
     path reaches it unless a PDF is actually uploaded. Hand-rolling a PDF text-layer parser is a
     bad use of a week; taking a second-rate dependency into `InferHub.Shared` would be worse.
     **Still coordinator-only** — a PDF upload to a solo/assigned node is still a 415 (phase-38 D5),
     unchanged by phase 71.

   Neither is in `InferHub.Shared` itself — that project's `.csproj` stays an empty
   `<Project Sdk=...>` — and the rule still holds for everything else. Add packages reluctantly, and
   record them here when you do.

   **The `qdrant` vector provider (phase 33) added *no* dependency, on purpose.** Qdrant's official
   client is gRPC and would drag `Grpc.Net.Client` + protobuf into the coordinator; its REST API is
   plain JSON, and the house already speaks HTTP-to-a-server by hand
   ([OpenAiUpstreamClient](src/InferHub.Shared/OpenAi/OpenAiUpstreamClient.cs)). So
   [QdrantClient](src/InferHub.Coordinator/Vector/Qdrant/QdrantClient.cs) is a hand-rolled
   `HttpClient` connector. A third vector backend, still zero new packages — considered the
   dependency and declined it. Do not "upgrade" it to the gRPC client.

   > **PyTorch is not an exception to this rule, and the reason is the whole of phase-41 D1.**
   > The v3.14–3.19 image track put `torch`, `diffusers`, `transformers` and `bitsandbytes` into a
   > container — several gigabytes of native code, the heaviest thing this project has ever shipped
   > — and **zero of it is a `PackageReference`**. It is a `pip install` in one Dockerfile, in the
   > same category as phase-39's `curl` of an Ollama tarball, and it is reachable only as a **child
   > process over a line protocol**. Nothing in any `.csproj` compiles against it, nothing in C#
   > imports it, and a node that never starts the diffusion tool never loads a byte of it.
   > `BundledNodeTests.NoProjectReferencesPythonAndTheSharedProjectIsStillEmpty` is what keeps that
   > true. **If a future phase wants an image library in C# — to decode a mask, to check a raster,
   > to make a thumbnail — that is a new dependency and it needs an argument here**, not a
   > convenience in an endpoint. Phase 50 wanted exactly that and did not take it (50 D2).

   **Six phases, five new container images' worth of capability, and still two packages.** Phases
   46–51 added text-to-image, an async job model, a seven-model catalogue with quantization, 360°
   panoramas, editing and a console for all of it, at **zero** new `PackageReference`s.
   `InferHub.Shared.csproj` is still an empty `<Project Sdk="Microsoft.NET.Sdk">`.

   **Phase 57 added a whole third modality on the same terms.** Video is `imageio-ffmpeg` in one
   Dockerfile — a static encoder binary inside a wheel — reached through the same child process over
   the same line protocol, and **zero** of it is a `PackageReference`. Nothing in any `.csproj`
   compiles against a codec and no C# anywhere decodes a frame.

   **Phase 81 (an OTLP push exporter) was the one item on the standing backlog explicitly flagged as
   needing a new dependency, and it did not take one.** The OpenTelemetry .NET SDK was considered and
   declined (see `src/InferHub.Coordinator/Observability/CLAUDE.md`, phase-81 D1) in favour of
   hand-rolled `HttpClient` POSTing OTLP's own JSON wire encoding — the Qdrant precedent applied to a
   fourth integration. Zero new packages.
6. **The node-facing *inference* job protocol is Ollama-shaped. Client-facing and upstream-facing
   dialects are translations at the boundary.**
   > **The word "inference" was added in phase 40, and it is a bounding, not a weakening.**
   > `InferenceJob` still carries Ollama JSON, always. What phase 40 settled is that work with no
   > Ollama shape to be — a transcription, a synthesis — travels as its own contract rather than as
   > an `InferenceJob.Kind` with a foreign body, which would have made this rule true of *some*
   > jobs and left every later reader to discover which. See phase-40 D3. `InferenceJob.RawJson` crossing SignalR and
   `InferenceChunk.ResponseJson` coming back are both Ollama JSON, always — that is the one
   shape the mesh's internals (dispatcher, router, affinity, retrieval) know. Request/response
   DTOs in `InferHub.Shared/Ollama/` track what real Ollama clients send; do not invent custom
   fields when Ollama already has one. Phase 21 added a second *client-facing* dialect and
   phase 22 a second *upstream-facing* one; both are translations at the edges, and neither
   changes what crosses the wire between coordinator and node.
7. **Conversations carry no content on the coordinator.** Clients re-send full history
   each turn; the coordinator stores only routing affinity keyed by either the
   `X-InferHub-Conversation` header or a hash of the opening message. **Phase 18
   inline retrieval preserves this**: the augmented request body is assembled
   in-flight inside the retrieval pipeline and forwarded to the node — nothing about
   the message or the retrieved context is retained on the coordinator.

   > **The rule has met three more kinds of content since, and each widened what "content" means
   > rather than what the rule permits.** Recorded here because a rule whose amendments live only
   > in their own phase sections is a rule the next reader will apply to the case it was written
   > for and no other.
   >
   > - **Audio is content** (phase-42 D5). A transcription request is a recording of somebody's
   >   voice and the answer is what they said. Nothing containing audio bytes or transcript text is
   >   logged at any level, and the line that *is* written carries the model, the duration and the
   >   outcome — **not the filename the caller chose**, which is metadata about somebody's day.
   > - **A prompt is content** (phase-46). A transcript is content because it is what somebody
   >   *said*; a prompt is content because it is what somebody *wanted*, and the picture is the
   >   answer — which makes an image request the most revealing thing a caller sends a fleet.
   >   Nothing logs one, on either host, at any level. What may be logged is the **recipe's trigger
   >   phrase** (phase-49 D2), because that is a constant of the model rather than the caller's
   >   words, and "why does this not look like a panorama" is otherwise undiagnosable.
   > - **An uploaded picture is content, and so is a mask** (phase-50). Both are held for the
   >   dispatch and dropped; both travel as `image` and `mask` rather than under the caller's own
   >   filename, for the phase-42 reason above.
   >
   > - **A video is content, and so is the frame nobody sees** (phase-57). The fourth kind, and the
   >   one where the temptation to keep an intermediate is strongest: a decoded first frame would
   >   make a lovely progress thumbnail, and it is a picture of what somebody asked for. Nothing
   >   decodes or writes one, the durable record still has no field a prompt could occupy (56 D3),
   >   and `VideoJobTests` asserts the prompt is absent from a real mesh's logs and ledger.
   >
   > - **"No temp file" was a claim about our code, not about the request** (phase-53, measured).
   >   `ReadFormAsync` spills a section over 64 KB to an `ASPNETCORE_*.tmp`, so a buffered upload
   >   does briefly touch the hub's disk. Streaming it through does not. See
   >   `src/InferHub.Shared/CLAUDE.md`.
   >
   > The mechanism is the same each time and is the thing to preserve: **count, never content**
   > (phase-25 D3). The usage path has gained five units — tokens, audio seconds, characters,
   > megapixel-steps, video seconds — and **no field that could hold a sample**, deliberately, because a field is
   > an invitation. `ImagePrivacyTests` and `AudioPrivacyTests` both run a real request through a
   > real mesh with a capturing logger at `Trace` and fail if a known phrase appears anywhere in
   > the log or the ledger.

## Phase 52 (context you can load a slice of) — also load-bearing

**D1 — The split axis is the directory tree, because that is what the loader keys on.** This file
was 2 984 lines and roughly 64 000 tokens, loaded in full into every session before a question was
asked; 88% of it was `### Phase NN` decision blocks. **Considered and rejected: splitting by phase**
(`docs/decisions/phase-46.md` plus an index) — it is the tidier archive and it saves nothing,
because a reader working on the node does not know which phase numbers touched the node and would
load the index, guess, then load three files. The loader picking the right file up *automatically*
is the whole mechanism; a split it cannot see is a filing system, not a context strategy.

**D2 — A decision has one home and is pointed at from the others. Copying is forbidden.** This is
phase-38 D2's argument applied to prose: two copies of a decision are two copies that drift, and the
day they disagree the reader believes whichever their working directory happened to load. A pointer
cannot rot into a contradiction — only into a broken link, which is tested.

**The seven rules below stay here, whole**, because they bind every area and because amendments
attach to them — phase 51 found rule 5 and rule 7 each missing one.

**D3 — Four test projects, and `Mesh` is what justifies the other three.** It holds everything that
opens a socket or spawns a process. **Considered and rejected: one project with xUnit traits** —
`--filter` still builds the whole assembly, still recompiles on any edit, and still puts two agents
in one `.csproj`. The trait is a label on a monolith; the project boundary is what splits the build.
**It does not buy build isolation** — `Common` references both hosts — and claiming otherwise would
be a design fighting itself.

**D4 — Nothing under `src/` changed, and that was the phase's own acceptance test.** A phase that
reorganises tests is perfect cover for "while I was in there", and the day something breaks the
bisect has twelve hundred moved tests *and* a hundred touched source lines in it.

**D5 — The context is tested, because a broken pointer is invisible.** `ContextContractTests` holds
a checked-in inventory of every decision block that existed before the split and asserts each still
exists **exactly once**, that every pointer resolves, that the index and the files agree in both
directions, and that no file has grown back past its budget — **400 lines here, 1100 for a scoped
one.** A budget is the only thing that stops this being undone one paragraph at a time, which is
exactly how this file reached 2 984: nobody ever added more than a section.

**D6 — The saving is measured, not asserted.** See the release notes for the numbers.

## Auth model (three independent token sets)

| Scope | Config key | Guards |
|---|---|---|
| Inference clients | `Auth:ApiKeys` (anonymous) / `Auth:Clients` (named, with limits and an optional `Collections` scope) | `/api/generate`, `/api/chat`, `/api/tags`, etc. |
| Admins | `Auth:AdminApiKeys` | Everything under `/api/admin/*` (incl. `/usage`, `/clients`), **and `/metrics`** unless `Metrics:OpenScrape=true`. |
| Node enrollment | `Auth:NodeEnrollmentSecret` | The SignalR hub handshake. |
| People (phase 154, `Users:Enabled`) | `/api/admin/users` — keys issued at runtime, kept hashed | As far as the user's role goes: `models`, `inference`, `admin.read`, `admin.write`, `users` — on both client scopes, the admin API and `/mcp`. An admin *user* may run models; an admin *key* still may not. See `src/InferHub.Coordinator/Mcp/CLAUDE.md` 154 D2. |

Tokens are hashed and compared with `CryptographicOperations.FixedTimeEquals` — keep that
pattern for any new key-checking middleware. The loopback exemption is shared (one
`RequireAuthForLoopback` flag covers both `Auth:ApiKeys` and `Auth:AdminApiKeys`).

`/health` is intentionally open so monitoring systems can poll it.

## Phase plans & release cadence

Each phase is one mini-release: implement, keep the phase's **test slice** green, bump `<Version>`, tag, release notes in `.claude/`, then the rest of the checklist in `plan/CLAUDE.md` — README, the static site, the blog post, FB and X, every phase without exception. Any test run that used Docker removes what it made (`tests/CLAUDE.md`).

`plan/00-overview.md` indexes every phase; a brief is `plan/phase-NN-*.md` and is written **the day
its phase starts** (54 D1). **When asked to start a phase, read its brief first.** When asked to
write one, read `plan/CLAUDE.md` — the format, the release checklist and the 250-line budget live
there, next to what they constrain. Only that file is in the repository; the briefs are local (54 D3).

## Code style

- Records for DTOs; minimal-API delegates over controllers; primary constructors are used (e.g., [NodeHub.cs](src/InferHub.Coordinator/Hubs/NodeHub.cs)).
- File-scoped namespaces. No `using` statements at file top inside endpoint mapping extensions — collocate them.
- Comments are rare and explain *why*, not *what*. Match the existing tone.
