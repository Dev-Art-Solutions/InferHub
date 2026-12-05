# InferHub.Node/Control — agent context

**Scope: `src/InferHub.Node/Control/`, `LocalApi/LocalControlEndpoints.cs`, `Configuration/NodeLocalSettings.cs`,
`Configuration/SealedMode.cs`, `Backends/SealedOllama.cs`, and the hub's `Services/RelayCache.cs`, `Services/RelaySupply*.cs`
and `Services/SupplyJobs.cs`.**
A node as a unit of its own: the control API a desktop app (or `curl`) drives, the owner's sharing modes, a
corpus the fleet never sees, and a node sealed to its network (122). **Started here in phase 112** rather than in `src/InferHub.Node/CLAUDE.md`, which was at
its 1100-line budget.

> **Read the root `CLAUDE.md` first**, then `src/InferHub.Node/CLAUDE.md` — phase 37 (solo mode: the local surface,
> loopback, no fake fleet), 38 D1 (one vector authority) and 101 (the settings file, a process that ends to be
> replaced) are the ground this stands on, and they stay there.

## Related context

- The app that drives this API: `desktop/CLAUDE.md` (phase 115)
- The engines and catalogues the control routes reach (95, 97, 99, 102, 111): `src/InferHub.Node/Backends/CLAUDE.md`
- The hub's half of sharing — `NodeRegistry.RecordSharing`, the routing skip: below, phase 113 D1

## Decisions recorded here

### Phase 112 (a node has a control API) — amends 37 D1

One surface, under `/api/control`: `status`, `activity`, `events` (SSE), `logs` (+ `logs/stream`), `settings`
(GET/PUT, + `settings/file`), `sharing`, `restart`, `models/{name}/pull|warm|unload` and DELETE,
`engines/{name}/start|stop`, `catalog/{colibri|strata}/{model}/load|unload`. The node keeps its two single-purpose
pages (`/api/admin/resource-limits`, `/engine-limits`) and gains no third: the UI is the app's (115).

**D1, load-bearing — never anonymous, loopback by default.** Every control route needs `Authorization: Bearer
<token>`, on loopback too: it rewrites what runs on the box. The token is `Control:Token` or, unset, generated once
into `<DataDirectory>/control.token` (owner-only on Unix) **at boot**, not on first use — the app on the same box
reads the file before it has ever called. Compared by hash with `FixedTimeEquals`. A non-loopback caller is refused
unless `Control:AllowRemote`, and then still needs the token. The routes exist only where the local API does;
`Control:Enabled=false` removes them. `LocalApiAuthMiddleware` skips `/api/control` — the token is its gate, and
*rejected:* reusing `LocalApi:ApiKeys` — a key that may spend GPU time is not a key that may rewrite the config.
A Windows service's token sits in `%ProgramData%\InferHub\Node`, readable by administrators only; the app asks for
it to be pasted rather than the file being widened.

**D2 — settings go to `node.local.json`, the last layer, and only keys on the list.** 82 D7's file. `PUT {set,
remove}` merges into it atomically (`.tmp` + rename, the previous kept as `.bak`) for keys in
[NodeSettingsSchema](NodeSettingsSchema.cs) only — each with a type, live or restart, secret or not — so a typo is a
400 naming it. Before writing, the merged configuration is bound and run through the node's own `IValidateOptions`;
a refused change leaves the file untouched and the 400 lists the failures. Secrets are write-only (masked on read).
**The file's path is per host** (`LocalSettingsFile`, registered in DI; `INFERHUB_NODE_LOCAL_SETTINGS` →
`Node:LocalSettingsFile` → beside the binaries) — a static path was the first draft and two hosts in one test process
wrote each other's file. The validation root is built over the file *stream* and disposed after use; calling `Load`
on it again re-read a consumed stream.

**D3 — a restart is an exit the supervisor understands, offered only when one is there.** `POST /restart` drains
running work (bounded by `Control:DrainTimeout`) and ends with exit code **75**. `status.restart` says what will
start it again: `INFERHUB_SUPERVISOR` (the desktop app sets `desktop`), systemd's `INVOCATION_ID`, a container
(stated as an assumption about its restart policy), the Windows service (its own `ServiceRestarter`: SCM recovery,
configured by the setup's `sc failure`). On a bare console it is a 409 with the sentence; `?force=true` overrides.
*Rejected:* the node re-executing itself — it would escape the service manager and the Job Object the supervisor
holds (95 D3). **The code must survive the stop:** found live, the first restart from the app took 79 s and exited
with a crash code — the SSE streams held the host open and a hosted service threw `TaskCanceled` on its way out. The
streams are linked to `ApplicationStopping`, and `End()` forces `Environment.Exit(75)` on `ApplicationStopped`, with
a 45 s fallback. After the fix: 8 s, no exceptions.

**D4 — activity is counted where both paths meet, and carries no content.** [NodeActivity](NodeActivity.cs) is told
by the two executors every job passes (`InferenceExecutor`, `ToolExecutor`); the source is an `AsyncLocal` the mesh
connection sets in `RunOffDispatch` (`NodeActivity.FromMesh()`), so a local request and a hub job are told apart
without either path knowing the other. Rule 7: kind, model (the body's top-level `model` only), source, timing,
outcome — never a prompt, never a file name.

**D5 — the log is the node's own, in memory.** [NodeLogRing](NodeLogRing.cs), an `ILoggerProvider` ring of
`Control:LogLines` (2000). `System.Net.Http.HttpClient` and `Microsoft.AspNetCore` below Warning are left out — the
app's own 3 s poll otherwise filled the ring with its own requests.

**D6 — model and engine commands run here exactly as the hub runs them (amends 37 D1).** 37 D1 kept model
management hub-driven ("`ollama pull` in the terminal you are already at"). A node with no hub and no terminal has
neither, so the control routes call the same `ModelCommandExecutor`, `IEngineControl` and catalogue controls the
hub's commands reach — one implementation, two callers. On a meshed node a hub profile's pins still win (43 D1).

### Phase 113 (the owner's machine comes first: always · idle · paused)

`Node:Sharing:Mode` (`always` default, `idle`, `paused`) and `Node:Sharing:IdleSeconds`, both live.
[NodeSharing](NodeSharing.cs) recomputes `Paused` from the mode and, in `idle`, from local activity: it pauses
*before* the first local job runs (`NodeActivity.Begin` raises `Changed` ahead of the work) and resumes
`IdleSeconds` after the last one ends.

**D1, load-bearing — paused means "send me nothing new", said by the node, held by the hub.** The node stays
connected — models discoverable, limits visible — and reports `ReportSharingState(NodeSharingState)` at
registration and on every change. The hub's `NodeRegistry.RecordSharing` stores it on the entry and
`FindNodesWithModel` skips a paused node in the same branch as `ResourceThrottled`; `/api/status` shows it. A hub
older than 3.76 has no such method: the node logs that once, `HubHoldsSharing` goes false, `status.sharing.held` is
false and the app says the coordinator cannot hold a pause — never silently "paused" when it is not. *Rejected:* disconnecting — a reconnect
storm each time the owner opens a chat, and the fleet loses sight of the node's models.

**D2 — a job that raced the report runs (amends the brief).** The brief had the node refuse a mesh job that arrives
while paused. Not built: the window is one hub round-trip, the hub already stops routing on the report, and a
refusal there would turn an owner's pause into a failed request for a stranger. What is not established: an old
hub keeps sending work, and this node takes it — said in the status, above.

**D3 — in-flight work finishes; only new work waits.** Pausing never cancels a running mesh job; the status counts
local and network jobs apart (`status.jobs.local`, `.network`).


### Phase 116 (the owner's terms: sharing hours and a daily allowance)

`Node:Sharing:Hours` (lines, [SharingHours](SharingHours.cs)), `Node:Sharing:TimeZone`,
`Node:Sharing:DailyNetworkMinutes` — all live, all applied by `NodeSharing.Recompute` after `paused` and `idle`'s
local checks, in that order: the reason names the first that holds, `ResumesAtUtc` when it lifts.

**D1, load-bearing — the terms are more reasons for 113's pause, nothing else.** No new wire method, no new hub
state: a closed window or a spent allowance is `Paused=true` with a reason and `NodeSharingState.ResumesAtUtc`
(an appended, nullable field — a 3.76 hub ignores it and still holds the pause). Every routing path, the status
and the console pill read the one flag.

**D2 — a window belongs to the day it starts on; touching windows merge.** `fri 22:00-06:00` is Friday night; an
end at or before the start crosses midnight, `24:00` is midnight at the end. `IsOpen` builds the occurrences from
yesterday to eight days ahead in the owner's zone, merges overlapping and touching spans, and answers open/closed
plus the next change (null: no change within the week — `daily all day`). A start in a spring-forward gap opens
at the first minute the clock shows. Lines that do not parse fail startup and are a 400 from the control API.

**D3 — the allowance stops new work, never running work.** Network seconds today = finished mesh jobs (today's part
of each) + the running ones so far; per job, so two at once spend twice as fast; local work never counts. A timer
looks again when the running jobs would spend what is left, at midnight, and at the next window edge.

**D4 — a restart is not a second day.** Each finished mesh job writes `{day, seconds}` to
`<DataDirectory>/sharing-usage.json` (only while an allowance is set); a node starting on the same day reads it.
A job cut short by a stop or a crash is not counted — the error is in the network's favour by minutes, never in a
fresh allowance.

### Phase 117 (models kept for the owner's machine)

`Node:Sharing:Models` — `{Include, Exclude}`, `ModelFilterOptions` like `Node:Models`, live. `NodeSharing.Shared`
narrows a model list; `SharedModelsChanged` fires when the lists' contents change (normalised, so a re-save of the
same names or another term changing fires nothing).

**D1, load-bearing — a kept model is absent from the network, not paused.** The one place it acts is
`CoordinatorConnection.ReportModelsAsync`: `Node:Models` first (what the node serves), then `Shared` (what the
network is told). Not reported → no hub of any version routes to it, lists it or names it under a capability
(`BackendCapabilities.Declare` reads the narrowed list). A *kind* stays declared while any shared model is
served under it — an Ollama node keeping its only embedding model still declares `embed` over its chat models, as
Ollama itself would answer (found live; the first draft claimed the kind was withdrawn). No wire
field, no hub change — 114 D1's private corpus applied to a model. *Rejected:* a per-model flag on the report for
the hub to skip — an old hub would route straight through it, and the console would show models nobody may use.

**D2 — the change reaches the hub at once.** `SharedModelsChanged` → the same re-report a recovered backend sends
(`OnBackendRecovered`). A job that raced the report runs, as 113 D2: the window is one round-trip.

**D3 — the local side never sees the list.** The local API, `/api/control/models` and `/status` list every model;
the control API adds `shared` per model (left out for one `Node:Models` leaves out — found live, it read `true`) and
`sharing.models` (both lists). `PUT /api/control/sharing {models:{include,
exclude}}` — a list left out keeps its value, `[]` clears it, `{}` is a 400; a name in both lists fails startup and
the PUT. The two lists live under one key so the file never holds half a change.

**Not covered:** a hub profile can still pin a kept catalogue model (it loads; the network still cannot route to it),
and tool/image recipes are not models — `Tools:Allowed` and the profile decide those.
### Phase 114 (a private corpus on a meshed node) — amends 38 D1

**D1, load-bearing — private is a store of its own, reachable only through the local API.** 38 D1's sentence with
two words added: *one authority per collection name **per store**, and the hub knows who it is for every store it can
see.* `LocalApi:Retrieval:Private=true` lets local retrieval run on a meshed node; its store lives under its own
`DataDirectory`, the local API's routes read and write only it, and the hub never learns it exists — no corpus
report (`ReportCorpusState` is skipped), no replica, no ownership row. `RetrievalHost` refuses to start a corpus from
a non-local source while private, `ReplicationEnabled` requires `!Private`, and `NodeProfileApplier` refuses a hub
profile's retrieval section. So 38 D1's three failures cannot happen: invisible to the fleet *by intent*, a name in
both places is two collections no single request reads together, and replication writes only the replica directory.

**D2 — it must be asked for, and its directory must be its own.** Without `Private`, a meshed node with local
retrieval still refuses to boot, exactly as before. The validator refuses a private `DataDirectory` equal to, inside
or containing `Vector:ReplicaDirectory`, naming both keys (`Overlaps`).

### Phase 118 (two more routes: `/fit`, `/fit/install`)

`POST /api/control/fit {link, context}` and `POST /api/control/fit/install {link, engine, variant, context, force}`
live in `LocalApi/LocalControlEndpoints.Fit.cs`, behind 112 D1's token like every route here; the install is 112 D6's
model command with an engine and `ModelCommand.Context`. The decisions are in `src/InferHub.Node/Backends/CLAUDE.md`
(Phase 118).

### Phase 122 (a sealed node) — `Node:Sealed`, the hub's `Relay`

One setting that makes a node reach nothing outside its own network but its coordinator. What it would have fetched
— a Hugging Face file, an Ollama pull, the 119 catalogue, the 118 estimate's registry reads — it asks the hub for, at
`{hub}/node/relay/{hf|ollama-registry|ollama-library}/{path}` with its enrollment secret
([NodeRelayEndpoints](../../InferHub.Coordinator/Services/NodeRelayEndpoints.cs), `Relay:Enabled`, off by default).

**D1 — local is an address you can see is not the internet.** Loopback, RFC 1918, link-local, 100.64/10 (a Tailscale
mesh), fc00::/7, a single-label name (a container, a LAN host) and `.local`/`.lan`/`.internal`/`.home.arpa`. A dotted
public name is outside even if it resolves to 10.x today: the setting is a promise about tomorrow too. *Rejected:*
resolving the name at boot — it answers for the moment of the check and costs a DNS query to the outside.

**D2, load-bearing — refuse to start, and name every door at once.** [SealedModeValidator](../Configuration/SealedMode.cs)
reads configuration (38 D1's cycle) and fails boot with one sentence per door: a `chatgpt`/vendor engine or one at a
public `BaseUrl`, an Ollama outside the network, `LocalApi:Urls` on a wildcard or a public address (its own public
API — loopback or one private address is fine), a corpus elsewhere, `HuggingFace:Enabled` with no hub and no local
mirror, `Ollama:Supervisor:AutoInstall`, `Update:Check|Auto|AllowFromHub` from GitHub, `Tools:AllowModelDownload` with no hub (since 163; with one it
goes through the relay), any `CloudMedia` provider. All of them, so it is fixed in one edit, not one restart per key. *Rejected:* quietly
switching those features off — a node that "starts fine" and then cannot do what its config says is 37 D8's silent
failure.

**D3 — the relay knows three upstreams by name, follows redirects itself and streams.** A URL in the request would make
the hub an open proxy with its address on it. A Hugging Face resolve and a registry blob both redirect to a signed CDN
URL; handing that back would send the node to the CDN, so the hub follows (and .NET drops `Authorization` on the way —
the node's own HF token reaches Hugging Face, never the CDN). `Range` passes through: Ollama asks for a blob in parts.
A path cannot move the host (`Target` checks scheme and authority). Logged per request with the path, never the query.

**D4 — a floor under all of it: every factory client of a sealed node passes `SealedEgressHandler`.** Registered with
`ConfigureHttpClientDefaults`; anything to a non-local host that is not the coordinator throws before a socket opens,
and a request to the relay gets the secret. The boot check covers the keys; this covers a code path nobody listed.
**Not covered:** a redirect followed *inside* a primary handler from a local server to the outside, and the SignalR
connection (it is the coordinator). The Ollama child inherits `OLLAMA_NO_CLOUD=1`, `HF_HUB_OFFLINE=1`
and `TRANSFORMERS_OFFLINE=1`, set on the node's own process at composition. **A tool worker does not** — 41 D3 clears
its environment — and never did; what kept it home was `INFERHUB_ALLOW_MODEL_DOWNLOAD=0`. Since 163 see below.

**D5 — an Ollama's cloud is not this node's.** Ollama 0.40 lists a cloud model with `remote_host` and says on
`/api/status` whether its cloud is off. Sealed, the listing is read raw, cloud models are not reported and a request
for one is refused before Ollama sees it (a `…cloud` tag not yet pulled too). An Ollama this node did not start (a
service, the desktop app) does not inherit `OLLAMA_NO_CLOUD`; the node logs an error once naming the variable.

**D6 — an Ollama pull is still Ollama's, through a registry on loopback.** [SealedOllama](../Backends/SealedOllama.cs)
opens a one-pull registry on 127.0.0.1 (plain sockets: `HttpListener` needs an http.sys reservation, Kestrel stays in
`LocalApi/` by rule 2), pulls `127.0.0.1:port/ns/model:tag` with `insecure`, copies it to the asked name and deletes
the loopback one — the blobs are shared, the copy is a manifest. **Found by running it:** a blob GET must redirect to a
*different host*, or Ollama follows it and fails "no Location header"; the redirect goes to `localhost`, so there is an
IPv6 listener too (Windows dials `localhost` as `::1` only). *Rejected:* assembling the model from blobs via
`/api/create` — a second implementation of Ollama's manifest, wrong the day a layer type ships. Only the default
registry (`hf.co/…` names are refused), and only an Ollama on this machine's loopback.

**D7 — what downloads by itself is refused, not relayed.** A llama.cpp router pull (llama-server fetches from Hugging
Face itself) and a Strata install (its setup does) end in one terminal frame naming the way that works: a GGUF as a
Hugging Face link, which the store downloads through the relay. The hub logs a warning when a sealed node registers
and its relay is off; the console shows a neutral `sealed` pill (`sealed` on `/api/status` and `/api/admin/nodes`).

### Phase 123 (the hub keeps what it relayed) — `Relay:Cache`

[RelayCache](../../InferHub.Coordinator/Services/RelayCache.cs) beside the relay: blobs under
`<Relay:Cache:DataDirectory>/blobs/<sha256>`, written to `partial/` first. Nothing on the node changed — a 3.82 node gets
it the day its hub turns it on. Why: after 122 every byte a sealed node fetches crosses the hub, and crosses again for
the next node; a fleet behind a slow uplink is exactly the fleet that sealed its nodes.

**D1, load-bearing — the upstream is asked every time; the cache replaces only the body, keyed by the sha256 the
upstream named.** The relay's client no longer follows redirects itself (`AllowAutoRedirect=false`, `FollowAsync` by
hand, dropping `Authorization` off the first host as .NET did — 122 D3 holds). The first hop is the upstream's: a
registry blob is addressed by its digest in the path, a Hugging Face resolve names its LFS file in `X-Linked-Etag`
(checked live on Xet storage, 2026-10-30). A hit needs a 2xx/3xx first hop, so a gated repo still refuses a node
without access, and `main` still resolves today. *Rejected:* keying by URL — a `main` that moved serves yesterday's
file, and one node's token would open a gated file for every other node. *Rejected:* skipping the first hop for a
digest-addressed blob — the cheapest request in the pull is the one that carries the access decision.

**D2 — hashed while written, kept only on a match.** `RelayFill` hashes every byte; a whole blob whose hash differs is
deleted and counted (`discarded`), a partial one simply deleted. The node's own bytes are relayed as before either way —
98's sha256 check and Ollama's digest check are what refuse a bad download; the hub only declines to keep it. A
restart deletes `partial/` and indexes `blobs/` by name without re-hashing: a blob got there only after a match.

**D3 — a whole GET is kept as it passes; a ranged miss is relayed as before and the hub fetches the whole blob once,
beside it.** Ollama asks for a blob in parts (found again live: a 206 for every layer, even one of 89 bytes), so keeping only
what passed would keep nothing. `FillInBackground` repeats the whole GET from the first hop (a signed CDN URL may
expire); one fill per digest at a time, a second node's parts in the meantime pass through. The hub's uplink carries a
first pull twice — once for the node, once for itself. *Rejected:* making the first node wait for the whole blob before
its first range — a 20 GB wait before byte one of a request that asked for 100 MB.

**D4 — rule 4's sixth exception: off by default, bounded, and losing it costs a download.** `Relay:Cache:Enabled`
false; `MaxGiB` (200) evicts least recently served (the file's write time is touched on a hit, so the order survives a
restart); a blob that would leave less than `KeepFreeGiB` (20) free, or bigger than the cache, or of unknown length, is
not kept (`skipped`). Not content in rule 7's sense — public model weights by hash — but a gated repo's weights are the
gate's owner's, which is why D1 asks the gate every time.

**D5 — visible where the relay already is.** `X-InferHub-Relay-Cache: hit|miss` on a cacheable blob, absent otherwise;
`relay.cache` on `/api/status` and `inferhub_relay_cache_*` on `/metrics`, absent unless the cache is on (28 D5). Logged
per kept, evicted and discarded blob by a 12-character digest prefix. HEAD is always relayed live.

Tests: `RelayCacheTests` (Coordinator — digests, keep/discard/abandon, single flight, eviction order, a restart),
`RelayCacheMeshTests` (Mesh — a gated HF file kept as it passes then served while the first hop is still asked and the
CDN is not; a refused first hop over a held blob; an Ollama blob in parts fetched whole once; corrupt bytes; off).

### Phase 124 (models supplied through the coordinator) — `Relay:Supply`

[RelaySupply](../../InferHub.Coordinator/Services/RelaySupply.cs) beside the relay and its cache: `blobs/<sha256>`,
`models/<id>.json`, `partial/`. [SupplyJobs](../../InferHub.Coordinator/Services/SupplyJobs.cs) fills it — `POST
/api/admin/supply {ollama | huggingFace, revision, include}` fetches, `POST /api/admin/supply/import {path, name}` imports
— and the console has a panel for both while `relay.supply` is on `/api/status`. Why: after 123 the hub keeps what it
relayed, but it is still a relay — a model is fetched at the moment a node needs it, and a hub with no internet has
nothing to relay. An air-gapped site could not run model management at all.

**D1, load-bearing — a supplied model is the admin's decision, so the relay answers it without asking the upstream.**
The opposite of 123 D1, and the reason it is a separate set rather than a cache setting: what decides access is the
admin who fetched it (with the hub's own `HuggingFaceToken` for a gated repo), and what `main` means is what it meant
that day. Checked before the cache and before `Target`, after `Relay:Enabled` — supply without the relay reaches no node.
*Rejected:* a "never ask" switch on the cache — it would serve a gated file to every node because one node had access,
which is the hole 123 D1 closed. *Rejected:* the node fetching from a hub-side model store by a new route — every
sealed path (98's store, 118, the loopback registry) already speaks Hugging Face and the registry through the relay, so
the hub answering those paths is zero node change and a 3.82 node gets it.

**D2 — every byte is checked before it is supplied; a model is whole or not supplied.** An Ollama blob against its
digest (and the manifest against `Docker-Content-Digest` where the registry names it), a Hugging Face LFS file against
its sha256, a small file against its git oid (`sha1("blob {size}\0" + bytes)`), sizes always. Written to `partial/`,
moved in only on a match, deleted otherwise; the job fails naming the file. `Save` refuses a record with a blob missing,
and a restart skips one whose blob has gone (logged, the record kept for the admin to fetch again).

**D3 — the upstream's answers are recorded, not re-derived.** The manifest's bytes as a blob (served with its media
type and digest), the commit the revision pinned, the files with their sha256, the model info 118 reads. The relay
replays them on the paths a node asks: `v2/{ns}/{model}/manifests/{tag|digest}` and `/blobs/`, `api/models/{repo}`
(+`/revision/{rev}`) — the stored info with `sha` set to the commit — `api/models/{repo}/tree/{rev}` and
`{repo}/resolve/{rev}/{file}`, `rev` being the name or the commit. The tree lists **every** file with its sha256 as
`lfs.oid`, so 98's check covers a small file too. A blob is answered only under a repo whose record names it. A tag
does not move: fetching again replaces the record and deletes blobs nothing else needs.

**D4 — `Only` closes the last door: what is not supplied is a 404 naming the key, never a fetch.**
`X-InferHub-Relay-Supply: not-supplied` on it; the node's Hugging Face client and the loopback registry read that
header and end the pull with the hub's sentence rather than Ollama's "file does not exist". The admin's own fetch still
reaches the upstreams — which may be a mirror beside the hub (`Relay:HuggingFace`/`OllamaRegistry`, 122). The 119
catalogue and the library pages are not models; under `Only` a sealed node's browse fails, and `GET /api/admin/supply`
is the list. *Rejected:* `Only` falling through to the cache — that is a fetch.

**D5 — an offline import reads what the internet side already produces, and only under `ImportDirectory`.** Three
layouts, detected: an Ollama models dir (`manifests/registry.ollama.ai/…`, and `manifests-v2/ollama.com/…` — **found on
this box**: Ollama 0.40 writes a new pull there, the same manifest), a Hugging Face cache (`models--owner--repo`, `refs/`
→ commit, `snapshots/<commit>/`; a file whose cache blob is named by a sha256 must match it), and another hub's supply
dir (records re-hashed blob by blob). Copied, never moved — the disk is somebody's. The request's path is relative;
`..`, a rooted path or a drive is a 400: an admin key is not a shell on the hub host. *Rejected:* an export endpoint —
the supply dir is already the bundle. *Rejected:* an upload route — a 20 GB multipart body through Kestrel, when the
disk is already on the machine.

**D6 — rule 4's seventh exception: off by default, never evicted, removed by the admin.** `Relay:Supply:Enabled` false:
no directory, no header, no status field, no series, and `/api/admin/supply` says it is off (404). Unlike 123 D4 there
is no `MaxGiB` — evicting a supplied model under `Only` would take it off the fleet; `KeepFreeGiB` (20) refuses a fetch
or an import before its first byte instead. `DELETE /api/admin/supply/{id}` removes one. Jobs are in memory (a restart
forgets jobs, never models). Visible: `X-InferHub-Relay-Supply: supplied`, `relay.supply` on `/api/status` (models, bytes,
only, served, servedBytes, refused, running), `inferhub_relay_supply_*` on `/metrics`; the relay's log says `from the
supply` per request.

Tests: `RelaySupplyTests` (Coordinator — names, globs, the import root, lookup per path, whole-or-nothing, a restart,
orphan blobs, off), `RelaySupplyMeshTests` (Mesh — fetched from a fake registry and Hugging Face behind a counting CDN,
then served with the upstream stopped, pulled by the node's own `HuggingFaceClient`; `Only` refusing with the upstream
untouched; corrupt bytes never supplied; an Ollama dir in both layouts and a Hugging Face cache imported; off).

## Phase 127 (a certificate per node, issued by its coordinator, instead of one shared secret)

Hub: `src/InferHub.Coordinator/Auth/NodeCertificateAuthority.cs` (`Identity:` options + validator, the CA, tokens, issue /
renew / revoke, the proof check), `NodeIdentityEndpoints.cs` (`/api/admin/identity…`, `/node/identity/enroll|renew`),
`NodeAuthFilter` (checks a proof before the secret), `NodeHub.Register` (the certificate's node id must be the one
registered). Node: `src/InferHub.Node/Identity/NodeCredential.cs` (key, certificate, enroll, renew, proofs) and the hooks in
`CoordinatorConnection.BuildConnection` / `ConnectUntilSuccessfulAsync` and `SealedEgressHandler`. Shared: `Contracts/NodeProof.cs`.

**D1 — The coordinator is a CA for its own nodes, and a node's key never leaves it.** ECDSA P-256 CA created on first use
in `Identity:DataDirectory` (`ca.key` PKCS#8 PEM + `ca.crt`, owner-only on Linux). The node makes its own P-256 key and sends
only the SubjectPublicKeyInfo; the certificate is CN=node id, client-auth EKU, `CertificateDays` (90). **Considered and
rejected: mutual TLS on the wire** — it needs TLS end to end at the hub, breaks behind every TLS-terminating proxy and
tunnel a node's owner already uses, and .NET's SignalR client would need a client certificate store per platform. A signed
proof in headers gives the same "this key, this node, now" over any transport; the certificate is standard X.509 so it can
move to mTLS later without re-enrolling.

**D2 — One-time tokens, one certificate per node.** `POST /api/admin/identity/tokens` returns a token once (only its SHA-256
is kept), valid `TokenMinutes`; enrolling spends it. Enrolling again for the same node id revokes the previous certificate as
superseded; renewal (`/node/identity/renew`, proved with the current certificate, after two thirds of its life, at connect
time) does the same as renewed. `NodeHub.Register` refuses a connection whose certificate names another node id.

**D3, load-bearing — the check.** Four headers (`NodeProof`): the certificate (DER b64), a signature over
`inferhub-node-proof\n{nodeId}\n{unix}\n{nonce}`, the time, the nonce. The hub accepts it only if the certificate is one it
**recorded** (SHA-256 thumbprint in `issued.json` — the record is the authority, the CA signature makes it readable by any
tool), not revoked, not expired; the time within `ClockSkewSeconds` (300); the signature by the certificate's key over the
**recorded** node id; and the nonce new (kept per node id, swept past 2× the window). The nonce is recorded last, so a bad
signature cannot burn one a real node is about to use. The node signs a fresh proof per request: the WebSocket upgrade (the
request `GetHttpContext()` returns, the one the hub checks) through `WebSocketConfiguration`, the negotiate through
`NodeProofHandler`, each relay request through `SealedEgressHandler` — so SignalR's automatic reconnect never replays one.

**D4 — A presented certificate is decided on its own; `Require` closes the secret.** If a certificate is presented and fails,
the request is refused even when the shared secret beside it is right — so a revoked node that still has the secret in its
config does not get back in by sending both. It can still drop the certificate and send only the secret unless
`Identity:Require=true`, which refuses every node without one. `Require` without `Enabled` fails startup.

**D5 — Revocation is immediate.** `POST /api/admin/identity/nodes/{id}/revoke` marks every certificate of that node id and
aborts its live connection (`INodeConnectionTracker.Abort`); its reconnects are refused from then on. There is no CRL or
OCSP: the hub that issued is the only party that checks.

**D6 — Rule 4's ninth exception.** Off by default; when off the filter is the 3.86 secret check, no directory, no status
key, no series, every route 404 naming the key. The directory holds the CA key and the record; losing it costs every node
an enrollment, never a node let in. Each coordinator of an HA pair has its own CA — **not shared**: a node enrolled with
one is refused by the other (named, not solved; share the directory read-write between them at your own risk).

Tests: `NodeIdentityTests` (Coordinator — token spent/expired, replay, clock skew, a foreign key, a self-signed lookalike,
another node's id, superseded/revoked/expired by name, renewal, restart, the filter under Require and the no-fallback rule,
the scrape), `NodeIdentityMeshTests` (real SignalR + HTTP: enroll with a token and run a job; an aborted connection comes
back with a fresh proof; revoke drops it and keeps it out; the secret alone refused under Require; accepted without it).

## Phase 128 (network rules that match a sealed node, and a check that the machine itself is sealed)

`src/InferHub.Node/Configuration/SealedNetwork.cs` (`Node:Egress:` options, `EgressCheck`, `SealedFirewall`, the `firewall`
verb), `LocalApi/LocalControlEndpoints.cs` (`/api/control/egress`, `/egress/check`, `/firewall`), `CoordinatorConnection`
(`ReportEgressState` on registration and after each check). Hub: `Services/NodeEgressRegistry.cs`, `NodeHub.ReportEgressState`,
`nodes[].egress` on `/api/status`, `inferhub_node_egress_open{node}`. Shared: `Contracts/NodeEgressState.cs`.

**D1, load-bearing — the check is below InferHub's own code.** 122's `SealedEgressHandler` stops InferHub's HTTP clients; it
says nothing about the operating system, which lets every other program — and an engine's own downloader — out. So a sealed
node tries a bare TCP connect (no byte sent) to `Node:Egress:Probes` (default `1.1.1.1:443`, `8.8.8.8:443`, `9.9.9.9:443`) at
start and every `CheckMinutes` (15): a probe that connects is an open door. **IP literals only** — a name would need DNS, and
the resolver the rules allow would make a closed machine look open; a name in the list is never probed. Empty list: off.
Registered only under `Node:Sealed`; a node that is not sealed probes nothing and reports nothing.

**D2 — The rules are generated from the node's own config.** `InferHub.Node firewall [powershell|nftables] [--no-dns]` (and
`GET /api/control/firewall?format=&dns=`) resolves every coordinator endpoint now and prints: allow TCP to those addresses and
ports, optionally DNS (to the system resolvers on Windows; port 53 on nftables, with a note to narrow it), loopback and
replies kept, everything else dropped (`DefaultOutboundAction Block` / `policy drop`), with the undo line in the header. A
host that does not resolve is a comment saying so, never a silently missing rule. **The nftables text is LF always** — on
Windows `AppendLine` wrote CRLF and `nft -c` rejected every line ("unexpected junk"); found by checking the generated file.

**D3 — Printed, never applied.** The rules change the whole machine's network (Windows Defender Firewall applies block
rules before allow rules, so they cannot be scoped to InferHub's processes without blocking everything for them anyway);
that is its owner's decision, and an InferHub that rewrote a firewall would be one bug away from cutting a box off.
**Considered and rejected: applying them from the installer** — named as a later step, behind its own explicit question.

**D4 — The hub is told, and only told.** `ReportEgressState` lands in `NodeEgressRegistry` under the node id the connection
registered as (never the report's); an open door is logged once per change, shown on `/api/status` and counted on
`/metrics`. The hub does not refuse the node: it is still the operator's machine, and refusing work would punish the fleet
for a fact it can do nothing about. A hub older than 3.88 has no such method; the node's log and control API still say it.

Tests: `SealedNetworkTests` (Node — a probe that connects and one refused, names never probed, the verdict, the event, both
rule formats, IPv6, an unresolved host, no CR in nftables, the verb), `EgressCheckMeshTests` (real SignalR: the check reaches
the hub on registration and a later check replaces it; the scrape).

## Phase 129 (a closed site, checked and planned from one place)

`src/InferHub.Coordinator/Endpoints/SiteEndpoints.cs` (`GET /api/admin/site`, `POST /api/admin/site/nodes`), the page
`wwwroot/site.html`, the Windows setup's `/EnrollmentToken=` and `/Sealed=` (`deploy/windows/installer/InferHubNode.iss`),
and the `firewall` verb on `InferHub.Node.Service.exe` (it had only reached the console host in 128).

**D1 — The checklist reads what is configured and what the fleet reported; it changes nothing.** Eight required lines (an
admin key; `Identity:Enabled` and `Require`; `Relay:Enabled`; no cloud provider and no `Fallback:`; every connected node
sealed, holding an active certificate, and its own egress check closed) and four recommended (supply `Only`, the audit
trail, priority classes, `RequireAuthForLoopback`). `ready` is every required line; a recommended one never blocks it. Each
failing line says which nodes fail it and names the key that fixes it. No node connected is not ready — an empty fleet is
not a closed site, it is no site. **Considered and rejected: a "seal the site" switch that sets them all** — several are a
restart, two depend on the machines' owners (the firewall, the node's own `Sealed`), and a switch that half-applied would be
worse than a list that says what is missing.

**D2 — A plan per node, the same answers in every shape.** `POST /api/admin/site/nodes {name, coordinatorUrl?, sealed?}`
creates a one-time enrollment token (127; 409 naming `Identity__Enabled` when off) labelled with the node's name, and returns
the node's settings, as env lines, as the Windows setup's silent command and as a `docker run` — all from one dictionary, so
they cannot disagree — plus what to do after (the firewall rules, the checklist again). `coordinatorUrl` defaults to the
address the admin reached the hub on. The version in the commands is this hub's. The token is in the response once; the
audit trail (125) records the request without it (a body is never on the trail).

**D3 — The setup takes the plan.** `/EnrollmentToken=` and `/Sealed=yes|no` are silent-only parameters, written to
`node.settings.json` through the existing `configure` verb only when given, so an update (a silent run with no parameters)
keeps them. Not in the wizard: a token is pasted from the plan, not typed.

Tests: `SiteTests` (Coordinator — the default hub's lines and their keys; a closed hub with one good node is ready; a failing
node named in each line; a cloud fallback fails `no-cloud`; the plan's shapes agree; through HTTP a planned token enrolls, a
bad name is 400, no identity is 409).

## Phase 130 (organisations on one coordinator, and the grants between them)

`src/InferHub.Coordinator/Services/OrganisationPolicy.cs` (`Organisations:` options + validator, the policy, `OrganisationScope`,
`OrganisationMiddleware`), the filter in `NodeRegistry.FindNodesWithModel` / `DistinctModels`, the organisation on tokens and
certificates (`NodeCertificateAuthority`, `NodeIdentityEndpoints`, `SiteEndpoints`), `NodeHub.Register` deciding a node's
organisation, `Auth:Clients[].Organisation`, `Node:Organisation`.

**D1 — One organisation per node and per client; same-organisation use needs nothing.** Unset is `Organisations:Home`.
Names are `^[a-z0-9][a-z0-9-]{0,63}$`, checked at startup (clients, home, grants) and at token creation.

**D2 — Grants are the owner's.** `{Owner, To, Models, Capabilities}`: Owner's nodes may serve To's clients (`*`: any), for
the listed models (exact, or a trailing-`*` prefix) and capabilities; an empty list is all. Not transitive, not symmetric.

**D3, load-bearing — enforced where every route finds its nodes.** `OrganisationMiddleware` (after the key guards) begins an
`AsyncLocal` `OrganisationScope` for client requests under `/api` and `/v1`; `FindNodesWithModel` (every router, queue,
priority and capability check calls it) and `DistinctModels` (`/api/tags`, `/v1/models`) drop the nodes the scope may not use.
So a model only another organisation holds is a **404, not a 403**, and absent from the listings — the client cannot tell it
exists (31's collection scoping, one level up). Admin routes, `/api/status` and background services have no scope and see
everything. The filter is the last clause, so a refusal is counted (`inferhub_organisation_denied_total`, once per request)
only for a node that could otherwise have served. **The audit line computes the organisation from the resolved client**: the
audit middleware runs before this one, and an `AsyncLocal` begun further down never flows back up — every line said null
live until this was fixed. **Considered and rejected: a filter per endpoint** — forty-odd endpoints, and the one forgotten
would be a silent leak between organisations. **The image/video job pump is the one route outside the request:** it routes from whatever flow runs it, so `PendingImageJob` keeps the submitter's scope and the pump re-enters it (`OrganisationScope.Enter`) per job; `OrganisationJobTests` is red without it.

**D4 — Trust comes from the certificate.** A token can carry an organisation (`POST /api/admin/identity/tokens {organisation}`,
the site plan's `organisation`); the certificate records it, renewal keeps it. At `Register`, a connection that **proved**
that node id's certificate gets the recorded organisation, whatever its `Node:Organisation` says (live: a node declaring
`lab-a` with a `lab-b` token is `lab-b`); any other connection's organisation is its own word, marked `declared` on
`/api/status`. With organisations on, the site checklist (129) adds a required line, `organisations-trusted` =
`Identity:Require`, because a declared organisation lets a node claim another's share.

Tests: `OrganisationTests` (Coordinator — the grant table; the registry filter and the listing per organisation, no scope
sees all — red with the filter removed; through the real guards the key decides and admins see everything; the audit line
carries the organisation through the real middleware order; off; names), `OrganisationMeshTests` (real SignalR: a node that
enrolled with a `lab-b` token is `lab-b`, source `certificate`).

## Phase 151 (a sealed node updates through its coordinator) — `Update:Source=coordinator`, a release in `Relay:Supply`

The hub's half is the supply (124): `POST /api/admin/supply {"release": "v3.104.0" | "latest"}` reads `Relay:Releases`
(GitHub's list, or a mirror of its shape), and an import of a directory holding `InferHub-Node-Setup-X.Y.Z-win-x64.exe`
with its `.sha256` takes one carried in on a disk. A release is a `SuppliedModel` of kind `release` (name = tag, the two
files, `Page` = the release page), so listing, removal, the console panel and the blob store are 124's. The node's half
is three lines: the 101 feed asks `{hub}/node/relay/releases`, and the sealed handler signs the request as it signs a model.
Before it, a sealed node's only update was by hand or from a mirror the site had to run itself (122 D2).

**D1, load-bearing — a node release reaches a sealed node only from the supply.** `releases` is not an upstream: the relay
never fetches it live, `Only` or not, and what is not supplied is a 404 with `X-InferHub-Relay-Supply: not-supplied`
naming the call that supplies it. So what a sealed fleet can move to — and, with `Update:Auto`, *will* move to once idle —
is exactly what an admin put there. *Rejected:* relaying GitHub's list as 122 relays Hugging Face — every new tag would
become every auto-updating sealed node's next install the moment it was published, which is the decision a closed site
exists to keep. *Rejected:* a new route outside `/node/relay` — the relay is the door the sealed handler already
authenticates (secret, certificate proof) and the one `firewall` rules already open.

**D2 — answered in GitHub's shape, so the 101 feed and downloader read it unchanged.** `GET …/releases` is a list
(`tag_name`, `draft`/`prerelease` false, `html_url`, `assets[].browser_download_url`, newest first); a file is
`…/releases/download/{tag}/{file}`, Range honoured, and only the two files the record names. The URLs are absolute on the
address the node used (scheme, host, path base of the request), so they pass its sealed handler as the coordinator's.
Checked twice: the hub keeps a setup only if it matches the `.sha256` published beside it (size too), and the node checks
it again on download (101 D4). As in 101, that checksum comes from the same release: it catches a broken download, not a
hostile release — the README says so.

**D3 — `Update:Source=coordinator` is a sealed node's way, resolved per check.** `UpdateOptionsValidator(sealedWithHub)`
refuses it on a node that is not sealed or has no coordinator (the relay answers only its own nodes, and only the sealed
handler signs for it); the sealed boot check accepts it, even for a hub with a public name, and its GitHub sentence now
names it. The feed takes a `Func<Uri>`: each check asks `SealedEgress.RelayBase("releases")`, so after a failover it is the
hub the node is connected to (131 D5). An old node needs no change to use a supply: `Update:Source=http://hub.lan:5080/node/relay/releases` works on 3.82+ for a hub on a local name.

**D4 — the site plan stops describing a node that cannot boot.** Found while designing this: 129's Windows line passed
`/Sealed=yes` and no update answer, so the silent setup wrote its default — automatic, from GitHub — and the sealed boot
check refused the node it had just installed. The plan now says `/Updates=request /UpdateSource=coordinator` and its
settings carry `Update:Source=coordinator`, `Check`, `AllowFromHub`; the setup writes `Update:Source=coordinator` for any
`/Sealed=yes` run without its own `/UpdateSource`. `SealedModeTests` checks the plan against the boot check both ways.
**Not established by running the setup**: the plan line was checked by test and the `.iss` by compiling it.

**D5 — visible where the supply already is.** `relay.supply.releases` on `/api/status` (`models` no longer counts
releases; `bytes` counts both), the console's *Supply a node release* box, and a recommended checklist line
`updates-supplied` (a supply holding a release). No new `/metrics` series: `inferhub_relay_supply_*` already counts what
the relay served.

Tests: `ReleaseSupplyMeshTests` (Mesh — a fake GitHub list with a pre-release, a draft and a tag with no setup; `latest`
supplied once, then GitHub stopped and the node's own `GitHubReleaseFeed` and `UpdateDownloader` behind the real
`SealedEgressHandler` find and fetch it; a named and an imported release newest first; corrupt bytes never supplied; not
supplied, no secret, another file name refused; off), `SealedModeTests` (the coordinator source on a sealed node, solo,
not sealed; the feed following a failover with the secret; the site plan through the boot check), `SiteTests` (the plan).

### Phase 163 (a sealed node's tool workers get their weights through the coordinator)

[SealedHuggingFace](../Tools/SealedHuggingFace.cs), the door in [SealedMode](../Configuration/SealedMode.cs), one fix in
[NodeRelayEndpoints](../../InferHub.Coordinator/Services/NodeRelayEndpoints.cs) and one in `RelaySupply.Tree`. User-picked:
until 3.124 `Tools:AllowModelDownload` was a door on a sealed node, so whisper, rerank, piper and diffusion ran on weights
copied onto the box by hand — while 122–124 already carried every other download through the hub.

**D1, load-bearing — the relay says what the first hop of a resolve said.** Hugging Face names a file on the redirect
(`X-Repo-Commit`, `X-Linked-Etag`, `X-Linked-Size`) and its CDN names nothing; the relay follows the redirect (122 D3),
so it answered with the CDN's headers. 98's own client never asked for them; `huggingface_hub` refuses a HEAD without
`X-Repo-Commit`, so **every** `hf_hub_download` through the relay failed (measured on 0.36 and 1.32 — `config.json` came,
`pytorch_model.bin` did not). Now those three are taken from the hop that hands off to the CDN when the CDN does not send
its own, on a cache hit too (123 keys on the same `X-Linked-Etag`). A fix every node on 3.82+ gets from its hub with
nothing changed on it. **That hop is not always the first (v3.124.1, found on the published image):** a renamed repository
answers a resolve with a *relative* 307 to its new name, naming nothing — `cross-encoder/ms-marco-MiniLM-L-6-v2` is now
`…-L6-v2`, and the reranker's weights failed. `UpstreamHopAsync` follows relative redirects (the upstream's own) and stops
at the first absolute one (the hand-off); the raw `Location` is read, because .NET on Linux can parse `/a/b` as a `file://`
URI. The 123 digest is read from the same hop, so a renamed repository's files are now cached too.

**D2 — the workers ask a Hugging Face endpoint on the node's loopback, never the hub.** `HF_ENDPOINT` is
`http://127.0.0.1:{port}/{key}`: every Hugging Face library and piper's urllib honour it, so no worker changed. The
endpoint forwards GET/HEAD (`Range`, `If-Range`, `Accept`, `Authorization`) to `RelayBase("hf")` through a factory
client, where `SealedEgressHandler` adds the secret and the certificate proof — **the secret never reaches a Python
process** (41 D3 is why the environment is cleared). It streams, follows nothing (the hub did), lives as long as the node
(plain sockets, rule 2), starts only for a sealed node with a coordinator and `Tools:AllowModelDownload`. The workers are
also told `HF_HUB_DISABLE_XET=1` (Xet would ask a storage host the relay does not know) and `HF_HUB_OFFLINE=0`.
**The key** (16 random bytes, compared in fixed time) keeps another process on the machine from fetching through this
node's enrollment; a path with a dot segment, encoded or not, is refused, so a worker cannot reach another hub route. It is
not a secret from the caller: `huggingface_hub` prints the URL in its errors, and a remote caller cannot use loopback.
*Rejected:* giving the worker the relay URL and the secret (a credential in a third-party script's environment);
**rejected:** the node downloading for the worker (a second implementation of every library's cache layout).

**D3 — `Tools:AllowModelDownload` is the consent, and with a coordinator it means "through it".** The 122 door stays for
a sealed node with no coordinator (`Coordinator:Enabled=false`), with a sentence that says so — `HuggingFace:Enabled`'s
shape. The `:tools`, `:diffusion` and `:all` images set it true, so a sealed node on them now boots and fetches through
its hub, where 3.123 refused to start until it was set false. A bubblewrap manifest with `network: false` still cannot
reach the loopback (83 D2's warning stands).

**D4 — under `Relay:Supply:Only` the worker's error names the admin's fix.** The hub's 404 carries its sentence in a JSON
body; a HEAD has none, so the endpoint asks again with a GET, then answers `X-Error-Message` (what `huggingface_hub`
appends to its exception) and `X-Error-Code: RepoNotFound` — the one code 0.36, 1.32 and 2.6 all re-raise rather than
hide behind "check your internet connection"; `EntryNotFound` would also write a `.no_exist` marker into the worker's
cache that outlives the supply. The node logs the sentence once per refusal; piper reads the header too. **Found by
running it:** a supplied repo failed `snapshot_download` with `KeyError: 'pointerSize'` — 124's replayed tree had
`lfs.oid` and `lfs.size` only; it now carries the pointer's exact size (125 + the digits of the size; 133 for
`faster-whisper-tiny`'s `model.bin`, as huggingface.co answers).

**Found, not this phase's:** the 3.123 `:tools` and `:all` images resolved PyAV 19.0.2, which removed the
`metadata_errors` argument faster-whisper 1.2.1 passes — every transcription failed with a `TypeError`. `av==18.0.0` is
pinned in `python/requirements-tools.txt` and both Dockerfiles now decode a wav at build time. Native Windows workers
(piper, whisper) answered nothing for 300 s on a first request with or without `Node:Sealed`: the read loop's pending read on stdin held numpy's load — 164 D1 in `python/CLAUDE.md`.

**Not covered:** `bg_tts` fetches nothing (its checkpoint is copied by hand), and a worker that downloads with its own
HTTP code and ignores `HF_ENDPOINT` reaches nothing — `INFERHUB_ALLOW_MODEL_DOWNLOAD` is still the worker's to honour.

Tests: `SealedRelayMeshTests` (Mesh — a fake Hugging Face that redirects to a CDN naming nothing: the HEAD through the
loopback and the relay carries the first hop's names, the bytes arrive, the fake never sees the secret, no key is a 404
— red with D1 removed; under `Supply:Only` a HEAD carries `RepoNotFound` and the sentence; dot segments; no coordinator
no environment), `SealedModeTests` (the door only without a coordinator), `RelaySupplyTests` (`pointerSize`). Live
(2026-12-05): the 3.123.1 `:tools` image with this node, sealed, behind a hub from source — piper's voice and
whisper-tiny fetched through the relay, a Bulgarian sentence spoken and transcribed; `Supply:Only` refused both with
the sentence, then served both once supplied; `huggingface_hub` 0.36.2 in the image and 2.6.0 beside it.
