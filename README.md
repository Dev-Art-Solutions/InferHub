# InferHub

**A self-hosted, Ollama-compatible inference mesh.**
Run the gateway where you have no GPU. Run worker nodes where you do.

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Built on OllamaClient](https://img.shields.io/badge/built%20on-OllamaClient-2b8a3e.svg)](https://github.com/Dev-Art-Solutions/OllamaClient)

---

## The problem

GPUs and servers rarely live in the same place. The machine that is always on — a small
VPS, a home server — usually has no GPU. The machines that *do* have a GPU — a desktop, a
gaming rig, a workstation — are often behind a home router and not reachable from outside.

InferHub closes that gap. A lightweight **coordinator** runs on the always-on, GPU-less
host and speaks a familiar Ollama-style API. The actual work runs on **nodes** that sit on
your GPU machines, reach *out* to the coordinator, and pull jobs down. No port forwarding,
no exposing your desktop to the internet.

In short: one stable address in front, a pool of GPUs behind it.

## How it works

```
                                  ┌──────────────────────────────┐
   client (Ollama-compatible)     │          Coordinator         │
   curl / app / IDE plugin  ─────▶│  Ollama-style HTTP API        │
        (Bearer token if remote)  │  /api/tags /api/generate      │
                                  │  /api/chat                    │
                                  │                               │
                                  │  SignalR node hub  ◀──────────┼──── persistent outbound
                                  └───────────────┬───────────────┘     connection from nodes
                                                  │
                         dispatch (model-aware)   │   stream tokens back
                          ┌───────────────────────┼───────────────────────┐
                          ▼                       ▼                       ▼
                   ┌────────────┐          ┌────────────┐          ┌────────────┐
                   │   Node A   │          │   Node B   │          │   Node C   │
                   │  + Ollama  │          │  + Ollama  │          │  + Ollama  │
                   │  (GPU)     │          │  (GPU)     │          │  (GPU)     │
                   └────────────┘          └────────────┘          └────────────┘
```

- **Coordinator** — an ASP.NET Core service. It exposes an Ollama-compatible HTTP API,
  authenticates remote callers with a Bearer token, keeps track of which nodes are online
  and which models each one holds, and routes every request to a capable node.
- **Node** — a small .NET worker. It opens a persistent outbound connection to the
  coordinator (so it works fine behind NAT), reports which models it can serve, then
  receives prompts, runs them against its local inference backend, and streams the result
  back.
- **Pluggable backends** — each node runs an LLM backend behind a small abstraction
  (`IInferenceBackend`). The first backend is **Ollama**, driven by our own
  [OllamaClient](https://github.com/Dev-Art-Solutions/OllamaClient) library. The mesh
  isn't tied to it — other backends (vLLM, llama.cpp, OpenAI-compatible servers) can slot
  in later without touching the coordinator.

Because the API is Ollama-shaped, existing Ollama clients, scripts, and editor plugins can
point at the coordinator and keep working — they just reach a whole pool of GPUs instead
of one.

## Status

**InferHub 3.50** gives a desktop its card back. Every release before it assumed the GPU belonged to
the node — Ollama resident for its own `keep_alive`, every tool holding a warm worker — which is right
on a dedicated box and wrong on the one machine most people start with. With
[`Node:OnDemand`](#a-card-that-is-also-your-desktop-gpu-v350) the local Ollama and each tool take the
card **one at a time**: a newcomer waits for the holder's in-flight work, the holder is released —
only the models *this node* loaded, and a tool's workers stopped outright so the CUDA context goes
with them — and a service quiet for `ReleaseAfterSeconds` lets go even if nobody asked. **Off by
default, and a node that does not set it is byte-identical to v3.49.** The price is a cold start on
every switch, and that is stated rather than tuned away. How it got here is below.

**InferHub 3.15** made a two-minute image behave like a two-minute job. v3.14 put Stable Diffusion
on the fleet behind OpenAI's Images API; the thing it did not have was any way to watch one. Now
`POST /api/images/jobs` returns an id and a place in line, `GET …/events` streams
`queued → running(step 7/28) → succeeded` over SSE, `GET …/content/0` collects the bytes **once**,
and `DELETE` changes your mind — cooperatively, so the worker keeps its weights and the next caller
does not pay for your cancel. Results live for five minutes and, unless you turn on
[v3.24's durability](#a-job-can-survive-a-restart-if-you-say-so-v324), **nothing touches disk**:
no temp file, no cache directory, no URL. `/v1/images/generations` is unchanged for anyone who never
reads this paragraph — internally it became "submit a job and wait for it", so both surfaces queue in
the same line and are metered by the same code. **Zero new dependencies, no new model, and a
deployment that changes no config behaves exactly as it did on 3.14.**

| Phase | Theme | Version |
|------:|-------|---------|
| 1 | Foundation & coordinator skeleton (done) | `v0.1.0` |
| 2 | Node ↔ coordinator link (done) | `v0.2.0` |
| 3 | Model discovery (pluggable backend) (done) | `v0.3.0` |
| 4 | Routing & blocking generation (done) | `v0.4.0` |
| 5 | End-to-end streaming (done) | `v0.5.0` |
| 6 | Authentication & security (done) | `v0.6.0` |
| 7 | Conversations & smart routing (done) | `v0.7.0` |
| 8 | Resilience, observability & 1.0 (done) | `v1.0.0` |
| 9 | Typed, validated node configuration (done) | `v1.1.0` |
| 10 | Coordinator admin API (done) | `v1.2.0` |
| 11 | Management console UI (done) | `v1.3.0` |
| 12 | Live updates & console hardening (done) | `v1.4.0` |
| 13 | Vector store foundation (done) | `v1.5.0` |
| 14 | Embeddings & retrieval (done) | `v1.6.0` |
| 15 | Replication across nodes (done) | `v1.7.0` |
| 16 | Durability & self-healing (done) | `v1.8.0` |
| 17 | Console & observability (done) | `v1.9.0` |
| 18 | Retrieval-augmented inference (done) | `v2.0.0` |
| 19 | Windows-service deployment (done) | `v2.1.0` |
| 20 | PostgreSQL + pgvector connector (done) | `v2.2.0` |
| 21 | OpenAI-compatible API & Docker distribution (done) | `v2.3.0` |
| 22 | OpenAI-compatible node backend & cloud burst (done) | `v2.4.0` |
| 23 | Document ingestion pipeline (done) | `v2.5.0` |
| 24 | Hybrid search, reranking & eval harness (done) | `v2.6.0` |
| 25 | Clients, quotas & usage accounting (done) | `v2.7.0` |
| 26 | Fleet operations — model management & measured routing (done) | `v2.8.0` |
| 27 | Streaming `tool_calls` deltas (done) | `v2.9.0` |
| 28 | Observability export — Prometheus `/metrics` (done) | `v2.10.0` |
| 29 | Multimodal (vision) passthrough (done) | `v2.11.0` |
| 30 | Stable-node affinity + optional persistence (done) | `v2.12.0` |
| 31 | Client-scoped collections (RAG multi-tenancy) (done) | `v2.13.0` |
| 32 | Multi-coordinator — standby hub & warm failover (done) | `v3.0.0` |
| 33 | Qdrant vector connector (done) | `v3.1.0` |
| 34 | Qdrant-native hybrid search (done) | `v3.2.0` |
| 35 | Qdrant production knobs + cross-provider migration (done) | `v3.3.0` |
| 36 | Node supervises its own Ollama (done) | `v3.4.0` |
| 37 | Solo mode — the node serves its own API (done) | `v3.5.0` |
| 38 | RAG in solo mode — a standalone node retrieves for itself (done) | `v3.6.0` |
| 39 | Bundled node image — Ollama in the container, GPU or CPU (done) | `v3.7.0` |
| 40 | Capabilities — a node declares what it can *do* (done) | `v3.8.0` |
| 41 | Tool runtime — supervised subprocess workers (done) | `v3.9.0` |
| 42 | Speech — STT and TTS behind the OpenAI audio API (done) | `v3.10.0` |
| 43 | Node profiles — the hub configures, the node clamps (done) | `v3.11.0` |
| 44 | Hub-assigned retrieval — a corpus on every node (done) | `v3.12.0` |
| 45 | The console, the metrics and the docs for the whole track (done) | `v3.13.0` |
| 46 | Text to image — Stable Diffusion on the fleet (done) | `v3.14.0` |
| 47 | Work measured in minutes — jobs, progress, cancel (done) | `v3.15.0` |
| 48 | The image catalogue — six models, quantized, VRAM-budgeted (done) | `v3.16.0` |
| 49 | 360° panoramas — a LoRA, a declared projection, a seam metric and a viewer (done) | `v3.17.0` |
| 50 | Image editing — inpainting, img2img, variations (done) | `v3.18.0` |
| 51 | The console, the metrics and the docs for the image track (done) | `v3.19.0` |
| 52 | Scoped context files and a test suite you can run one of (done) | `v3.20.0` |
| 53 | Large uploads stream through the hub (done) | `v3.21.0` |
| 54 | Lean plan briefs, written on the day (done) | `v3.22.0` |
| 55 | Opt-in 360° seam repair (done) | `v3.23.0` |
| 56 | Durable image jobs across a hub restart (done) | `v3.24.0` |
| 57 | Text to video on OpenAI's Videos API (done) | `v3.25.0` |
| 58 | A video catalogue of three, and a VRAM ceiling that refuses one (done) | `v3.26.0` |
| 59 | The video track becomes visible — console, `media` label, second quota (done) | `v3.27.0` |
| 60 | Verification day — and the video capability that never worked (done) | `v3.28.0` |
| 61 | Named cloud providers (done) | `v3.29.0` |
| 62 | OpenRouter (done) | `v3.30.0` |
| 63 | Anthropic's own `/v1/messages` (done) | `v3.31.0` |
| 64 | Gemini's own `:generateContent` (done) | `v3.32.0` |
| 65 | A provider as a routing target — policy, steer, one discovery surface (done) | `v3.33.0` |
| 66 | The provider track on the console, with a failure counter (done) | `v3.34.0` |
| 67 | All four dialects on the node, meshed and solo (done) | `v3.35.0` |
| 68 | Provider verification day with real vendor keys (parked) | — |
| 69 | Backend health reaches the hub — a `503`, not a `404` (done) | `v3.36.0` |
| 70 | Streaming speech — `stream_format` on `/v1/audio/speech` (done) | `v3.37.0` |
| 71 | Postgres as a vector provider a node can run (done) | `v3.38.0` |
| 74 | Per-(node, model) routing toggle and collection assignment (done) | `v3.39.0` |
| 75 | Federated retrieval across corpora (done) | `v3.40.0` |
| 76 | Auto-scaler scale-out — re-enable a pressured model (done) | `v3.41.0` |
| 77 | Standby replication for node-owned collections (done) | `v3.42.0` |
| 78 | Auto-scaler scale-in — disable an idle model (done) | `v3.43.0` |
| 79 | Platform-keyed tool manifests (done) | `v3.44.0` |
| 80 | A dedicated cross-encoder reranker (done) | `v3.45.0` |
| 81 | OTLP push exporter (done) | `v3.46.0` |
| 82 | `Node:ResourceLimits` — a node-local CPU/GPU ceiling (done) | `v3.47.1` |
| 83 | Bubblewrap sandboxing for tool workers (done) | `v3.48.0` |
| 84 | bg-tts-v5 — a second `speak` engine, for Bulgarian (done) | `v3.49.0` |
| 85 | `Node:OnDemand` — one GPU service at a time (done) | `v3.50.0` |
| 86 | The hub routes to the node whose card is already warm (done) | `v3.51.0` |
| 87 | `inferhub-node:all` — chat, speech and diffusion in one image, taking turns on one card (done) | `v3.52.0` |
| 88 | A 360° panorama back as a six-face cubemap, asked for per request (done) | `v3.53.0` |
| 89 | One dispatch deadline per capability — `Dispatcher:Deadlines` (done) | `v3.54.0` |
| 90 | A named voice fetches itself from a pinned catalogue; the first is Bulgarian on a CPU (done) | `v3.55.0` |
| 91 | A picture on a CPU in seconds (`lcm-dreamshaper`), and a negative prompt a model cannot take is refused (done) | `v3.56.0` |
| 92 | A CPU-only node edits a picture, and an LCM edit is billed for the steps it runs (done) | `v3.57.0` |
| 93 | [colibri](#colibri--a-model-bigger-than-your-ram-v358) — a node drives the disk-streaming MoE engine, and a refused OpenAI stream is a refusal (done) | `v3.58.0` |
| 94 | [Brio](#brio--a-closed-question-answered-with-a-distribution-v359) — a closed question answered with a distribution, not a sentence: `POST /v1/brio` on a colibri fleet (done) | `v3.59.0` |
| 95 | [Several engines on one node](#several-engines-on-one-node--ollama-llamacpp-and-colibri-v360) — ollama, llama.cpp and colibri side by side, started and stopped by the coordinator (done) | `v3.60.0` |
| 96 | [All of llama.cpp](#all-of-llamacpp--a-router-models-from-hugging-face-its-own-routes-v361) — a router over many GGUFs, models pulled from Hugging Face, warmed, unloaded and deleted from the hub, `/v1/llamacpp/*` and `/v1/rerank` (done) | `v3.61.0` |
| 97 | [Many colibri models on one node](#many-colibri-models-on-one-node--loaded-on-request-freed-when-idle-picked-from-the-hub-v362) — a catalogue of converted models, loaded on request, freed when idle, and the coordinator picks which stay loaded (done) | `v3.62.0` |
| 98 | [Models from a Hugging Face link](#models-from-a-hugging-face-link--downloaded-once-by-the-node-served-by-llamacpp-or-colibri-v363) — the node downloads what the hub links: a GGUF for its llama.cpp router, a checkpoint converted for colibri (done) | `v3.63.0` |
| 99 | [Strata](#strata--a-125b-model-on-one-gaming-gpu-its-sizes-picked-and-installed-from-the-hub-v364) — a 125B model on one gaming GPU, its sizes served as a catalogue, picked and installed from the hub (done) | `v3.64.0` |
| 100 | [Strata pictures](#pictures-per-size-v365) — a size says whether it reads pictures, a picture it cannot read is a 400 before any load, and the hub adds the encoder (done) | `v3.65.0` |
| 101 | [A Windows node from one setup, kept current](#a-windows-node-from-one-setup-kept-current-v366) — a setup that installs the service and asks how to run it, and updates applied by the node itself or by an admin from the console (done) | `v3.66.0` |
| 102 | [Hard limits per runtime](#hard-limits-per-runtime--the-nodes-ceiling-the-hubs-narrowing-v367) — the node caps CPU, cores, memory, VRAM and GPUs for ollama, llama.cpp, colibri, Strata and tools; the coordinator sees the caps and may only go lower (done) | `v3.67.0` |
| 103 | [Sign in with ChatGPT](#sign-in-with-chatgpt--your-plan-on-the-coordinator-and-on-a-node-v368) — a `chatgpt` provider on the coordinator and a `chatgpt` backend on a node, each signed in with its own ChatGPT account in a browser, never an API key (done) | `v3.68.0` |
| 104 | [Pictures, voices and transcripts from OpenAI and Google](#pictures-voices-and-transcripts-from-openai-and-google--with-an-api-key-v369) — a provider's `Media` map on the coordinator and a node's own `CloudMedia` section, served through the image and audio routes a GPU node answers; a ChatGPT sign-in reads pictures and makes none (done) | `v3.69.0` |
| 105 | [Video from Google](#video-from-google--veo-and-gemini-omni-with-an-api-key-v370) — Veo and Gemini Omni through the Videos routes a GPU clip uses, on the coordinator and on a node; no OpenAI video (Sora was shut down) (done) | `v3.70.0` |
| 106 | [Provider limits](#provider-limits--the-five-hour-and-weekly-windows-rate-limits-and-spend-v370) — a ChatGPT plan's five-hour and weekly windows, rate limits, and the month's spend against a budget, for the coordinator and for each node (done) | `v3.70.0` |
| 107 | [Jobs side by side, and a cancel that arrives](#jobs-side-by-side-and-a-cancel-that-arrives-v371) — a node runs the jobs the hub sends it at once instead of one after another, and a cancelled chat, picture or video now stops on the node (done) | `v3.71.0` |
| 108 | [A free slot for the model](#a-free-slot-for-the-model-v372) — the hub sends a chat to a node whose engine can start it now, not to one where it would wait behind the same model (done) | `v3.72.0` |
| 109 | [Slots the engine reports](#slots-the-engine-reports-v373) — a llama.cpp model says how many requests it runs at once, and the hub uses that number before the node's (done) | `v3.73.0` |
| 110 | [Waiting for a free slot](#waiting-for-a-free-slot-v374) — with `Queue:SlotWaitSeconds` set, a chat that finds every holder full waits at the hub and goes to the node that frees a slot first, never a 503 (done) | `v3.74.0` |
| 111 | [colibri and Strata told their limits](#colibri-and-strata-told-their-limits-colibri-20-and-strata-022-v375) — the engines plan inside the node's limits instead of meeting them; colibri 2.0's `/v1/systemone`; Strata 0.2.2's new sizes (done) | `v3.75.0` |
| 112 | [The control API](#the-control-api) — a node's own `/api/control`, behind a token made at boot: status, events, settings, models, engines, a restart (done) | `v3.76.0` |
| 113 | [Sharing: always · idle · paused](#sharing-always--idle--paused) — a node shares with its network all the time, only while its owner is not using it, or not at all; the hub routes around a pause (done) | `v3.76.0` |
| 114 | [A private corpus on a networked node](#a-private-corpus-on-a-networked-node) — `LocalApi:Retrieval:Private` keeps a node's documents its own; the hub never learns they exist (done) | `v3.76.0` |
| 115 | [InferHub Desktop](#inferhub-desktop) — an app for Windows, Linux and macOS that drives the node on the machine, or runs its own (done) | `desktop/v0.1.0` |
| 116 | [Sharing hours and a daily allowance](#sharing-hours-and-a-daily-allowance-v377) — the hours a node shares and how many minutes of network work it does a day (done) | `v3.77.0` |
| 117 | [Models kept for this machine](#models-kept-for-this-machine-v378) — a model the owner keeps is never reported to the hub; the local API still serves it (done) | `v3.78.0` |
| 118 | [Will it fit?](#will-it-fit-choose-a-context-get-the-engine-v379) — a link and a context in, the engines that can run it with the arithmetic, and the install with that context (done) | `v3.79.0` |
| 119 | [Browse models that fit](#browse-models-that-fit-v380) — what is trending and popular on Hugging Face and in Ollama's library, ordered by what fits this machine (done) | `v3.80.0` |
| 120 | [Models from the coordinator](#models-from-the-coordinator-v381) — the hub browses, checks fit and installs on a node, only where its owner said yes at install, within a per-model cap and a free-disk floor (done) | `v3.81.0` |
| 121 | [Picture and video models from a link](#picture-and-video-models-from-a-link-v3115) — a diffusers link is answered by the recipes: one that pins the repository, or one written from the recipe that runs its pipeline, installed with phase 48's pull; code, pickles and pipelines no recipe runs are said (done) | `v3.115.0` |
| 122 | [A sealed node](#a-sealed-node-v382) — `Node:Sealed`: a node reaches nothing outside its network but its coordinator, refuses to start with a door open, and downloads through the hub's `Relay` (done) | `v3.82.0` |
| 123 | [The hub keeps what it relayed](#the-hub-keeps-what-it-relayed-v383) — `Relay:Cache`: a model a sealed fleet pulls crosses the hub's uplink once; the upstream is still asked every time (done) | `v3.83.0` |
| 124 | [Models supplied through the coordinator](#models-supplied-through-the-coordinator-v384) — `Relay:Supply`: the hub fetches and checks a model once, or imports it from a disk for an air-gapped site, and its sealed nodes pull only from there (done) | `v3.84.0` |
| 125 | [An audit trail](#an-audit-trail-v385) — `Audit:Enabled`: one line per request (who, from where, path, status, model, every node a job went to) and per node registered, refused or gone; never what was said (done) | `v3.85.0` |
| 126 | [Priority classes](#priority-classes-v386) — `Auth:Clients[].Priority` essential, normal or background: when nodes fail or fill, background work waits and essential work keeps running (done) | `v3.86.0` |
| 127 | [A certificate per node](#a-certificate-per-node-v387) — `Identity:Enabled`: the coordinator issues each node its own certificate from a one-time token, every connection is signed with it, and one node can be revoked and dropped at once (done) | `v3.87.0` |
| 128 | [Firewall rules for a sealed node](#firewall-rules-for-a-sealed-node-v388) — the node prints OS firewall rules that let it reach only its coordinator, and checks below InferHub that its machine reaches nothing else, telling its coordinator (done) | `v3.88.0` |
| 129 | [A closed site, checked and planned](#a-closed-site-checked-and-planned-v389) — `/api/admin/site`: a checklist of what a closed site needs and which nodes fail it, and a plan per node (token, setup command, container, env) (done) | `v3.89.0` |
| 130 | [Organisations and the grants between them](#organisations-and-the-grants-between-them-v390) — `Organisations:Enabled`: each node and client belongs to one organisation, a client reaches its own and what another granted it, and a certified node's organisation comes from its certificate (done) | `v3.90.0` |
| 131 | [One identity across the cluster, and failback](#one-identity-across-the-cluster-and-failback-v391) — a node certificate is one identity across the cluster, kept in its Postgres; a standby refuses identity writes, and the cluster fails back to its preferred coordinator (done) | `v3.91.0` |
| 132 | [Active-active: every coordinator serves](#active-active-every-coordinator-serves-v392) — `Cluster:Mode=active-active`: every coordinator serves and accepts nodes, and a request for a model no node here serves goes once to a member whose nodes do (done) | `v3.92.0` |
| 133 | [Across nodes: a model no node holds](#across-nodes-a-model-no-node-holds-v393) — `POST /api/admin/fit/group`: a model that fits no node, split over several in proportion; the shard lab measured (done) | `v3.93.0` |
| 134 | [A node offers a slice of its memory to groups](#a-node-offers-a-slice-of-its-memory-to-groups-v394) — `Node:Shards`: a supervised `ggml-rpc-server` on loopback, the offer reserved from the node's own estimate (done) | `v3.94.0` |
| 135 | [Nodes reach each other's workers through a tunnel](#nodes-reach-each-others-workers-through-a-tunnel-v395) — an mTLS tunnel per peer, keyed by the thumbprints the hub sends; round trips measured through it (done) | `v3.95.0` |
| 136 | [A private cloud: one model across several nodes, answering like any other](#a-private-cloud-one-model-across-several-nodes-answering-like-any-other-v396) — `ShardGroups:<name>` on the hub: the head runs `llama-server` over its worker and its tunnels, and the group's name answers in the catalogue (done) | `v3.96.0` |
| 137 | [A group that survives a member leaving](#a-group-that-survives-a-member-leaving-v397) — `Spares` stand in, a paused or cordoned member is not ready, the gap is a 503 with the reason, the head drains before a planned stop (done) | `v3.97.0` |
| 138 | [Community groups: machines of different owners, by choice](#community-groups-machines-of-different-owners-by-choice-v398) — a node opts in with the risk accepted (never a sealed one), and a client accepts per request (`X-InferHub-Community: accept`) (done) | `v3.98.0` |
| 139 | [Nodes behind a home router: the coordinator's relay](#nodes-behind-a-home-router-the-coordinators-relay-v399) — two nodes with no direct path meet at `ShardRelay`, the same mTLS through it, direct tried first (done) | `v3.99.0` |
| 140 | [Checking a release yourself](#checking-a-release-yourself-v3100) — `deploy/lab/shards/verify-lab.sh <version>` runs both modes on the published images and says check by check what held (done) | `v3.100.0` |
| 141 | [Why the engine under a split model stays](#why-the-engine-under-a-split-model-stays-v3101) — `compare-engines.sh` runs one GGUF through llama.cpp RPC, an InferHub group and Prima.cpp at 0/10/30 ms; the decision is to keep the engine (done) | `v3.101.0` |
| 142 | [A 70B model across three nodes, and a load you can watch](#a-70b-model-across-three-nodes-and-a-load-you-can-watch-v3102) — a 70B over three 18 GiB nodes, the whole model's text at 94 % of its speed; `layers[].sentMiB` of `expectMiB` while it loads (done) | `v3.102.0` |
| 143 | [A member loads its layers from its own disk](#a-member-loads-its-layers-from-its-own-disk-v3108) — a member that holds the file fills its worker's cache from it: 473 MiB sent instead of 2 868, an answer after 165 s instead of 582 s (done) | `v3.108.0` |
| 144 | [The coordinator places a group itself](#the-coordinator-places-a-group-itself-v3109) — `ShardGroups:<name>:Mode=auto`: the hub picks the head and the nearest members after the fleet holds still, and says why in `placement[]` (done) | `v3.109.0` |
| 145 | [A request that survives a member leaving](#a-request-that-survives-a-member-leaving-v3110) — `ShardGroups:<name>:RetrySeconds`: a request that died before its first token is sent again once the group runs; a member that returns takes its place back (done) | `v3.110.0` |
| 146 | [A draft model on the head, for a group far apart](#a-draft-model-on-the-head-for-a-group-far-apart-v3111) — `ShardGroups:<name>:Draft`: speculative decoding with the draft on the head's own CPU, 1.39–1.44× at 120 ms (done) | `v3.111.0` |
| 147 | [Several requests at once on a group](#several-requests-at-once-on-a-group-v3112) — the head reports the group's own slots; `ShardGroups:<name>:Slots` sets `-np N -kvu` (done) | `v3.112.0` |
| 148 | [Who gave how much to groups](#who-gave-how-much-to-groups-v3113) — `GET /api/admin/shards/contribution`: each node's memory and tokens given to groups, shown and never enforced (done) | `v3.113.0` |
| 149 | [Checking the shared-compute track in one command](#checking-a-release-yourself-v3100) — `verify-lab.sh` runs 142–148 on the published images in one command, the 70B behind `VERIFY_BIG=1`; 57 of 57 on 3.114.0 (done) | `v3.114.0` |
| 150 | [A long answer as a job you can follow](#a-long-answer-as-a-job-you-can-follow-v3103) — `POST /api/jobs`: a chat or a generate answers 202 with an id; status, SSE events, the text so far, cancel (done) | `v3.103.0` |
| 151 | [A sealed node updates through its coordinator](#a-sealed-node-updates-through-its-coordinator-v3104) — `Update:Source=coordinator`: a sealed node reads releases the hub keeps, never GitHub live (done) | `v3.104.0` |
| 152 | [The fleet page: groups, traffic and what needs a hand](#the-fleet-page-groups-traffic-and-what-needs-a-hand-v3105) — `/fleet.html`: nodes grouped, the last hour of traffic, what needs a hand, a cordon for a whole group (done) | `v3.105.0` |
| 153 | [A long context kept on the card, in RAM and on disk](#a-long-context-kept-on-the-card-in-ram-and-on-disk-v3106) — `Serve:Context`: a llama.cpp model's context on the card, in RAM and in slot files on disk; 620k tokens restored in 5.5 s (done) | `v3.106.0` |
| 154 | [Users, roles and MCP](#users-roles-and-mcp-v3107) — `Users:Enabled` for people and roles made at runtime, `Mcp:Enabled` for the coordinator as an MCP server with its own OAuth sign-in (done) | `v3.107.0` |
| 155 | [A burst waits its turn](#a-burst-waits-its-turn-v3116) — with `Queue:SlotWaitSeconds` set, requests that arrive together take the slot wait's line too, so a node with two slots gets two of four and the hub holds the rest (done) | `v3.116.0` |
| 157 | [A job kept across a restart, and asked in OpenAI's shape](#a-job-kept-across-a-restart-and-asked-in-openais-shape-v3118) — `Jobs:Persistence=file` keeps a finished answer through a hub restart; `/v1/jobs` submits and answers like `/v1/chat/completions` (done) | `v3.118.0` |
| 156 | [A node with no language engine still offers its tools](#a-node-with-no-language-engine-still-offers-its-tools-v3117) — a `:tools` or `:diffusion` node with no Ollama tells the hub what its tools do, and the hub sends them work while the language engine is down (done) | `v3.117.0` |
| 158 | [Retry a text job without starting another](#retry-a-text-job-without-starting-another-v3119) — `Idempotency-Key` gives a repeated submit the original job ID on either text job endpoint (done) | `v3.119.0` |
| 159 | [Text jobs on a node with no coordinator](#text-jobs-on-a-node-with-no-coordinator-v3120) — `/api/jobs` and `/v1/jobs` on a solo node, with the coordinator's own code: persistence, `Idempotency-Key` and both dialects (done) | `v3.120.0` |
| 160 | [Text jobs across a coordinator cluster](#text-jobs-across-a-coordinator-cluster-v3121) — active-active members pass a job on and find its id on any member; `Jobs:Persistence=postgres` keeps jobs in the cluster's Postgres, so a finished answer outlives the member that ran it; a standby refuses `/api/jobs` (done) | `v3.121.0` |
| 161 | [A file of requests in, a file of answers out](#a-file-of-requests-in-a-file-of-answers-out-v3122) — OpenAI's Batch API on the fleet: `/v1/files` and `/v1/batches`, lines run a few at a time at `background` priority through the hub's own dispatch path, waiting out a full fleet; in memory by default (done) | `v3.122.0` |
| 162 | [A batch outlives its hub](#a-batch-outlives-its-hub-v3123) — `Batches:Persistence=file` or `postgres` keeps a batch's record, its answers as they arrive and its output files, never the input; a batch the restart caught comes back `hub_restarted` with the answers it had; a Batches panel and `inferhub_batch*` series (done) | `v3.123.0` |
| 163 | [Tool weights for a sealed node](#tool-weights-for-a-sealed-node-v3124) — `Tools:AllowModelDownload` on a sealed node with a coordinator: Whisper, Piper, the reranker and the picture models fetch their weights through the hub's relay, its cache and its supply, and never hold the node's secret (done) | `v3.124.0` |
| 164 | [Tool workers on Windows answer their first request](#tools-on-a-node-v39) — the reference library reads the protocol from a private copy of the pipe, so a worker loading numpy on Windows no longer waits 300 s for the node's next frame; Whisper falls back to the CPU at load when the card has no CUDA runtime (done) | `v3.125.0` |
| 175 | [Machines that work for others, and earn points](#machines-that-work-for-others-and-earn-points-v3136) — `Node:Community:Enabled`: a machine answers requests of people who agreed to it (`X-InferHub-Community: accept`), and `Community:Enabled` keeps what it earned in a book anybody can check (done) | `v3.136.0` |
| 176 | [A door for strangers, and receipts](#a-door-for-strangers-and-receipts-v3137) — `Auth:CommunityEnrollmentSecret`: a secret you can publish, for machines that only answer requests; the coordinator signs a receipt for what each earned, and a node notices when the book was rewritten (done) | `v3.137.0` |
| 177 | [Points buy compute](#points-buy-compute-v3138) — `Community:Spending:Enabled`: a request carries a token its account's key signed, holds the most it can cost and pays the nodes after; points appear only by an operator's grant (done) | `v3.138.0` |
| 178 | [Work is checked](#work-is-checked-v3139) — `Community:Checking:Enabled`: questions whose answer you know, and a share of answers asked again of your own machine; what a node earned waits for the check, and a failed one takes it back and costs the node its turn (done) | `v3.139.0` |
| 179 | [Scattered work](#scattered-work-v3140) — `X-InferHub-Scatter`: a batch, or a long document, is split between machines of different owners so that no account gets more than the share you allow, and the answer is put together on the coordinator (done) | `v3.140.0` |
| 180 | [Names stay home](#names-stay-home-v3141) — `X-InferHub-Names: keep`: names, addresses and numbers become placeholders before a request goes to a machine of another owner, and come back in the answer; found by your own word list, by patterns, and by a model on your own machine (done) | `v3.141.0` |
| 181 | [Ends at home: your own machine keeps the text](#ends-at-home-your-own-machine-keeps-the-text-v3142) — `ShardGroups:<name>:HomeLayers`: a community group's first and last layers and the output run on your own node; we attacked the middle and every token came back, so it is capacity, not privacy (done) | `v3.142.0` |
| 182 | [Signed statements: one line per period, a proof per account](#signed-statements-one-line-per-period-a-proof-per-account-v3143) — `Community:Statements`: when a period ends the coordinator signs its whole book — the last entry, its hash and a tree over every balance — and each account proves its own line; `POST /api/admin/community/withdraw` writes a payout back; 175–181 checked again on the published images (done) | `v3.143.0` |
| 186 | [A queue for pictures and clips that knows what is urgent](#the-queue-is-in-order-and-one-blocked-job-does-not-stop-it) — a job no free machine can take no longer stops the ones behind it, every free machine is used, and with `Priority:Enabled` pictures and clips go in class order (done) | `v3.147.0` |
| 187 | [Several services on one card, freed by need](#several-services-on-one-card-freed-by-need-v3148) — `Node:OnDemand:BudgetMiB` and a figure per service: they stay side by side while they fit, and the idle one with the lowest class and the oldest use goes first (done) | `v3.148.0` |
| 188 | [A clip from a picture, and a clip with sound](#a-clip-from-a-picture-and-a-clip-with-sound-v3149) — OpenAI's `input_reference` on `POST /v1/videos`, `kandinsky6-lite` (with sound) and `wan2.2-ti2v-5b` (720p), encoders kept off the card (done) | `v3.149.0` |
| 189 | [A clip in, a clip out](#a-clip-in-a-clip-out-restyle-inpaint-extend-v3150) — `POST /v1/videos/edits` and `/v1/videos/extensions` with the clip as a file: restyled, edited under a mask, or four seconds longer, on `wan-vace-1.3b` (done) | `v3.150.0` |
| 190 | [One long clip, many machines](#one-long-clip-many-machines-v3151) — `Images:Video:Segments`: a restyle or inpaint longer than the model's longest clip is cut into overlapping segments, each a job for any machine with the model, and joined on one of them; a machine lost mid-way costs its segment, not the clip (done) | `v3.151.0` |
| 191 | [A clip and a voice in, the mouth following the voice](#lip-sync-a-clip-and-a-voice-in-v3152) — `POST /v1/videos/lipsync` on `musetalk-1.5`: the clip as long as the voice, off until the owner turns it on, `consent=true` on every request, marked as made by AI in the file; a long voice cut into segments; the mouth sharpened by GFPGAN if the owner sets `Sharpen` (done) | `v3.152.0`, `v3.152.1` |

**What's next.** The Qdrant track is finished: a connector (v3.1), server-side hybrid fusion (v3.2),
and production knobs plus a migration tool (v3.3) — all three at zero new dependencies. v3.4 through
v3.7 turned to the node — supervising its own backend, serving the hub's API, retrieving for itself,
and shipping as [one container](#a-node-and-its-ollama-in-one-container-v37) that carries its own
Ollama and uses your card, your CPU, or neither. v3.8 started the current track: routing asks *what a
node can do*, not just *what it holds* — the seam a node needs before it can run something other than
a language model. v3.9 is that something, a [tool runtime](#tools-on-a-node-v39) that lets a node
drive **supervised child processes** (Python, in practice) with two consents, a restart budget and no
new dependencies; v3.10 is the first real tool, [Whisper and Piper](#speech-in-speech-out-v310)
behind the OpenAI audio API on a `:tools` image; and v3.11 turns the same track outward, letting the
hub [configure the fleet](#configure-the-fleet-not-the-boxes-v311) within what each operator already
allowed, and v3.12 uses that seam for the thing it was shaped for: [a corpus on every
node](#a-corpus-on-every-node-v312), assigned from one place, with ownership recorded so the hub
cannot overwrite what it granted. **v3.13 closes the track**: the
[console](#driving-all-of-it-from-one-page-v313), the Prometheus series and the docs pass that make
six releases' worth of capabilities, tools, audio, profiles and per-node corpora operable by someone
who did not write them. **v3.14 opened the image track** — [text to image](#text-to-image-v314) on
OpenAI's Images API, a fifth `:diffusion` image, and the capability seam carrying a whole new
modality with no protocol change at all — and **v3.15 gave it a clock**: [async
jobs](#a-job-that-takes-two-minutes-v315) with per-step progress, cooperative cancellation and
results that live for five minutes and are read once. **v3.16 makes it a
[catalogue](#the-catalogue-v316)**: six models at the time, quantization that fits a 20B transformer
and its 8.3B text encoder on one consumer card, a **VRAM budget you declare rather than one we
guess**, hub-driven weight pulls, and a licence consent per model — because two of them are not ours
to accept for you. **v3.17 ships the model the track was asked for**:
[360° panoramas](#360-panoramas-v317) from a rank-128 LoRA over that 20B base, with the projection
*declared* rather than guessed from an aspect ratio, a measured seam, and a hand-written WebGL
viewer. **v3.18 lets you change a picture** rather than only make one:
[inpainting, img2img and variations](#editing-a-picture-v318) as their own capability kind, with the
mask convention converted where a pixel may actually be read and a strength knob that bills the steps
it ran. **v3.19 closes the track** the way v3.13 closed the last one:
[one page](#one-box-one-card-a-picture-a-panorama-an-edit-v319) that shows what each node can
generate, what it is generating *right now and at which step*, what it refused and *why*, and a
cancel button — plus the series to alert on and a walkthrough somebody can follow top to bottom.

Six releases, a whole new modality, and still **zero new dependencies**: PyTorch is a child process,
not a package.

**v3.20 through v3.22 changed nothing InferHub does, and said so.** v3.20 split a 2 984-line
`CLAUDE.md` — roughly 64 000 tokens loaded into every agent session before a question was asked, 88%
of it decision history — seven ways along the directory tree, because that is what the loader keys
on, and split one 1 243-test project into four suites you can run one of. `ContextContractTests`
holds every decision block to existing **exactly once**, under a line budget, because prose has no
compiler; the same pass found CI one path away from going green having run zero tests. v3.21 is the
one with a feature in it: [an upload past 25 MB streams *through* the
hub](#uploads-larger-than-25-mb-v321), 64 KB at a time into the node's scratch file, instead of being
buffered in it — off by default, and a streamed job is never retried on another node, because a
client's socket cannot be rewound. v3.22 gave the build briefs the treatment the instructions got: a
brief is written the day its phase starts, and the argument behind a decision lands beside the code it
governs rather than in a plan that is two phases stale by the time anyone reads it.

**v3.23 lets you close that seam** — [and only if you ask](#360-panoramas-v317). We measured the flaw
for six releases and refused to fix it, because a repair nobody asked for is a second pass they did
not watch and would be billed for. What changed is the asking: an operator permits a mechanism, a
request chooses one, and the cheap one costs no steps at all.

**v3.24 lets a job survive the hub that made it** — [if you say so](#a-job-can-survive-a-restart-if-you-say-so-v324).
A restart used to turn a job id from thirty seconds ago into a `404` byte-identical to one that never
existed. Writing the job down is a file write; the release is the list of things durability may *not*
do — extend retention, survive a read, resume your job (nothing durable holds a prompt), or go in the
database.

**v3.25 makes the fleet render video** — [`POST /v1/videos`](#text-to-video-v325), and it is
OpenAI's own API rather than one we invented. Phase 47 built InferHub's async image surface because
OpenAI has no asynchronous *Images* API to adopt; it has an asynchronous *Videos* API, so this
release adopts it and adds nothing. One model — `wan-t2v-1.3b`, Apache-2.0, 480p, 2–5 seconds — over
**the same queue, the same cancel, the same read-once retention and the same optional durability**
v3.15 and v3.24 already built. Still zero new `PackageReference`s: the encoder is a static ffmpeg
binary inside a Python wheel, reached through the same child process as everything else.

**v3.26 gives that surface a catalogue** — [three models instead of one](#three-models-since-v326-and-four-things-worth-knowing-about-all-of-them).
`wan-t2v-14b-720p` at 720p and `cogvideox-2b` at **8 fps** are what make the fields a catalogue of one
could not test: `fps` is now required and its old fallback of 16 is gone, because encoding
CogVideoX's 49 frames at twice their rate is not an error — it is a clip that plays at double speed.
The 14B entry is also the first recipe this project ships that **does not fit a 24 GB card**, which
is the VRAM gate working: such a node never declares it, so nobody meets the ceiling mid-render.

**v3.27 made the video track visible, and v3.28 found it had never worked.** v3.27 gave the console a
[Video panel](#watching-one-from-the-console) that drives `/v1/videos` — the routes an SDK calls —
plus exactly one client-scoped listing route of its own; it put a `media` label on the image series
instead of minting a second family, reported *why* a video recipe is not offered, and made
`VideoSecondsPerDay` a gate beside `MegapixelStepsPerDay`. v3.28 shipped no feature: it was the day
every published image was pulled onto one box with a real card and driven, and it found that **no clip
could be generated through any of the three releases before it**. The diffusion manifest never
declared `video`, so the operator's ceiling — correctly — threw the worker's claim away; behind that,
`ftfy` was missing from the image, and so was `peft`, which meant `qwen-360` could not load at all.
Every test passed, because the fixtures declared their own manifests. The first clip ever rendered and
watched was 81 frames at 832×480 in 378 s, and `Dispatcher:TimeoutSeconds` still defaults to 300 —
documented with the measured figures rather than raised, because one number covered every kind of job
(until v3.54 split it per capability — `Dispatcher:Deadlines`).
A green suite describes the fixture; only the artefact describes the release.

**v3.32 speaks Gemini's own `:generateContent`, and reading the docs on the day found it is now the
*legacy* one.** [`Type: "gemini"`](#gemini-v332) is the third dialect behind the seam — still
hand-rolled, still zero new packages. Google's current documentation recommends their newer
Interactions API for new work and says `generateContent` "remains fully supported" with no removal
date; this release targets it deliberately, because Interactions' value is the agentic, stateful
surface InferHub is not, and `:generateContent` is what Vertex AI and every gateway in between also
speak. What the native dialect buys is the numbers: **`promptTokenCount` already contains the cached
tokens** here, where Anthropic reports them beside the input count — the same arithmetic would be
wrong in opposite directions, so neither is adjusted — and **thinking tokens are billed as output
while sitting outside the answer's count**, which is why `ThinkingBudget` exists rather than a sum
this hub invented. Streaming usage is cumulative, so counts are taken and never summed, for the
second vendor running; `?alt=sse` is not optional (without it the endpoint answers with a JSON array
and an SSE reader simply waits); and a prompt the safety filters refuse arrives as a **200 with no
candidates**, which is the third success status in this track that is not one. **v3.32.1 adds a
fourth, found by running the published image**: a streaming response that is not SSE at all — a
block delivered before the stream starts, or the JSON array you get when `alt=sse` does not reach
the vendor — had every line skipped and produced an empty answer marked `done: true`. It now throws
and names which of the two it was.

**v3.31 speaks Anthropic's own `/v1/messages`, not their OpenAI-compatibility endpoint.**
[`Type: "anthropic"`](#anthropic-v331) is the first *real* second dialect behind the seam — hand-rolled
over `HttpClient`, still zero new packages — and the reason to write one is the number you get back:
Anthropic reports four token counts, the compatibility layer flattens them into two, and the first
question anyone asks is why `/api/admin/usage` disagrees with the invoice. Four wire facts were read
from their docs on the day rather than recalled, and two of them contradicted the first draft of the
plan: `message_delta` usage is **cumulative** (so counts are taken, never summed — `message_start`
already carries `output_tokens: 1`), and there is **no `[DONE]` sentinel** — the stream ends at
`message_stop`. `max_tokens` is required by the vendor and has no Ollama equivalent, so it is declared
per provider; an unknown SSE event is skipped rather than fatal; and an `error` event mid-stream is
raised rather than ending the response as a 200 that looks finished.

**v3.30 adds OpenRouter, and it cost no new dialect — which is the point.**
[`Type: "openrouter"`](#openrouter-v330) speaks the same OpenAI wire format the seam already spoke,
so what the type actually buys is the part that was never the dialect: a base URL you need not type,
a model map checked at boot against OpenRouter's `vendor/model` id shape, and attribution headers
that are **absent unless you set them**, because they list your deployment on a vendor's public
rankings and that is not a thing this hub volunteers on your behalf. Two bugs fell out of reading
their docs, and both were live for *every* OpenAI-compatible upstream: an `error.code` that is a
number instead of a string made every failure arrive as a wall of raw JSON, and an error that
happened mid-stream ended the response quietly — 200, and it looked finished.

**v3.29 gives the cloud upstream a name — and lets there be more than one of them.**
[Named providers](#named-providers-v329) turns the single anonymous `Fallback:` upstream into a map:
OpenAI with one key, OpenRouter with another, a vLLM box on your own network with none, each with its
own models and its own trigger. The consent model is untouched — a model absent from every `ModelMap`
is still never sent anywhere — and **one model may be claimed by exactly one enabled provider**, with
a second claim failing startup by name, because which vendor receives a prompt is not something this
hub will decide by configuration ordering. A deployment that keeps its `Fallback:` block behaves
byte-identically, header included. This is the first of eight releases that end with Anthropic and
Gemini speaking their own dialects and a request being *routed* to a provider rather than falling
into one; zero new `PackageReference`s, and there will be none in the other seven either.

**v3.33 is what the four before it were building towards: a provider becomes a routing target.**
Until then a vendor was only ever asked *after* the fleet failed, so "serve `smart` from Anthropic
while my own boxes stay busy" was not a sentence the config could say.
[`Policy`](#a-provider-as-a-routing-target-v333) is `Trigger` with two more values — `prefer` asks the
provider first with the fleet as backstop, `only` asks it always — `ModelPolicy` overrides it per
model, and a `Policy` and `Trigger` that disagree fail startup naming both. `X-InferHub-Provider`
steers one request and can only ever narrow: a provider id serves only if it already claims the model,
`node` keeps that one prompt off every vendor, and a wrong steer gets the same sentence whether the id
is unknown, parked or mapping something else, so a key cannot enumerate your vendors by probing. **The
backstop is the policy's answer, not the error's**: a failing `prefer` may fall back to a node, a
failing `only` is a `502`, because answering from different weights than the caller asked for,
silently, is the one failure that looks like a success. Provider-claimed models now appear in
`/api/tags` and `/v1/models` with a `null` digest and size and no vendor named — until then a mapped
model was one a client could call and could not discover.

**v3.34 puts five releases of provider work on a page.** The [Cloud providers
panel](#seeing-it-the-console-panel-and-the-series-v334) shows every place a prompt can go — policy,
credential, claimed models, dispatches, failures and **the vendor's own sentence about the last one**
— and it is the one panel that stays visible when empty, to say *nothing leaves your machines*.
`inferhub_provider_info` exists before any traffic, which is the only way "no vendor configured" and
"a vendor configured that has served nothing" stop being the same silence; `inferhub_provider_refused_total`
carries no label at all, because a label taken from a caller's header is cardinality anybody with a
key can mint. The vendor's error text is treated as content: held once per provider, in memory,
admin-gated, never a label.

**v3.35 gives the node the three dialects the hub got in v3.30–v3.32.** `Backend:Type` is now
`ollama`, `openai`, `openrouter`, `anthropic` or `gemini`, composed from the same `InferHub.Shared`
code rather than a second implementation, so a GPU-less box becomes a private, authenticated,
RAG-capable [front end to a vendor](#inference-backends), meshed or solo. **One node is one upstream**
and the node never grows a router — *the hub chooses, the node serves*. An Anthropic-backed node
declares `chat` and not `embed`, so an embedding request is a `503` at the hub before the hop rather
than a failure inside a job; a vendor-typed node with no allowlist refuses to boot, because OpenRouter
lists 419 model ids and a node reporting the catalogue would tell the router it can chat with an image
model.

**v3.36 tells the hub what the node already knew.** Since v3.4 a node whose Ollama had died reported
zero models, which unrouted it and turned a request for `llama3` into `404 model not found` —
confident, specific, and sending an operator to pull weights already on the disk. Now the node's
`healthy` / `unreachable` / `wedged` verdict [rides the heartbeat](#keeping-the-local-ollama-alive-v34):
the model stays listed, the request is a `503` naming the backend, and recovery is the next heartbeat.
`Ollama:Supervisor:Watch` is on by default and restarting still is not — asking a server whether it is
alive needs no consent; bouncing one does. Driving the published image then showed the fix holding
for six seconds before a timed empty model report brought the 404 back. **v3.36.1** made the hub hold
an empty list from a node that has declared itself sick; **v3.36.2** fixed the root, because the empty
report usually arrived *before* the verdict: a backend that could not be asked now returns null rather
than an empty list, since a failure reported as data is indistinguishable from a box whose weights
were deleted. Ninety seconds of the right answer on the image, where v3.36.0 gave six. That closes the
eight-release provider track, bar its verification day.

**v3.37 answers while it is still speaking.** [`stream_format`](#speech-that-starts-before-it-is-finished-v337)
— OpenAI's own field, both values — streams `wav` and `pcm` as Piper makes them, split at 16 KiB so
every frame fits under SignalR's 32 KB default, because exceeding that limit kills the connection
rather than the message and v3.10.0 shipped dead on arrival for exactly that reason. On the published
image the first byte left in **0.205 s** against 1.228 s buffered, for the same total: nothing got
faster, the first byte just left earlier. A streamed wav carries `0xFFFFFFFF` in its length fields;
the draft claimed `ffprobe` would report a nonsense duration, running the image showed it reads the
correct one from the byte count, and the sentence was corrected everywhere before the blog post went
out.

**v3.38 lets a node run Postgres** as [its own vector provider](#the-engine-the-secret-and-the-disk-stay-the-operators).
The refusal it replaced was right about the wrong thing: `Npgsql` could never go into
`InferHub.Shared`, which is still an empty `<Project>` with zero packages — so `PostgresVectorStore`
moved into a new `InferHub.Shared.Postgres` that both hosts reference, one store rather than two, and
`InferHub.Node.csproj` took its first deliberate `PackageReference` and says so. There is no
`credentialRef` path for it, because a connection string already carries its own password.
**v3.38.1** followed the same day: none of the five Dockerfiles copied the new project in, which a
from-source build never notices.

**v3.39 lets an operator say the sentence routing could not**: keep this box answering chat, just not
with the 70B somebody staged on it for testing. `POST /api/admin/nodes/{id}/models/{model}/disable`
and `…/enable` change only what the node *declares* — nothing on disk, no restart, no un-pull — so the
router needed zero changes to honour it. Re-enabling runs a VRAM precheck estimated from the disk size
Ollama reports and blocks when it does not fit; it is the one refusal here that ships with an override,
`force=true`, because it gates on a guess rather than a fact somebody declared, and the response always
says which of the two happened. Collection `assign`/`unassign` got the same treatment, with a `409`
naming the owner rather than a silent re-parent. (It shipped without release notes of its own, and
v3.40's say so rather than backfilling one from memory.)

**v3.40 fans one query out to several corpora** — hub-owned and node-owned, mixed — through
[`POST /api/retrieve/federated`](#federated-retrieval-across-corpora-v340). Each name runs the exact
single-collection path, the ranked lists are fused by Reciprocal Rank Fusion keyed on
`(collection, id)` so two corpora's chunk `"1"` never merge into one scored entry, and `sources[]`
names every collection's outcome: `ok`, `timeout`, `unavailable` or `not_found`. "Three matches, one
source timed out" is a real answer; hiding the timeout would make partial coverage look like
completeness.

**v3.41 and v3.43 teach the fleet to flip that toggle itself.** The
[auto-scaler](#auto-scaling-enabling-and-disabling-a-model-without-an-operator-v341-v343) re-enables a
model drawing refusals on a node that already holds it disabled, through the same precheck a human's
call runs and never with `force=true`; v3.43 adds the other direction, disabling a `(node, model)` pair
idle past `IdleMinutes` unless it is the last node routing that model, and never in the first
`MinUptimeMinutes` after a restart, so silence after boot is not read as idleness. The first trigger
v3.41 wrote read the cloud-fallback counter, and reading the routing code before tagging showed it
could never fire: burst asks whether a node *holds* a model, and a disabled model is still held. The
signal it needed — the `503` naming the missing capability — was logged and counted by nothing, so
v3.41 added the counter. Both directions are off by default and dry-run when on: the first thing to
turn on is the log line, not the write.

**v3.42 lets a node-owned corpus outlive its node.** An admin assigns a
[standby](#a-node-owned-collection-can-survive-its-owning-node-v342); the hub relays the primary's
snapshot and every later write to it without ever holding a copy itself, and after a grace period of
confirmed absence — not a reconnect blip, not a redeploy — the standby is promoted through the same
profile assignment an admin would use. There is no automatic failback, and it covers the `local`
provider only.

**v3.44 lets a tool manifest's `command` be [keyed by platform](#tools-on-a-node-v39).** Investigating
"Windows tool workers" found the runtime was already plain `System.Diagnostics.Process`; the whole gap
was one JSON field. A manifest with no branch for this OS is refused by name and the node stays up.
The shipped `whisper.json` and `piper.json` gained no Windows branch, because that would be a claim
about a Windows venv nobody built.

**v3.45 ships the reranker the `IReranker` seam was written for in v2.6.**
[`Retrieval:Rerank=cross-encoder`](#a-dedicated-cross-encoder-reranker-v345) routes to
`sentence-transformers`' `CrossEncoder` over BAAI's `bge-reranker` family — four models, one new
`rerank` manifest, on the existing `:tools` image — instead of a chat model asked to score passages it
was never trained to rank. It is the first tool worker that moves no file, so it needed no new route:
`POST /api/tools/{capability}` already spoke JSON in, JSON out. Running the worker for real deadlocked
it on the first request, every time — a lazy import of numpy's native extension on a request thread
while the main thread sat in a blocking read — and the fix was to import once at boot, so `ready`
means ready. **v3.45.1** followed within hours: both options validators still refused `cross-encoder`,
so a node configured exactly as the docs said would not start. Pulling the published image was the
first thing that ever went through `ValidateOnStart`.

**v3.46 pushes what `/metrics` already serves** to an [OTLP collector](#otlp-push-exporter-v346) —
Grafana Cloud, Honeycomb, Datadog, the reference `otelcol` — for an operator with no Prometheus server
to scrape. It reads the scrape's own exposition text back and posts it as OTLP/HTTP JSON, so there is
one source of truth rather than two places to remember a metric; the OpenTelemetry SDK was declined
for the protobuf and gRPC it brings. A failed push is dropped, not queued: a stale number sent late is
the past reported as now.

**v3.47 adds the one ceiling a coordinator cannot even see.** `Node:ResourceLimits` caps how much of
its own CPU and GPU a box lets itself be routed to consume. Every other node-side limit is one a hub
profile can narrow further; this one is not on the wire, so a coordinator — trusted or compromised —
cannot set it, raise it or read it. Over `MaxCpuPercent` or `MaxGpuPercent` for `SustainedPolls`
consecutive polls, a meshed node withdraws from new placement exactly the way an unhealthy backend does
and a solo node answers `503` + `Retry-After`; nothing already running is touched. `HardCpuCapPercent`
is a real Windows Job Object rate limit on tool workers, and the node serves its own loopback-guarded
page at `/api/admin/resource-limits` whose saves take effect within one poll, no restart. (v3.47.0
failed its own context-contract test on a mistyped pointer; **v3.47.1** is the one to run.) The
published-image check found a methodology trap rather than a bug: on Docker Desktop, load on the
Windows host never registers inside the container, because its `/proc/stat` belongs to the VM.

**v3.48 makes "this is not a sandbox" optional.** A manifest may name
`"sandbox": { "mode": "bubblewrap" }`, and its worker gets [read-only access to its own tree and the
base OS, read-write access to the scratch directory and nothing
else](#this-is-not-a-sandbox-unless-you-ask-for-one-v348), and no network unless `network: true`.
Linux only, with no unsandboxed fallback: silently running unsandboxed what an operator asked to
sandbox is the one failure it exists to prevent. Running it for real found three things the `bwrap`
manual does not warn about — merged-usr symlinks, bind order, and `--die-with-parent` SIGKILLing
workers because Linux ties it to the *thread* that forked, which .NET recycles — and the last was
dropped rather than papered over, leaving a named orphan gap on an unclean node exit. No shipped
manifest is sandboxed yet; what changed is what a worker can *see and reach*, not what it can *do*.

**v3.49 adds a second `speak` engine, and with it a sixth image.**
[`beleata74/bg-tts-v5`](https://huggingface.co/beleata74/bg-tts-v5) is a 250.8M-parameter Bulgarian
model over NVIDIA's NanoCodec — nothing Piper's `.onnx` shape fits — served from
`inferhub-node:tts-bg` as `bg-tts-v5-spk0` and `bg-tts-v5-spk1`: two model names over one loaded
checkpoint, because a model name that pins the speaker cannot drift the way a `voice` field could. It
is its own image rather than a flag, because NeMo's pinned torch beside `:diffusion`'s is two CUDA
builds asking whose pin wins. The 2.9 GB checkpoint is placed by hand and only the small codec is
fetched; streaming and `speed` are each refused by name. Running the vendored upstream code found two
bugs its own example never hit, the reranker's loader-lock one import deeper, and NeMo's logger
writing a bare line onto the worker's protocol stdout.

**v3.50**, at the top of this section, gives a desktop its card back — and its first draft released
Ollama by unloading everything resident. The box it was about to run on had a 22 GB model loaded
through that same Ollama by another program. So the node records every model it sends a request for
and unloads only those, which is the difference between a mode that shares a desktop and one that
merely occupies it.

**What is still open** is mostly a list the releases wrote about themselves. **Phase 68, the provider
verification day, is parked awaiting vendor keys**: every dialect from v3.29 to v3.35 has been driven
against stubs and recorded payloads, and the checks that need one real key per vendor have not been
started — until they are, "the node speaks Anthropic" is a claim about translation, not about a
conversation anybody has had. Five releases name a live drill still owed: a `wedged` backend end to end
(v3.36), a two-node standby-and-`docker kill` (v3.42), scale-in on a real idle fleet (v3.43), the
cross-encoder through a full coordinator-plus-node retrieval pipeline (v3.45), and a throttled node's
traffic actually rerouting (v3.47). (v3.50's, a real CUDA worker switching under `Node:OnDemand`,
was run on v3.52's `:all` image: Ollama, `sd15` and Whisper took a 3090 Ti in turn.) A
few gaps are design rather than debt: no shipped tool manifest runs sandboxed until its cache
directories are audited, and seccomp and UID remapping are out of scope; a standby covers only the
`local` provider; the OTLP exporter skips histograms. Beyond those, the two items the previous list
carried still stand — **active-active** multi-coordinator load sharing, and a fourth vector backend
(Milvus, Weaviate), which is the same shape as the third and will ship on real demand rather than for
the comparison matrix.

## Quick start

### Docker (recommended)

```bash
cp deploy/docker/.env.example deploy/docker/.env    # set three keys
docker compose -f deploy/docker/docker-compose.yml up -d
```

> **In Docker there is no loopback exemption.** Requests from your host arrive over the
> bridge network, not loopback, so the API keys are mandatory — unlike the from-source path
> below. See [deploy/docker/README.md](deploy/docker/README.md).

Images are published to GHCR for `linux/amd64` and `linux/arm64`:
`ghcr.io/dev-art-solutions/inferhub-coordinator` and `.../inferhub-node`.

#### Which image do I pull? (v3.13)

Four artifacts with no chooser is how somebody pulls 6 GB to run a 340 MB workload, or pulls the
small one and wonders where the audio went. All tags are under
`ghcr.io/dev-art-solutions/`.

| Pull this | Size | Arch | When it is the right one |
|---|---:|---|---|
| `inferhub-coordinator` | ~120 MB | amd64 + arm64 | The always-on host. No GPU, no inference engine — it routes. |
| `inferhub-node` | ~340 MB | amd64 + arm64 | You already run Ollama, vLLM, LM Studio or a hosted OpenAI-compatible endpoint and want a node in front of it. Also the right one for **solo mode** and for a **vector-store-only** box. |
| `inferhub-node:ollama` | ~4 GB | amd64 | You want *one* `docker run` on a GPU box with nothing installed on the host. Ollama runs inside the container, supervised. `:gpu` is an alias of the same digest — it works fine with no card. |
| `inferhub-node:tools` | ~6 GB | amd64 | The above, **plus speech**: Python, `faster-whisper` and `piper`, so `/v1/audio/transcriptions` and `/v1/audio/speech` work out of the box. |
| `inferhub-node:diffusion` | ~12 GB | amd64 | **Text to image** (v3.14+) and **editing** (v3.18+): PyTorch, `diffusers`, `bitsandbytes` and seven recipes — SDXL, SD 1.5, FLUX.1-schnell, Qwen-Image, SD 3.5 Medium, SDXL-Turbo and [`qwen-360`](#360-panoramas-v317) — so `/v1/images/generations`, [`/edits` and `/variations`](#editing-a-picture-v318) work out of the box. **You need a card.** |
| `inferhub-node:tts-bg` | — | amd64 | **Bulgarian speech** (v3.49+): PyTorch and NeMo's NanoCodec for [`bg-tts-v5`](https://huggingface.co/beleata74/bg-tts-v5), served on `/v1/audio/speech` as `bg-tts-v5-spk0` / `-spk1`. Does not stack on the others. **GPU, and the 2.9 GB checkpoint is placed by hand.** |
| `inferhub-node:colibri` | ~410 MB | amd64 | **A Mixture-of-Experts model bigger than your RAM, on a CPU** (v3.58+): the plain node plus [colibri](#colibri--a-model-bigger-than-your-ram-v358)'s engine, which the node launches. No card needed; mount a converted model at `/models/colibri`, or (v3.62+) a directory of them with `Colibri__Serve__ModelsDir`. |
| `inferhub-node:all` | ~11 GB | amd64 | **Everything on one card** (v3.52+): `:tools` and `:diffusion` in one node, with [on-demand](#a-card-that-is-also-your-desktop-gpu-v350) turned on, so chat, speech, images and video take turns on the card instead of fighting over it. For a box with **one card and no mesh**. **You need a card.** |

Three rules of thumb that save the mistake each way:

- **Do not pull `:tools` for chat.** It is `:ollama` plus ~1.5 GB of Python wheels you will never
  load. Every image above it does chat identically.
- **Do not pull `:ollama` to point at an Ollama you already have.** The bundled one would sit idle
  next to it — or worse, fight it for a port. Use the plain image and set `Ollama:Endpoint`.
- **`:diffusion` is the one image that does not stack**, and that is deliberate: it has no Ollama,
  no Whisper and no Piper in it. A card running a diffusion pipeline has no room for a chat model
  beside it, so bundling one would ship a combination we would then have to tell you not to use.
  Want both? Run two containers and let the coordinator route `image` to one and `chat` to the
  other — that is what capability routing is for. **Unless you have one card:** two containers on
  one card are two nodes, each sure the card is its own. That box wants **`:all`** (v3.52+), one node
  whose services take turns.

Whichever node image you choose, **mount a volume at `/data`**. Model weights, the node's stable id,
tool scratch and any corpus live there; without it every `docker run` re-downloads gigabytes.

### From source

```bash
# On the always-on host (no GPU needed)
dotnet run --project src/InferHub.Coordinator

# On each GPU machine (with Ollama already running locally)
dotnet run --project src/InferHub.Node

# From anywhere, talk to it like Ollama (remote calls need a Bearer token)
curl http://your-coordinator:5080/api/chat \
  -H "Authorization: Bearer YOUR_API_KEY" \
  -d '{"model":"llama3","messages":[{"role":"user","content":"Hello!"}],"stream":false}'
```

### Just a node — solo mode (v3.5+)

Both of the above run two processes so that one client can reach one backend. On a single
machine that is all ceremony and no routing, so since v3.5 the node can serve the same API
itself — no coordinator, no enrollment secret, no internet.

```bash
dotnet run --project src/InferHub.Node \
  --LocalApi:Enabled=true --Coordinator:Enabled=false
```

```python
# before — the fleet
client = OpenAI(base_url="http://hub.example:5080/v1", api_key=KEY)
# after — just the node
client = OpenAI(base_url="http://localhost:5081/v1", api_key=KEY)
```

That is the whole migration. Same request bodies, same responses, same streaming, same errors,
both dialects. Full details, and what solo mode deliberately does *not* do, are in
[Solo mode](#solo-mode--just-the-node-v35).

### One container, with or without a GPU (v3.7+)

The same thing again with nothing installed on the host — the bundled image carries Ollama
inside it:

```bash
docker run -d --name inferhub --gpus all \
  -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
  -e LocalApi__ApiKeys__0="$INFERHUB_API_KEY" \
  -v inferhub:/data -p 5081:8080 \
  ghcr.io/dev-art-solutions/inferhub-node:ollama

docker exec inferhub ollama pull llama3.2
```

Drop `--gpus all` and it runs on the CPU instead. See
[A node and its Ollama in one container](#a-node-and-its-ollama-in-one-container-v37).

## Solo mode — just the node (v3.5+)

InferHub had exactly one shape until v3.5: a coordinator somewhere always-on, and nodes on GPU
machines dialling out to it. That shape is right when you have a fleet and it is overhead when
you have one machine — and one machine is how most people start.

```jsonc
// src/InferHub.Node/appsettings.json
{
  "Coordinator": { "Enabled": false },
  "LocalApi": {
    "Enabled": true,
    "Urls": "http://localhost:5081"
  }
}
```

A solo node is the hub's formatting layer sitting directly on the node's executor, with the
routing layer removed — the hub translates a request, routes it, queues it, dispatches it over
SignalR and formats what comes back; solo does the first and last and skips the middle, because
there is nothing to route to. Both ends were already shared code, which is why tool calls,
vision and both dialects work here without being reimplemented.

### What it serves

| Route | Solo | Notes |
|---|:--:|---|
| `POST /api/generate`, `/api/chat` | ✅ | Blocking and streaming (NDJSON). |
| `POST /api/embed`, `/api/embeddings` | ✅ | |
| `GET /api/tags`, `/api/version` | ✅ | `/api/tags` honours `Node:Models:Include/Exclude`, the same filter the node reports to a hub. |
| `POST /v1/chat/completions`, `/v1/completions` | ✅ | Blocking and streaming (SSE). |
| `POST /v1/embeddings`, `GET /v1/models` | ✅ | |
| `POST /v1/messages` | ✅ | Anthropic's Messages API (v3.129+), blocking and streaming. `x-api-key` or Bearer. |
| `POST /v1/responses` | ✅ | OpenAI's Responses API (v3.130+), blocking and streaming. Nothing kept: `store: false`. |
| `POST /v1beta/models/{model}:generateContent` and the rest | ✅ | Google's Gemini API (v3.131+), also under `/v1/models/…`. `x-goog-api-key` or Bearer. |
| `GET /health` | ✅ | Open and unauthenticated, like the hub's. Reports `mode: "solo"`. |
| `GET /api/status` | ⚠️ | A **smaller, different** document with a `mode` discriminator — one node, its models, its in-flight count. No fleet metrics. |
| `X-InferHub-Retrieve` header | ⚙️ | **501** unless you turn on [retrieval](#retrieval-on-a-standalone-node-v36) (v3.6+). |
| `/api/collections/*`, `/api/vector/*` | ⚙️ | 404 unless retrieval is on (v3.6+). |
| `/api/admin/*`, `/metrics`, `/console` | ❌ | 404 — all need a fleet. |

`/api/status` deliberately does not return the hub's document with zeros in the fleet fields: a
dashboard reading `nodesEvicted: 0` from a process that has no concept of nodes is worse than
one that gets a 404 for a key that was never there.

### Retrieval on a standalone node (v3.6+)

A machine with a folder of documents and one GPU is the deployment that most wants RAG, so since
v3.6 a standalone node ingests, indexes and grounds its own answers — the same headers, the same
augmented prompt and the same `X-InferHub-Sources` citations as a coordinator, because it is the
same code rather than a second copy of it.

```jsonc
"Coordinator": { "Enabled": false },
"LocalApi": {
  "Enabled": true,
  "Retrieval": { "Enabled": true, "DefaultEmbeddingModel": "nomic-embed-text" }
}
```

```bash
# ingest
curl localhost:5081/api/collections/handbook/documents \
  -H 'content-type: application/json' \
  -d '{"id":"leave-policy","text":"Employees accrue 25 days of annual leave each year."}'

# see what retrieves, before you trust it
curl localhost:5081/api/collections/handbook/search \
  -H 'content-type: application/json' -d '{"query":"how much annual leave?"}'

# ground an answer
curl localhost:5081/api/chat -H 'X-InferHub-Retrieve: handbook' \
  -H 'content-type: application/json' \
  -d '{"model":"llama3","messages":[{"role":"user","content":"how much annual leave?"}],"stream":false}'
```

That adds `/api/collections/{c}/documents` (ingest, list, chunks, delete), the
`/api/collections/{c}/search` playground, the `/api/vector/{c}` data plane, and
`X-InferHub-Retrieve` on both dialects. Vector, keyword and hybrid modes all work, as does the
optional LLM reranker.

**It requires `Coordinator:Enabled=false`, and says so by refusing to start otherwise.** A node in
a mesh already holds vector replicas *derived* from its coordinator; giving that same process an
authoritative corpus of its own would put two sources of truth under one collection name — a
locally ingested document invisible to the fleet, and a hub that will happily overwrite it. There
is no safe configuration of that, so it is not offered, and it fails loudly rather than quietly
switching grounding off.

**No PDF.** The PDF text extractor ships with the coordinator only, so a PDF upload gets a clean
**415** telling you to convert the file or use a hub — never a silently bad extraction that fills
your corpus with plausible nonsense. **No external vector databases** either: the local store is
the only provider on a node. The corpus lives in `LocalApi:Retrieval:DataDirectory` (in Docker,
`/data/retrieval` — mount a volume or it is ephemeral).

### Two more things it deliberately will not do

**No admin API and no console.** There is one node and you are sitting at it. Model management
stays hub-driven; in solo mode it is `ollama pull` in the terminal you already have open.

**It is not a second kind of coordinator.** A solo node serves its own clients and nothing else.
Nothing about the fleet changes: the coordinator gained no code, meshed nodes behave exactly as
before, and the outbound-only rule that lets a GPU box sit behind NAT with no inbound rule is
untouched — solo mode adds a surface for *your own* clients, which is why it needs no hub at all.

### Auth, and the one place it refuses to boot

Off by default, and loopback when on. Loopback callers need no key (matching the hub's
`Auth:RequireAuthForLoopback`), so local `curl` just works.

**A non-loopback address with no keys fails startup, naming the key.** That is stricter than
InferHub usually is about somebody else's network, and the asymmetry is intentional: an
unauthenticated inference endpoint hands arbitrary compute on your GPU to anyone who can reach
the port, and the first sign of it is a bill or a melted card. `LocalApi:AllowAnonymous=true` is
the explicit override for a trusted network, and it warns on every boot.

This bites in a container, by design — the image binds a wildcard, so a containerised solo node
needs a key:

```bash
docker run -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
           -e LocalApi__ApiKeys__0=your-key \
           -e Ollama__Endpoint=http://host.docker.internal:11434/ \
           -p 5081:8080 ghcr.io/dev-art-solutions/inferhub-node
```

### Concurrency

`Node:MaxConcurrency` has always been *advisory* — a number the coordinator's router respects.
In solo mode nobody is respecting it, so it is **enforced locally**: over the cap a request waits
up to `LocalApi:MaxWaitSeconds` and then gets `503` + `Retry-After`, the same status and header
as the hub's queue, so existing client retry logic behaves identically. Unset means unbounded,
exactly as it does today.

### Both at once

`Coordinator:Enabled` and `LocalApi:Enabled` are independent. A fleet node with the local API on
is legitimate — useful for curling a node directly while debugging. Both **off** is a startup
failure naming both keys: a node that neither joins a mesh nor serves anyone is a typo.

## A node of your own, in a network or not (v3.76+)

A group of friends pools their machines into one network, and each machine is still somebody's
computer. v3.76 makes a node a unit of its own: it can be driven, watched and restarted on the box
without a hub, it can step out of the network while its owner uses it, and it can keep documents
the network never sees.

### InferHub Desktop

A control panel for one node, for Windows, Linux and macOS, released on its own `desktop/v*` tags
in this repository. On start it **attaches** to the node already on this machine (the Windows
service, systemd, a console). If it finds none, it offers to **run its own**: every package carries
a self-contained node, started by the app with its data in your user profile. Tabs: Overview (state,
engines, limits, the sharing switch), Activity (jobs now and recent — kind, model, local or
network, never a prompt), Models (pull, warm, unload, delete), Settings, Logs (live), Chat, and
Connection (a node elsewhere, or join a network). Closing the window keeps it in the tray; the tray
menu switches sharing. The Windows service's control token is readable by administrators only;
the app asks you to paste it rather than widening the file.

The packages are **not signed**. Windows SmartScreen and macOS Gatekeeper warn on the first run.

### The control API

The app drives `/api/control` on the node's local API (`LocalApi:Enabled=true`), and so can `curl`:

| Route | What |
|---|---|
| `GET status` | the node, its version, the network connection, sharing, engines, models, jobs now, whether a restart is possible |
| `GET activity`, `GET events` (SSE) | jobs running and the last 200 finished; engine, connection and sharing changes as they happen |
| `GET logs`, `GET logs/stream` (SSE) | the node's own log, the last `Control:LogLines` lines |
| `GET`/`PUT settings` | the keys you may change, their values (secrets masked), and `{"set":{…},"remove":[…]}` written to `node.local.json` — after the node's own validators accept the result |
| `PUT sharing` | `mode` (`always`, `idle`, `paused`), since 3.77 `hours`, `timeZone`, `dailyNetworkMinutes`, and since 3.78 `models` (`{"include":[…],"exclude":[…]}`) — any of them; what is left out keeps its value |
| `POST restart` | drain, then exit with code 75 for whatever starts the node again; `409` with the reason on a bare console |
| `POST models/{name}/pull\|warm\|unload`, `DELETE models/{name}` | what the hub's model commands do, from here |
| `POST engines/{name}/start\|stop`, `POST catalog/{colibri\|strata}/{model}/load\|unload` | the same for engines and catalogues |

**Every route needs `Authorization: Bearer <token>`, loopback included.** The token is
`Control:Token`, or one generated at boot into `<Node:DataDirectory>/control.token`. A caller off
this machine is refused unless `Control:AllowRemote=true`, and still needs the token.

### Sharing: always · idle · paused

`Node:Sharing:Mode` decides whether the node takes **new** network jobs. `idle` pauses the moment
this machine runs a job of its own through the local API and resumes `Node:Sharing:IdleSeconds`
(120) after the last one. A paused node stays connected and its models stay visible, and the hub
routes around it. A network job already running finishes. A coordinator older than 3.76 cannot hold
a pause. The node then keeps taking that coordinator's jobs, and its status says so.

### Sharing hours and a daily allowance (v3.77+)

Two more of the owner's terms, both live, both in `always` and `idle` mode (`paused` is paused at
any hour):

```json
"Node": { "Sharing": {
  "Hours": ["mon-fri 18:00-08:00", "weekends all day"],
  "TimeZone": "Europe/Sofia",
  "DailyNetworkMinutes": 120 } }
```

- **`Hours`**: when the node shares. Each line is days (`mon`, `mon-fri`, `sat,sun`, `daily`,
  `weekdays`, `weekends`), then `HH:mm-HH:mm` or `all day`. A window belongs to the day it starts
  on, so `fri 22:00-06:00` runs into Saturday morning. Windows that touch merge into one. No lines
  means any hour, which is how 3.76 behaved. A line that does not parse stops the node from starting
  and is refused by the control API, with the reason.
- **`TimeZone`**: the zone the hours and the day are in, as an IANA or Windows id. Unset, it is the
  machine's own zone.
- **`DailyNetworkMinutes`**: how many minutes of network jobs the node runs in a day. Each job
  counts separately, so two at once use the minutes twice as fast, and your own local work never
  counts. The minutes renew at midnight. The day's usage is saved in
  `<Node:DataDirectory>/sharing-usage.json`, so restarting the node does not give the network a
  fresh day. `0` (the default) means no limit.

When the hours close or the minutes run out, the node's sharing goes paused with a reason and the
time it resumes (`"outside its sharing hours; shares again Sat 22:00"`). The hub stops routing to
it and shows the reason as a pill in the console. A network job already running finishes. Set the
terms with `PUT /api/control/sharing {"hours":[…],"timeZone":"…","dailyNetworkMinutes":120}`,
or on the desktop app's Overview tab. `GET /api/control/status` shows them under `sharing`, with
`allowance.usedSeconds`, `leftSeconds` and `resetsAtUtc`. No hub change is needed: a 3.76 hub
already holds the pause, because it is the same report.

### Models kept for this machine (v3.78+)

The owner decides which of the node's models the network may use. Use it when, for example, the big
model is for your own work and the small one may serve anybody. The setting is live:

```json
"Node": { "Sharing": { "Models": { "Exclude": ["qwen3:32b"] } } }
```

- **`Exclude`**: every model except these. **`Include`**: only these. Names are matched the way
  `Node:Models` matches them, ignoring case. Leave both empty (the default) and the network may use
  every model, which is how 3.77 behaved. A name in both lists stops the node from starting and is
  refused by the control API.
- **A kept model is not paused, it is absent.** The node never reports it to the hub, so no
  coordinator of any version routes to it, lists it in `/api/tags` or names it under a
  capability. A request for it at the hub is a `404` naming the model, as for any model no node
  has.
- **It is still yours.** The local API lists and serves a kept model, and so do the control API
  and the desktop app. `Node:Models` still decides what the node serves at all.
- **A change reaches the hub at once.** The node re-reports its models the moment the list
  changes, so there is no waiting for the next refresh. A network job already running on a model
  you have just kept finishes.

Set it with `PUT /api/control/sharing {"models":{"exclude":["qwen3:32b"]}}` (`[]` clears a
list), or with the **Shared** box beside each model on the desktop app's Models tab.
`GET /api/control/models` and `/status` say `"shared": true|false` for each model (left out
for one `Node:Models` leaves out, which nobody is served), and
`status.sharing.models` shows both lists.

### Will it fit? Choose a context, get the engine (v3.79+)

Paste a model and say how much context you need. The node answers with which of its engines can
run the model, where the model would sit (all on the card, the experts in RAM, split, the CPU,
read from disk), and the arithmetic behind each answer. Then it installs the model on the engine
you pick, with that context.

```http
POST /api/control/fit          {"link": "unsloth/Qwen3-Next-80B-A3B-Instruct-GGUF", "context": 32768}
POST /api/control/fit/install  {"link": "…", "engine": "llamacpp", "variant": "Q5_K_S", "context": 32768}
```

- **The link** can be a Hugging Face repo or file (`owner/repo`, `…:Q4_K_M`, a `huggingface.co`
  URL) or a model in Ollama's library (`qwen2.5:7b`, `ollama.com/library/…`). The node reads the
  model's GGUF header with a Range request, a few megabytes and never the weights. For a
  checkpoint it reads `config.json`; for a Strata repo, Strata's own size table. Looking at a
  Hugging Face model needs `HuggingFace:Enabled`, as downloading one does.
- **The estimate** adds three things: the weights, the KV cache for your context (from the
  model's layers, KV heads and head size, with hybrid and MLA models counted correctly), and a
  working reserve. It compares the total with the NVIDIA cards, the RAM and the free disk where
  that engine keeps its models, each lowered by your limit for the runtime
  (`Node:ResourceLimits:Engines`). It is conservative: on a 0.5B model at 32K context, llama.cpp
  used 880 MiB against an estimate of 1.7 GiB. Each option also says the largest context it holds
  at all and the largest that fits wholly on the card.
- **An engine is offered only if it can load the model.** Ollama and llama.cpp run a GGUF
  (Ollama cannot pull a GGUF split into several files). colibri runs a mixture-of-experts
  checkpoint, which it converts. Strata runs only its own repos. Only llama.cpp can keep a
  mixture-of-experts' experts in RAM while the rest sits on the card, which is often the fastest
  way to run a model too big for the card. Options are ranked by where the model sits, then by
  quality up to about six bits a weight. Quants below three bits rank lower, and those below two
  rank lower still.
- **Strata and colibri plan for themselves, and are asked.** For a Strata repo the node runs
  Strata's own planner, the size table and recommendation its setup and app use, with this PC's
  RAM and VRAM lowered to your limits. Strata's verdict for each size is the answer, and its
  recommended size comes first. For a colibri model already on the node, the node asks
  `coli plan --json`: how much goes on the card (the dense layers and the hot experts), how
  much in RAM, how much stays on disk. For a model not yet converted, the estimate follows what
  colibri does with a card.
- **colibri on the GPU:** set `Colibri:Serve:Vulkan=true` (also in the desktop's Settings).
  colibri then puts the dense layers and a hot-expert tier on the card. GLM-5.3-Flash (321B) on
  an RTX 3090 Ti: 4.3 GiB of dense layers and a 17 GiB expert tier on the card, and a warm answer
  in 8 s against 25 s on the CPU. A CUDA build of colibri uses the card by itself.
- **The context goes with the install.** Strata gets `setup.py --context`. A llama.cpp model gets
  `ctx-size` in its preset, and choosing a new context for a model already here restarts the
  router to apply it. A colibri model gets `coli serve --ctx` at every launch. An Ollama model
  gets `num_ctx` on every request that does not set its own, kept in
  `<DataDirectory>/model-contexts.json`.
- **Checked on a GPU** (RTX 3090 Ti), estimate against what the engine took. The estimate is an
  upper bound, typically 0.6–1 GB over: llama3.1 8B in Ollama at 64K, 14.1 GB estimated against
  13.3 GB used. llama.cpp's own `llama-fit-params` agreed with the placement in every case: an
  8B at 32K all on the card, a 35B-A3B mixture-of-experts at 64K all on the card at the edge, a
  70B split with 47 of 80 layers on the card. Models with sliding-window layers (gpt-oss) are
  counted at the full context, so they come out about 2 GB over.
- An option that does not fit is refused unless you send `"force": true`.

In the desktop app (0.4.0), this is **Check fit…** on the Models tab.

### Browse models that fit (v3.80+)

What is trending and popular on Hugging Face and in Ollama's library, with what fits this machine
first. Each model opens Check fit, where you choose the context and install it.

```http
GET /api/control/fit/catalog?source=all&sort=trending&kind=text&q=qwen&limit=30&fitsOnly=false
```

- **`source`** is `all`, `huggingface` or `ollama`. **`sort`** is `trending`, `downloads` or
  `newest`; Ollama's library has no trending order, so its popular one is used. **`kind`** is
  `text` or `vision` (a model that also reads pictures).
- **The order is by where the weights alone would sit**: on the card, card + RAM (a split, or a
  mixture-of-experts with its experts in RAM), RAM on a machine without a card, size unknown, and
  too big. Within each class, the sources' own order. It is measured against the same usable
  VRAM and RAM, with your limits, that Check fit uses. It does not count a context. That is chosen
  in Check fit, where a model "on the card" may turn out to need RAM too at 128K.
- **A Hugging Face repo is sized by its files.** The node reads each repo's file list (one small
  API call, not the model) and sizes every quant by its real bytes. LoRAs, importance matrices and
  draft models beside a model are not counted as quants of it. **An Ollama model** is sized by its
  tags at 4-bit (`7b`, `32b`, `8x7b`). Each entry opens at the largest size that fits best, and
  the others are listed with their own class.
- **Consent per source**, as for Check fit: Hugging Face only with `HuggingFace:Enabled`, Ollama's
  library only on a node with an Ollama engine. A source that fails or is off says why in
  `sources`, and the other source is still listed. Lists are kept ten minutes.
- **Nothing downloads from the list.** Ollama's library has no API; the node reads its web page
  and says so, rather than showing an empty list, if the page changes.

In the desktop app (0.5.0), this is **Browse models…** on the Models tab.

### Models from the coordinator (v3.81+)

A node far away (a VM, a box in another room) can let its coordinator do what the app does on it:
browse, check fit and install. The hub asks the node; the node answers with its own estimate and
decides by its owner's terms.

```http
GET  /api/admin/nodes/{id}/fit/catalog?source=all&sort=trending&kind=text&limit=30
POST /api/admin/nodes/{id}/fit          {"link": "unsloth/Qwen3-8B-GGUF", "context": 32768}
POST /api/admin/nodes/{id}/fit/install  {"link": "…", "context": 32768, "engine": "llamacpp", "variant": "Q4_K_M"}
```

- **Off until the owner says yes.** `Node:Management:AllowFromHub` is `false` by default, and the
  Windows setup asks. While it is off, all three are a 403 with the node's reason. It is read live:
  the next request follows a change, with no restart.
- **The node's answer, not the hub's.** The catalogue and the estimate are the node's
  `/api/control/fit…` replies, passed through. The estimate adds `terms` (the owner's keys) and `hub`:
  for each option, whether the coordinator may install it and, if not, why.
- **The owner's disk terms.** An install from the hub must be no larger than
  `Node:Management:MaxModelGiB` on disk (no cap by default). It must also leave
  `Node:Management:KeepFreeGiB` free (20 by default) where that engine keeps its models. Over
  either limit, the node refuses with a 409 that gives the numbers. If the node cannot measure that
  disk, the install is refused while a floor is set.
- **The install is the pull you already know.** The node agrees to one option, with the context
  you chose. The hub then sends that pull as a model command, so its progress shows under *Command
  progress* like any other (`202` with the `commandId`).
- `/api/status` `nodes[].management` shows the terms the node connected with. In the console:
  **Model management → Models that fit** (choose the node, then *Browse* or *Check fit*, then
  *Install*).
- **Not covered by these keys:** the older hub commands (pull by name, a Hugging Face link, a
  Strata install), which behave as before. Hugging Face is still reached only under
  `HuggingFace:Enabled`.

### Picture and video models from a link (v3.115+)

*Check fit* now takes a link to a picture or video model too. These models are diffusers
repositories, the ones with a `model_index.json`. The node answers from its image and video recipes,
not from the text-model estimate.

```http
POST /api/control/fit          {"link": "Lykon/dreamshaper-8"}
POST /api/control/fit/install  {"link": "Lykon/dreamshaper-8", "engine": "diffusion"}
```

- **A recipe that already names the repository** is the answer as it is: the SDXL base repository is
  `sdxl`. The install is the recipe's own pull.
- **A fine-tune of a pipeline a recipe runs** gets a recipe written from that one. Dreamshaper 8 is a
  `StableDiffusionPipeline`, so it gets `sd15`'s sizes, steps and dtype. It also gets its own commit,
  licence and weights (fp16 files when every part has them). Its VRAM is `sd15`'s, scaled by the
  weights' bytes. When the model card names a base model a recipe pins (Juggernaut XL names SDXL), that
  recipe is the template.
- **Said, not offered:** a pipeline no recipe here runs (Kolors, Stable Cascade). Also refused: a
  repository that carries Python code, or one whose weights are only pickles (`.bin`). A recipe the
  node writes loads safetensors only.
- **The owner's switches, each named in the answer:** the `diffusion` tool must be running. Also
  needed: `Tools:AllowModelDownload`; the licence in `Tools:Image:AcceptedLicenses` unless it is
  permissive; and `Tools:Image:HuggingFaceToken` for a gated repository.
- **Nothing is written by looking.** The recipe is written at install, to
  `Tools:Image:AddedRecipeDirectory`. By default that is `<Node:DataDirectory>/recipes`, which is
  `/data/recipes` on the container, so an update keeps it. Then the model downloads, and it appears
  under `image` when it loads. From the coordinator (v3.81), the recipe is written only after the
  owner's disk terms allow it.
- A `:diffusion` node can now turn `HuggingFace:Enabled` on. Before, it had "nowhere to put a model".

Measured on the published 3.114.0 `-diffusion` image with this release's node on top (RTX 3090 Ti):
Dreamshaper 8 looked up in 3 s, installed, and made a 512×512 picture in 5 s. The card held 3.4 GB;
the recipe says 4 GB. Dreamshaper 7 was installed through a coordinator and generated through it.

### Across nodes: a model no node holds (v3.93+)

The first step to running one big model on several machines. Today it is an estimate: which
nodes together would hold a GGUF that none holds alone, and which layers each would take.
Nothing is installed or started yet.

```http
POST /api/admin/fit/group   {"link": "unsloth/DeepSeek-V3.1-GGUF", "context": 8192}
```

- **One node reads the model**, with its own estimate, and every other node says only what memory
  it has (`machine`, a new management operation). Only nodes whose owner set
  `Node:Management:AllowFromHub` are asked. The rest are listed in `asked` with the reason, and so
  is a node older than 3.93.
- **Each variant gets a plan.** If one node holds it alone, that is the answer, because one node is
  faster than any group. "Alone" is the same estimate *Check fit* shows for llama.cpp on that node.
  Otherwise the plan names the members, largest first, and gives each one whole layers in
  proportion to its card plus RAM. The **head** is the member with disk space for the file, because
  it sends the weights to the others.
- **`why` says what a split costs.** Every token visits each worker in turn, so the round trip
  between the nodes sets the speed, not the bandwidth. A member whose layers do not fit its card
  runs them on its CPU, and the group waits for it.
- **Measured in the shard lab** (`deploy/lab/shards/`: llama.cpp RPC in containers, a network
  shaped with `tc netem`). Split across three workers, an 8B wrote the same text as the whole
  model, character for character. Speed: 6.4 tok/s on an unshaped network, 6.0 on a LAN, 2.3 at
  a 30 ms round trip and 0.6 at 120 ms. The whole model on one container: 6.7.
- In the console: **Model management → Models that fit → Across nodes**.

### A node offers a slice of its memory to groups (v3.94+)

The owner says how much of the machine is for groups. The node then runs llama.cpp's own RPC
worker for it and keeps that memory away from its own models.

```jsonc
// node.local.json, the app's Settings tab, or PUT /api/control/settings — then restart the node
"Node": { "Shards": { "Enabled": true, "RamGiB": 24 } }
```

- **The worker is llama.cpp's `ggml-rpc-server`**, found beside the node's llama.cpp engine
  (`llama-server`), or named in `Node:Shards:Executable`. The Windows release of llama.cpp and
  winget ship it. The node starts it, restarts it if it exits, and stops it with the node.
- **It listens on `127.0.0.1` only, and there is no setting to change that.** llama.cpp RPC has no
  authentication. Other nodes will reach it through InferHub's own tunnel (the next release), never
  through an open port.
- **"Running" means it answered.** The node sends the worker the same handshake a llama.cpp head
  sends, and the answer carries the worker's RPC protocol. A group needs one protocol: llama.cpp
  from winget (b10424) speaks 5.0.0, a recent build (b12182) 8.0.1, and a head refuses a worker of
  another version. If the worker cannot start, its own words are shown, such as *Failed to create
  server socket* when another program holds the port.
- **The offer is reserved.** The node's own estimate (*Check fit*) no longer counts it: "24 GiB of
  RAM is offered to groups (Node:Shards), not counted for this node's own models". The group
  estimate counts **only** the offer for that node (`offer:ram`). A node that offered nothing is
  still counted whole, and the plan says which nodes those are.
- **Where to see it:** `GET /api/control/shards` on the node, the node's row in the console
  (*offers groups 24 GiB RAM · RPC 5.0.0 · running*), and the keys in the app's Settings tab.
- **What the worker does not do:** it has no memory limit of its own. A head sees the whole
  machine. What a member holds is the plan's layer split, which the hub will send when it runs a
  group (v3.96).

### Nodes reach each other's workers through a tunnel (v3.95+)

A worker listens on its own machine only. Other nodes reach it through the node's **tunnel**: TLS on
`Node:Shards:TunnelPort` (50053), where both ends show the certificate their coordinator issued
them (`Coordinator:EnrollmentToken`), and each accepts only the nodes the coordinator listed.

- **The coordinator decides who may connect.** It sends every node the list of its peers: connected
  nodes whose worker runs, with an active certificate, in the same organisation. Each peer is named
  by the fingerprint of the certificate in the coordinator's own record. **Revoke a node and its
  door closes at once**: it drops out of every list, and the others cut its open connections.
- **A local door per peer.** The node opens `127.0.0.1:<port>` for each peer
  (`GET /api/control/shards` → `peers[].local`). A `llama-server` on that node uses those as
  `--rpc` endpoints, and llama.cpp needs nothing else.
- **The round trip, measured through the tunnel** every 30 seconds. The console's
  **Shard tunnels** table shows node × node.
- Peers are reached at `Node:Shards:TunnelAdvertise` (`host:port`), or by default at the address
  the node connects to the coordinator from. Set it by hand behind NAT or in a container network.
- **Measured in the lab** (`deploy/lab/shards/tunnel-lab.sh`, three nodes in Docker, an 8B split
  through the tunnels): the same text as the whole model, character for character. 6.3 tok/s against
  6.4 without TLS, and 2.9 tok/s with 15 ms each way on every link. In a container with limited
  CPUs, set `Node:Shards:Threads`.

### A private cloud: one model across several nodes, answering like any other (v3.96+)

The admin defines a group on the coordinator. The coordinator puts it together once every member
is ready, and the model answers under the group's name.

```jsonc
// coordinator
"ShardGroups": { "llama-8b-split": { "Head": "shard-a", "Members": ["shard-b", "shard-c"], "Model": "llama31-8b.gguf", "Context": 4096 } }
// the head node: its owner agrees to be a head and holds the file
"Node": { "Shards": { "Enabled": true, "RamGiB": 3, "AllowHead": true, "ModelsDir": "/models" } }
```

```http
POST /v1/chat/completions   {"model": "llama-8b-split", "messages": [...]}   ← answered by three nodes
```

- **Ready means everyone is there.** The head and every member are connected, their workers run,
  their tunnels are open, every member is one of the head's peers, and all run one llama.cpp RPC
  version. Then the coordinator sends the head the group; if one of them leaves, it takes the group
  back. `GET /api/admin/shards/groups` says, per group, whether it is ready, or the first thing
  missing.
- **The head runs `llama-server`** over its own worker and its tunnels to the members. Every layer
  sits on a worker, each worker's share in proportion to what its owner offered.
- **Being a head is the head owner's decision** (`Node:Shards:AllowHead`), separate from offering
  memory. The coordinator names the model file; it never sends a path.
- **The model is a chat model on the head.** The coordinator routes it like any other: OpenAI and
  Ollama dialects, streaming. It keeps answering when the head's own Ollama is down.
- **Measured in the lab** (`deploy/lab/shards/tunnel-lab.sh`): a chat request for the group gave
  the same text as the whole model. Revoking a member took the group down within seconds, and the
  model left `/v1/models`.

### A group that survives a member leaving (v3.97+)

```jsonc
"ShardGroups": { "llama-8b-split": { "Head": "shard-a", "Members": ["shard-b", "shard-c"], "Spares": ["shard-d"], "Model": "llama31-8b.gguf" } }
```

- **Spares stand in.** When a member cannot take part, the first spare that can takes its place,
  and the head restarts over the new set. The status says who stands in for whom.
- **"Can take part" includes its owner's word.** A member its owner paused, one outside its sharing
  hours, or one that is cordoned is not ready, just like one that disconnected.
- **The gap is a 503, not a 404.** While a group reassembles or waits, a request for it gets
  `503` with `Retry-After: 15` and the reason, for example *group 'llama-8b-split' is reassembling:
  shard-d stands in for shard-c*.
- **A planned stop drains.** The head takes no new request for the group, lets the ones in flight
  finish (up to 60 s), and only then stops.
- **Who holds which layers:** the console shows each worker's layer range, by llama.cpp's own rule
  over the split.
- **Measured in the lab** (`deploy/lab/shards/survive-lab.sh`): after a revoke, 57 s of 503s with
  the reason, then the same text as before. A member paused during a 200-token answer: the answer
  completed, then the group stopped.

### Community groups: machines of different owners, by choice (v3.98+)

A community group runs one model across machines whose owners chose to share, possibly in different
organisations. **Every machine in such a group sees the prompts and answers that pass through it.**
Nothing hides them. So three people each say yes:

```jsonc
// each machine's owner — both keys, or the node stays private
"Node": { "Shards": { "Enabled": true, "RamGiB": 3, "Community": true, "CommunityAcceptRisk": true } }
// the admin — the coordinator picks the workers
"ShardGroups": { "llama-8b-community": { "Mode": "community", "Head": "shard-a", "Workers": 2, "Model": "llama31-8b.gguf" } }
```

```http
POST /v1/chat/completions   X-InferHub-Community: accept   {"model": "llama-8b-community", ...}
```

- **The client accepts in each request.** Without `X-InferHub-Community: accept`, a request for a
  community group gets `403` saying what the risk is and how to accept it. `/v1/models` lists the
  group as `owned_by: inferhub-community`.
- **The coordinator picks the workers:** community nodes that are ready, largest offers first. The
  head must have joined too, since it sees every prompt.
- **A sealed node never joins.** With `Node:Sealed` on, `Community` stops the node at startup and
  names why.
- **Community nodes reach each other across organisations.** Other nodes still reach only their own
  organisation.
- **Measured in the lab** (`deploy/lab/shards/community-lab.sh`): the coordinator picked the two
  community nodes and never the private one with the same memory. The sealed node refused to start.
  A chat without the header got the 403, and with it the answer.

### Ends at home: your own machine keeps the text (v3.142+)

In a community group the head is a stranger's machine, and the head reads every prompt and writes every answer. With `HomeLayers`, **one of
your own nodes is the head**, and it keeps the first and the last layers and the output. The community machines run only the middle.

```jsonc
"ShardGroups": { "home-split": { "Mode": "community", "Head": "my-node", "Workers": 2, "HomeLayers": 2, "Model": "llama31-8b.gguf" } }
```

- **No prompt text, no token and no part of the answer reaches a community machine.** Your node turns the prompt into numbers, runs the first
  layers, and the community machines get only what comes out of them. The last layers and the choice of each next word are on your node again.
- **The head must be your own node**, running 3.142 or later: not one that lends itself to the community, not a community guest, not sealed.
  `GET /api/admin/shards/groups` says why when it is not.
- **The community machines cannot reach your node's shard worker.** They may measure the round trip to it; a connection to the worker is closed.
- The client still accepts in each request (`X-InferHub-Community: accept`).

**Know what it does not do. We attacked it ourselves, and every token came back.** What a middle machine receives is the model's working state
after your layers. Somebody who has the same public model can try every word of the vocabulary, position by position, and keep the one that
gives the same state. On our lab, with Qwen2.5 0.5B and a prompt holding a name, a PIN and an address, a recording of the wire gave back **119
of 119 tokens** — the PIN, the address and the answer — with 1, 2, 4 and 8 layers kept at home, in 1 to 8 minutes on one gaming GPU;
Llama 3.2 1B gave back 121 of 121. Published
research says the same (arXiv 2503.09022, 2503.09291). So a split model is **more capacity, not privacy**. What `HomeLayers` changes is who
holds your text in plain form: your machine instead of a stranger's. The attack is in `deploy/lab/shards/attack/`, so you can run it on your
own group.

| `ShardGroups:<name>:` | Default | |
|---|---|---|
| `HomeLayers` | `0` | With `Mode: community`: how many layers at each end, and the output, run on `Head`. `0`: the head is a community node (v3.98). |

### Nodes behind a home router: the coordinator's relay (v3.99+)

A node at home dials out to its coordinator, and nothing can dial it. Two such nodes cannot open a
tunnel to each other. With the relay on, they meet at the coordinator instead.

```jsonc
// the coordinator — open this TCP port beside its own
"ShardRelay": { "Enabled": true, "Port": 50054 }
// each node that may use it
"Node": { "Shards": { "Enabled": true, "RamGiB": 3, "TunnelRelay": true } }
```

- **The relay cannot read what it carries.** The two nodes run the same mTLS tunnel through it and
  check each other's certificates exactly as on a direct path. The coordinator copies bytes.
- **A direct path always wins.** Each node tries the direct path first, every time, and uses the
  relay only when that fails. A pair that can connect never uses it.
- **Both owners say yes.** The relay is off on the coordinator and off on every node by default. It
  is used only between two nodes that both set `TunnelRelay`, and only for a peer the coordinator
  already listed.
- **A revoked node is cut at once**, on this path too: it loses its place at the relay and every
  connection through it.
- **The cost is speed and the coordinator's bandwidth.** Every tensor of a relayed pair passes
  through the coordinator's machine.
- **Where to see it:** the console's **Shard tunnels** table marks a round trip *relay*, and
  `GET /api/admin/shards/relay` shows the pairs, the bytes carried and which nodes wait.
- **Measured in the lab** (`deploy/lab/shards/relay-lab.sh`): one node sat on a network
  only the coordinator shared, with no path to or from the other two. The community group came up
  with it as a member and answered with the same text as the same group on direct tunnels, 64
  tokens in 10.5 s. The two nodes that could reach each other stayed direct (0.2 ms); every pair
  with the third went through the relay (0.4–0.7 ms). Revoking that node cut its connections at
  the relay. A Docker network stands in for the router: real NAT and a real uplink were not tried.

### Checking a release yourself (v3.100+)

`deploy/lab/shards/verify-lab.sh 3.99.0` runs both modes on the published images of that release,
in Docker on one PC: a private group, a member leaving, a community group, and a node behind NAT. It
prints PASS or FAIL for each claim and keeps the transcripts.

Since v3.114 it also covers the whole shared-compute track: members that load their layers from
their own disk, a request that survives a member vanishing, a group the coordinator places itself, a
draft model on the head, four requests at once, and the contribution count. With `VERIFY_BIG=1` it
also runs a 70B split over three nodes. The group must give the same temperature-0 text however it
was assembled. On the published 3.113.0 images, 56 of 57 checks held. The one that failed was a
member stopped with `docker stop`: it ended in an unhandled exception (exit 139) instead of exiting
cleanly. v3.114.0 fixes that, and on its published images all 57 held.

**What it cannot show:** GPUs in a group, machines of several owners, a real network or router
(every round trip is `tc netem` on one PC), a draft or several slots on a group the coordinator
placed itself (each was checked on its own), and a head that vanishes mid-answer.

### Why the engine under a split model stays (v3.101+)

A group runs on llama.cpp's RPC backend. Before changing that, we measured it against other
distributed-inference engines, read at pinned commits: Prima.cpp, Nakshatra and EXO.
`deploy/lab/shards/compare-engines.sh` runs the same model file and the same prompts through each
engine that can load it, at 0, 10 and 30 ms of round trip, and prints PASS or FAIL per gate and a
decision.

- **On a local network nothing was faster.** A ring of machines (Prima.cpp's way: each passes its
  result to the next) was 8–10 % ahead of an InferHub group, inside the noise.
- **At 30 ms the ring loses less**: it kept 64 % of its whole-model speed where the group kept 47 %,
  and sent 80 KB between machines per token where the group sent 600–700 KB.
- **The decision is to keep the engine.** The gain appears only across the internet, and it costs a
  patched llama.cpp per model family. Prima.cpp has no Windows build and no authentication on its
  sockets; EXO loads MLX weights, not GGUF, so it could not run the same file; Nakshatra was read
  and not built.
- **What the lab cannot show:** GPUs, models above 8B, real networks with loss and bandwidth
  limits, several requests at once. The full argument: `docs/research/distributed-inference-decision.md`.

### A 70B model across three nodes, and a load you can watch (v3.102+)

Until 3.102 every split-model run used an 8B model, which fits one machine. This release ran a
70B model (36 GiB) across three nodes of 18 GiB each, in Docker on one PC, on CPUs:

- **It answers, with the same text as the whole model**, at 1.75 tokens a second against 1.87 for
  the whole model in one container (94 %).
- **Across a 30 ms network it keeps 65 %** of the whole model's speed. The 8B model kept 47 %. A
  bigger model spends more of each token computing, so the network costs it less.
- **A reload sends about 270 MiB, not 12 GiB a member**, because each member keeps the layers it
  received.

Loading a model of this size takes minutes on a local network and much longer across the internet.
A group now says how far its load is: `GET /api/admin/shards/groups` and the console show, for each
member, how much of its share the head has sent it.

```json
"layers": [
  { "name": "shard-a", "first": 0,  "count": 27, "output": false },
  { "name": "shard-b", "first": 27, "count": 27, "output": false, "expectMiB": 12511, "sentMiB": 7235 },
  { "name": "shard-c", "first": 54, "count": 26, "output": true,  "expectMiB": 12048, "sentMiB": 0 }
]
```

The head's own layers have no numbers: they never cross the network. Nothing needs configuring, and
a head older than 3.102 simply sends neither field.

**What this does not show:** GPUs, a real home uplink (the first load ran on an unshaped network;
24.5 GiB at 50 Mbit/s would take about 70 minutes), a member leaving a group of this size, and
several requests at once. To repeat the run: `deploy/lab/shards/README.md`.

### A member loads its layers from its own disk (v3.108+)

Until 3.108 the head of a group sent every member its share of the model over the network on each
first load: 12 GiB a member for a 70B. Now a member that already holds the model file — because the
hub had it downloaded there (`POST /api/admin/nodes/{id}/huggingface`, through the relay and the
supply on a sealed node), or because its owner put it in the models directory — reads its own
layers from that file into its worker's cache first. The head then sends it only what llama.cpp
always sends, the tensors of 10 MiB or less, and asks for the rest by hash.

- **On the 8B in the lab, a first load sent 473 MiB instead of 2 868**, and the group wrote the same
  text as the whole model in one container.
- **Across 50 Mbit/s and 30 ms it answered after 165 s instead of 582 s.**
- **The coordinator waits for it.** A member that can fill its cache is told which layers it will
  hold; the group starts once it has said whether it holds the file and has finished. While it
  fills, `GET /api/admin/shards/groups` says how far, and `loads` says per member where its layers
  came from:

```json
"loads": ["shard-b: from its own disk (1039 MiB in its cache)", "shard-c: over the network ('llama31-8b.gguf' is not in /models)"]
```

A member without the file, or without room for its share, is loaded over the network exactly as
before. Nothing needs configuring: the file is looked for in `Node:Shards:ModelsDir` (or the llama.cpp
engine's), and one directory down where a download from the hub lands it. `Node:Shards:CacheDir`
moves the cache, which keeps that member's share of the model on its disk.

**What this does not show:** the file delivered through the hub in the lab (the lab mounts it), a
70B filled this way, a GPU worker, and a llama.cpp other than b12182, whose cache this relies on.

### The coordinator places a group itself (v3.109+)

Until 3.109 an admin wrote every group by hand: the head, the members, the spares. Now a group can
name only the model:

```json
"ShardGroups": { "llama-8b-auto": { "Mode": "auto", "Model": "llama31-8b.gguf", "Context": 2048 } }
```

The coordinator picks the head and the members from what the nodes already report:

- **The head** is a node that holds the file in its `Node:Shards:ModelsDir` and whose owner set
  `Node:Shards:AllowHead`. Nodes now report the GGUF files they hold (name, size, layers).
- **The members** are peers the head can reach whose offers, together with the head's, hold the
  model at the context. Among those it takes the set with the **smallest sum of round trips from the
  head** — the matrix the console draws under *Shard tunnels*. Every token visits each member and
  comes back, so those round trips, not bandwidth, set a group's speed. Then fewer members, then
  members that hold the file themselves (they load from their own disk, 3.108).
- **A placement is kept while it can run.** A better round trip never reloads a running group. When
  a node in it cannot take part — gone, cordoned, paused — the group is placed again and says why.
  `POST /api/admin/shards/groups/{name}/replace` places it again on purpose.
- **It waits for the fleet to hold still** (`SettleSeconds`, 30) before placing, so nodes that are
  still connecting are not left out.

`GET /api/admin/shards/groups` shows how it was chosen:

```json
"mode": "auto", "head": "shard-a", "members": ["shard-d"],
"placement": ["head shard-a: holds llama31-8b.gguf (4.3 GiB), offers 3 GiB",
              "members shard-d (0.30 ms, offers 3 GiB, holds the file): 0.30 ms of round trips per pass, about 5.6 GiB needed of 6 GiB offered",
              "left out: shard-b: 20 ms from shard-a, not needed",
              "left out: shard-c: 21 ms from shard-a, not needed"]
```

`Head` pins the head and `Members` limits the pool; without `Mode: auto` nothing changes.

- **In the lab** (four nodes in Docker on one PC, the 8B, two of them 20 ms away), the coordinator
  chose the near node, and 64 tokens took 9.9 s. With that node stopped, it placed the group on a
  far one within 52 s; the same 64 tokens took 11.8–12.3 s, and the text was the same.

**What this does not show:** a real network (every round trip here is made by netem), that the sum
of round trips predicts speed beyond this one comparison, more than four nodes, and GPUs.

### A request that survives a member leaving (v3.110+)

When a member of a group vanishes, llama.cpp takes the head down with it, and until 3.110 the request
that was running failed with the engine's error — while the group answered again a minute later from
a spare. One setting now makes the coordinator hold such a request until the group runs again:

```json
"ShardGroups": { "llama-8b-split": { "Head": "shard-a", "Members": ["shard-b", "shard-c"],
                                     "Spares": ["shard-d"], "Model": "llama31-8b.gguf",
                                     "RetrySeconds": 180 } }
```

- **A request that failed before the caller received anything** waits at the coordinator and is sent
  again once the group serves again, for up to `RetrySeconds`. A non-streaming request is retried
  whole; a stream only if its first chunk was the error. A refusal (a 4xx) is never retried, and a
  stream that has already sent text is not either: a second answer would be spliced onto the first.
- **A request that arrives while the group reassembles** waits too, instead of the 503.
- **A member that comes back takes its place back from its spare** once it has been able to take
  part for `SettleSeconds` (30), so a member that drops and returns costs one reload, not two.
  Meanwhile `GET /api/admin/shards/groups` says so in `substitutions`:
  `"shard-d stands in for shard-c, which is back: it takes its place back in 29 s"`.
- **An `auto` group with `"FailBack": true`** is placed again when a node it lost is back and has
  settled (*placed again: shard-c is back*). Without it, an auto group stays where it is.

`RetrySeconds` is 0 by default, and then nothing changes.

- **In the lab** (four nodes in Docker on one PC, the 8B): a 128-token request was 6 s in when a
  member was killed. It answered 200 after 41 s (20.8 s alone) with the same text, from the spare. A
  request sent while the group reassembled waited 9.5 s and answered 200. The killed member came back
  and had its place again 30 s later; a request sent during that reload answered 200 too.

**What this does not show:** a real network and a real loss (a killed container closes its sockets at
once; a pulled cable leaves the coordinator waiting for SignalR's timeout), a 70B reloading within
`RetrySeconds`, and community groups, which still pick the largest offers each time.

### A draft model on the head, for a group far apart (v3.111+)

A token of a split model visits every member in turn, so across the internet the round trip is the
price. With `Draft`, the head also runs a small model of the same family on its own CPU. It guesses
a few tokens, and one pass across the group checks them all, so the round trips are paid once per
pass instead of once per token. At temperature 0 the text is the big model's own.

```json
"ShardGroups": { "llama-8b-split": { "Head": "shard-a", "Members": ["shard-b", "shard-c"],
                                     "Model": "llama31-8b.gguf", "Draft": "llama32-1b.gguf" } }
```

- The draft is a file in the head's `Node:Shards:ModelsDir`, beside the model, and must share the
  model's vocabulary (Llama 3.2 1B for Llama 3.1 8B). `DraftTokens` (default 6) is how many it
  guesses per pass.
- A head that does not hold the file runs the group without it, and
  `GET /api/admin/shards/groups` says so in the group's `draft`.
- It is off by default, and it is worth turning on only for a group whose members are far apart:

| The 8B over three workers, CPU, one PC | Without a draft | With the 1B draft |
|---|---:|---:|
| 0 ms round trip | 6.64 / 6.26 tok/s | 7.24 / 6.49 tok/s (1.04–1.09×) |
| 30 ms | 2.96 / 2.48 tok/s | 3.06 / 2.77 tok/s (1.03–1.12×) |
| 120 ms | 0.62 / 0.62 tok/s | **0.89 / 0.86 tok/s (1.39–1.44×)** |

Short / long prompt, median of three, llama.cpp's own RPC star, the whole model's text every time.
Through an InferHub group (the head holds layers too) it was **1.07–1.19× at 0 ms and 1.33–1.74× at
120 ms**, again with the whole model's text. **It costs** 0.75 GiB on
the head, ~30 % more bytes per token, and 1.8–3.3 s more before the first token of a long prompt. The
method and the run's files are in `docs/research/draft-model-on-the-head.md`.

**What this does not show:** GPUs (a card checks several tokens for nearly the price of one, which
may change the balance either way), a real network (delay only, no loss or bandwidth cap), models
other than the 8B, and several requests at once.

### Several requests at once on a group (v3.112+)

A group's head runs one `llama-server`, and llama.cpp puts every request it is running into the same
pass. So four requests cost the group one trip across its members per token, not four. Since v3.112
the head tells the coordinator how many requests the group's engine runs at once. That count comes
from the engine's own `/props` (`total_slots`), not from the node's own engine. Before, a head whose
own engine was a default Ollama was counted as one slot. With `Queue:SlotWaitSeconds` or `Priority`
on, the coordinator then sent the group one request at a time.

```json
"ShardGroups": { "llama-8b-split": { "Head": "shard-a", "Members": ["shard-b", "shard-c"],
                                     "Model": "llama31-8b.gguf", "Slots": 8 } }
```

- `Slots` is optional. Left out, llama.cpp chooses (four at b12182). Set, the head passes `-np N -kvu`:
  every request may still use the group's whole `Context`, which a count given without `-kvu` would
  have cut into equal parts (measured: 4096 became 1024 a slot).
- `GET /api/admin/shards/groups` shows `slots` for a running group; `/api/status` shows it per model.

| The 8B over three workers, CPU, one PC | One request | Two at once | Four at once |
|---|---:|---:|---:|
| 0 ms round trip | 6.11 tok/s | 9.88 (1.62×) | 13.56 (2.22×) |
| 30 ms | 2.77 | 4.58 (1.66×) | 4.96 (1.79×) |
| 120 ms | 0.60 | 0.98 (1.63×) | 1.42 (2.35×) |

Tokens per second across all the requests, llama.cpp's own RPC star with four slots. With one slot the
same bursts stay at one request's speed. Through the coordinator, with `Queue:SlotWaitSeconds=20`,
four chats at once took 28.5 s on v3.111 (first tokens at 0.2, 7.9, 15.7 and 20.3 s). On v3.112 they
took 14.8–15.8 s, every first token within 3.2 s, and the same text as a single request. The method and
the files are in `deploy/lab/shards/concurrency.sh`, `group-concurrency.sh` and
`docs/research/runs/2026-11-24-*`.

**What this does not show:** each request is slower than it would be alone (in a burst of four at 0 ms,
3.9 tok/s each against 6.1 alone), so slots trade one caller's speed for everyone's. With two slots and four requests, one
run gave two requests a different temperature-0 text: llama.cpp does not promise the same numbers
across batch shapes. Not shown at all: GPUs, a real network, a 70B, and a draft model with several
slots.

### Who gave how much to groups (v3.113+)

A group runs on memory and compute that its members' owners set aside. Since v3.113 the coordinator
shows what each node has given since it started: `GET /api/admin/shards/contribution`, and the console's
*Contribution to groups* table. It is shown and never enforced: no credit, no give-to-get.

- **Memory:** the node's offer (`Node:Shards`, reserved whole for groups) for as long as a running group
  listed it among its workers, in MiB·hours, sampled every 10 seconds.
- **Tokens through it:** the prompt and generated tokens of every answer the group's head returned. Every
  token crossed every worker, so each one is credited.
- **Its share:** those tokens × the layers it held ÷ the group's layers, so a member with 10 layers
  shows less work than one with 20.
- A node that left keeps its row (`connected: false`). The numbers live in the coordinator's memory and
  start again when it restarts; `since` says from when. In a cluster each coordinator counts what passed
  through it.

```json
{ "name": "shard-c", "connected": false, "seconds": 70, "mibHours": 59.7, "requests": 6,
  "promptTokens": 108, "generatedTokens": 256, "shareTokens": 113.8, "groupsNow": [] }
```

In the lab (the 8B over a head, two members and a spare, each offering 3 GiB) the head and the members
were credited every answer, shares 11 : 11 : 10 by their layers. Then one member stopped, and the spare
stood in. The member kept the 6 answers it took part in, marked as gone. The spare started at zero and
earned only from the answers after it joined. The script is `deploy/lab/shards/contribution-lab.sh`; the
reads are in `docs/research/runs/2026-11-25-contribution-*`.

**What this does not show:** machines of several owners (one PC), a real network, and numbers across a
coordinator restart (they start again, by design). A draft model (v3.111) works on the head's own CPU
and is not counted.

### Machines that work for others, and earn points (v3.136+)

People run a node on their own computer, answer requests for others, and collect points. This is the first
step of a track: the points will later buy compute back, and the work will be spread so that no machine sees
all of it. **What this release does not do is hide anything: the machine that answers a request sees the
prompt and the answer.** So, as with [community groups](#community-groups-machines-of-different-owners-by-choice-v398),
three people each say yes:

```jsonc
// the machine's owner
"Node": { "Community": { "Enabled": true } }
// the coordinator's admin, to keep points
"Community": { "Enabled": true }
```

```http
POST /v1/chat/completions   X-InferHub-Community: accept   {"model": "llama3.1:8b", ...}
```

- **No word means no.** Without the header a community node is never chosen, on any route. A model that only
  community nodes hold answers `403` with the risk and the header to add. `/v1/models` lists it as
  `owned_by: inferhub-community`. A text job and a batch keep the word they were sent with. This holds whether or
  not points are kept.
- **What is sent:** chats, generations and embeddings. Never pictures, speech or tools, and never who asked.
- **None of your data goes there.** No vector replica is placed on a community node, and a shard group that the
  coordinator places itself does not choose one.
- **A sealed node never joins**: `Node:Sealed` with `Node:Community:Enabled` stops the node at startup.

**The account is a key.** The node makes it once, in `<Node:DataDirectory>/community/account.pem`, and only the
account (`ih1…`, 42 characters) leaves the machine. **Keep a copy of that file:** whoever holds it holds the
points, and it cannot be made again. On a second machine of yours set `Node:Community:Account` to the same
account. The owner sees the account and its points in the node's `GET /api/control/status`.

**What an answer earns** is set by the coordinator's configuration, never by the node:
`(prompt tokens × PromptPer1K + generated tokens × GeneratedPer1K) / 1000 × the model's multiplier`.

```jsonc
"Community": {
  "Enabled": true,
  "Rates": { "PromptPer1K": 0.2, "GeneratedPer1K": 1, "Models": [ { "Model": "llama3.1:70b", "Multiplier": 8 } ] }
}
```

The node counts its own tokens, so the coordinator never pays for more tokens than the bytes it sent and received.
A shard group's answer is shared between its community members by the layers each held. An answer that broke off
earns nothing.

**The book** is `points.jsonl` under `Community:DataDirectory` (`/data/community` in the image: mount a volume). One
line per account, model, kind of request and minute, with counts only: no prompt, no answer, no client. Each line's hash covers the line
before it, and the coordinator checks the whole book when it starts; a book that does not add up stops it.
`GET /api/admin/community` shows the accounts and the rates, `GET /api/admin/community/ledger` the entries with
their hashes, and the console has a *Community points* section.

**Know before you turn it on:**

- A machine that connects with `Auth:NodeEnrollmentSecret` has the rights of your own machines. Give people you do not know
  the [community secret](#a-door-for-strangers-and-receipts-v3137) instead.
- Nothing checks yet whether an answer is *good*, only that it arrived.
- The chain shows a line changed by itself. Somebody who holds the file can rewrite all of it; a node that holds a
  [receipt](#a-door-for-strangers-and-receipts-v3137) notices.
- A crash loses the points of the last window (`Community:EntrySeconds`, 60); a normal stop writes them.
- `Community:Enabled` does not start together with `Cluster:Enabled`.
- A coordinator older than 3.136 does not ask the sender. The node logs a warning when it meets one.
- **Points are not money.** Since 3.138 they [buy compute on the coordinator that keeps them](#points-buy-compute-v3138), and nothing else.

### A door for strangers, and receipts (v3.137+)

`Auth:NodeEnrollmentSecret` is the secret of your own machines: whoever has it can register as one of them. For people you
do not know there is a second secret, which you can publish:

```jsonc
// the coordinator
"Auth": { "CommunityEnrollmentSecret": "join-our-community" }
// a stranger's machine: the same setting as always, and the owner's yes
"Coordinator": { "Url": "https://hub.example.com/", "EnrollmentSecret": "join-our-community" },
"Node": { "Community": { "Enabled": true } }
```

A machine that comes with it is a **guest**. It can register, say which models it has, answer requests whose senders
accepted that (`X-InferHub-Community: accept`), and ask what its account earned. Everything else it sends is ignored:

- It cannot read a profile, download through the relay, hold a replica, offer tools or join a shard group.
- Its id here is `guest-…`, made from its account and its own id, so it cannot pass for another node. Its labels and its
  organisation are not taken.
- Without `Node:Community:Enabled=true`, or without an account, it is refused and the reason is in the node's log.

| `Community:Door:` | Default | |
|---|---|---|
| `MaxNodes` | 100 | Guests connected at once. The limit that holds: a new account costs nothing. |
| `NodesPerAccount` | 4 | |
| `RequestsPerNode` | 2 | Requests one guest works on at once. A node that says fewer gets fewer. |
| `ModelsPerNode` | 100 | How many of its models are listed. |
| `Blocked` | `[]` | Accounts whose nodes are refused from their next connection. `POST /api/admin/nodes/{id}/deregister` drops one now. |

**The machine's owner is protected too.** A community node takes requests from its coordinator and nothing else: it does not
listen to model commands, profiles, replicas or updates. `Node:Community:Managed=true` gives those back, for a coordinator
you trust with the machine. In 3.136 they were always on.

**Receipts.** The coordinator signs what an account has: the points, the book's last entry and its hash. The node keeps the
last receipt in `<Node:DataDirectory>/community/receipts.json`, and the next one has to repeat the hash the book had then. If
the book was rewritten, cut short, replaced by an older copy or signed with another key, the two do not agree: the node logs
an error, shows it under `community.receipt.disputes` in `GET /api/control/status`, and keeps both receipts. Both are signed
by the coordinator, so the owner can show them to anybody.

```http
POST /api/admin/community/receipt      { …a receipt somebody shows you… }

{ "agrees": false, "problem": "this book was changed at or before entry 5" }
```

**Know before you open the door:**

- **Keep `receipt-key.pem` with the book** (`Community:DataDirectory`) and back up both together. With a new key, or an older
  copy of the book, every node tells its owner.
- A receipt shows that the book changed, not that it was fair: points never written, or lost after the last receipt, leave no trace.
- An account a node *earns* for is claimed, not proved: somebody who knows yours can work in your name and take its places.
  *Spending* from it needs its key (3.138).
- Answers are not checked before 3.139 ([work is checked](#work-is-checked-v3139)). The three limits stop a crowd, not a flood of messages from one machine: put the hub behind
  a proxy with limits if you publish the secret widely.
- Without a file (`Community:Persistence=none`) there are no receipts.

### Points buy compute (v3.138+)

With `Community:Spending:Enabled`, community work is paid for by the people who ask for it. Points enter the book only when you
grant them; after that they only change hands.

```jsonc
"Community": { "Enabled": true, "Spending": { "Enabled": true } }
```

```http
POST /api/admin/community/grant        { "account": "ih1…", "points": 50 }

POST /api/control/community/token      { "hours": 24 }          (on the node that holds the account's key)
→ { "token": "ihp1.…", "account": "ih1…", "coordinator": "3f9a…" }

POST /v1/chat/completions   X-InferHub-Community: accept   X-InferHub-Points: ihp1.…   { "model": "llama3.1:8b", "max_tokens": 200, … }

GET /api/community/balance  X-InferHub-Points: ihp1.…
→ { "account": "ih1…", "points": 49.86, "pending": 0, "held": 0, "available": 49.86 }
```

- **A token is signed by the account's key**, so it proves the account. It names one coordinator (the fingerprint
  `GET /api/community` answers) and expires within `Community:Spending:TokenMaxDays` (30). A bad or expired one is a `401`
  that says why.
- **A request holds first and pays after.** Before it goes to a community node it sets aside the most it can cost: its bytes as
  prompt tokens, plus `max_tokens` / `num_predict` — or `GeneratedTokensHeld` (2048) when it names none. An account with less
  gets `402` with what it has, and nothing is sent. The answer pays the nodes what it cost, never more than was held; a request
  that fails holds nothing afterwards.
- **Without a token, a yes is not enough here**: community nodes are not chosen, and a model only they hold answers `402`
  naming the header. Requests to your own machines are free, as always.
- **The book says who spent and who earned, not who used whose machine.** A payer pays an account called `clearing`, and
  clearing pays the nodes, once a minute.
- `GET /api/admin/community` shows what is held; the ledger shows `grant`, `spend` and `earn` lines.

**Know before you turn it on:**

- **A token works for whoever holds it** until it expires. Give short ones; there is no way to cancel one.
- An answer longer than its hold pays the node only the hold. Ask for `max_tokens`.
- The router picks a node before the hold: a payer without enough points is refused even where your own machine could have
  answered. Drop the header to keep a request on your machines.
- Answers are checked only with [`Community:Checking`](#work-is-checked-v3139) (3.139). **Points are still not money.**

### Work is checked (v3.139+)

With `Community:Checking:Enabled`, the coordinator checks that community machines did the work they are paid for, and what a
machine earned waits for that check before it is written.

```jsonc
"Community": {
  "Enabled": true,
  "Checking": {
    "Enabled": true,
    "KnownAnswers": [
      { "Model": "llama3.1:8b", "Prompt": "What is the capital of Australia? One word.", "Expect": [ "Canberra" ] }
    ]
  }
}
```

- **Known answers.** Each community machine that holds a model in `KnownAnswers` is asked one of its questions about every
  `ProbeMinutes` (30), at temperature 0. The answer must contain one of the `Expect` words (whole words, any case). These
  questions are not paid. **Keep the list private and change it now and then**: a machine that knows the questions can pass them.
- **Second opinions.** A share of community answers (`SecondOpinionShare`, 0.05) is asked again of one of **your own** machines
  that holds the model, and the two are compared: an embedding by cosine (`EmbedAgreement`, 0.95), text by the words both
  answers share (`TextAgreement`, 0.5). Text is compared only when the request asked for `temperature: 0`.
- **Earnings wait.** What an answer earned waits `UncheckedMinutes` (10) before it is written; the payer's points for it are held
  meanwhile. `GET /api/admin/community` shows what waits, the checks so far and who is benched.
- **A failed check** takes back everything the machine's account still has waiting — its payers get those points back — and
  the account gets no community work for `BenchMinutes` (60). The machine's owner sees why in `GET /api/control/status`
  (`community.benchedUntil`, `community.benchedFor`). A busy, slow or offline machine has not failed anything.

**Know before you turn it on:**

- Points that already waited out their check are not taken back.
- A machine that can tell checks from real work can pass the checks. Sampled text (temperature above 0) is never compared, and
  a model only community machines hold is checked by known answers alone.
- Second opinions use your own machines' time, at most `SecondOpinionsAtOnce` (2) at a time.
- A normal stop pays what waits; a crash loses it. **Points are still not money.**

### Scattered work (v3.140+)

A machine that answers a request reads it. If a whole batch goes to the one machine that happens to be free, its owner reads the
whole batch. Scattering spreads the work instead: **you say how much of it one account may get, and the coordinator keeps to it.**

**A batch.** Add one header when you create it:

```
POST /v1/batches   X-InferHub-Community: accept   X-InferHub-Scatter: 0.25
{ "input_file_id": "file-…", "endpoint": "/v1/chat/completions", "completion_window": "24h" }
```

No community account is sent more than 25% of its requests. `on` in place of a number means `Community:Scatter:MaxShare` (0.5). The
batch object then says how it went:

```jsonc
"inferhub_scatter": { "requests": 40, "max_share": 0.25, "max_per_account": 10, "accounts": 5, "largest": 9, "largest_text_share": 0.2312, "at_home": 0 }
```

**A long document.** The coordinator cuts it, sends the parts and puts the answers together:

```jsonc
POST /api/community/scatter   X-InferHub-Community: accept
{
  "model": "llama3.1:8b",
  "instruction": "Translate this text into German. Answer with the translation only.",
  "document": "…",
  "maxShare": 0.25,          // optional: 0.01 to 0.5
  "partChars": 3000          // optional: about how long a part is, 200 or more
}
→ { "response": "…", "combined": false, "parts": [ … ], "scatter": { "parts": 12, "accounts": 4, "largest": 3, … } }
```

The document is cut between paragraphs where it can be, into parts of about the same length that do not overlap, and the answers are
joined in its order. With `"combine": "Merge these notes into one summary."` the answers are put to a model once more. That model
reads all of them, so it runs **only on your own machines**; `combineModel` names one they hold.

- **The limit is strict.** A request that was sent counts, whether it was answered or not, and all machines of one account count
  together. Your own machines are not limited.
- **Refused before anything is sent** when too few accounts are connected: `503`, saying how many it takes. A share of 0.25 needs at
  least four. Machines that leave later leave requests waiting until others come or the batch's window ends.
- Among machines equally free, a part goes to one whose account did not get the part before or after it.
- Scattered work never goes to a cloud provider or to a community *group*: each would see all of it.
- The header on any other route is a `400`. A single chat is one piece and goes whole to one machine.

**Know what it does not do:**

- **Each machine still reads its own parts and the instruction in full**, and whatever every request of a batch repeats, such as a
  system prompt, goes to all of them.
- **Accounts are free.** One person with two accounts can get two shares, and the coordinator cannot tell.
- **The limit counts requests or parts, not text.** A batch with one very long request sends it whole, and a document's parts are only
  about equal: in our test, with a share of 0.25, one machine read 5 of 16 paragraphs. `largest_text_share` (`largestTextShare` for a
  document) shows the largest share by length.
- The same batch sent twice is spread twice, and one account may then see more of it.

| `Community:Scatter:` | Default | |
|---|---|---|
| `MaxShare` | `0.5` | The share when the sender does not give one: 0.01 to 0.5. |
| `PartChars` | `4000` | About how many characters of a document go in one part. |
| `MaxDocumentChars` | `1000000` | The longest document taken. |
| `Parallel` | `4` | Parts of one document in flight at once. |
| `WaitSeconds` | `120` | How long a part waits for a machine that may still take it. |

### Names stay home (v3.141+)

A machine that answers a request reads it. With one more header, **the names in it do not leave your machines**: before a request goes
to a machine of another owner, the coordinator puts placeholders where the names, addresses and numbers were, and puts the values back
in the answer.

```
POST /api/chat   X-InferHub-Community: accept   X-InferHub-Names: keep   X-InferHub-Names-Words: Ivan Petrov, Acme
{ "model": "llama3.1:8b", "messages": [{ "role": "user", "content": "Write to Ivan Petrov (ivan@example.com) that Acme owes him €1,250." }] }
```

The machine that answers is sent `Write to NAME_1 (EMAIL_1) that NAME_2 owes him AMOUNT_1.` It answers `Dear NAME_1, …`, and you
read `Dear Ivan Petrov, …`. A stream comes back the same way: a placeholder cut between two pieces waits for the next one.

What becomes a placeholder:

- **Your own words** — `X-InferHub-Names-Words`, separated by commas, each percent-encoded where it is not ASCII
  (`%D0%93%D0%B5%D0%BE%D1%80%D0%B3%D0%B8` for Георги). Whole words, in any case. The words alone also mean `keep`.
- **What a pattern recognises** — emails, links, IBANs (with a correct check), card numbers (with a correct check digit), phone numbers
  that start with `+`, `0` or `(`, IPv4 addresses, amounts next to a currency (`€`, `$`, `£`, `лв`, `EUR`, `USD`, `BGN`…) and numbers of
  five digits or more. `Community:Names:Find` chooses which.
- **What your own machine finds** — with `Community:Names:FinderModel`, a model on one of your own nodes reads the request first and
  names the people, organisations and places in it (`PERSON_1`, `ORG_1`, `PLACE_1`). It runs only when a machine of another owner could
  answer. If none of your nodes can run it, or it gives no list, **the request is not sent** (`503`).

`POST /api/community/names {"text": "…"}`, with the same headers, shows what a machine of another owner would be sent, without sending it.

- **Your own machines get the text as it is**, and so does a cloud provider you configured. Only what goes to a machine of another owner
  is changed.
- It works on every chat and completion route, on batches and on scattered documents. On an embedding it is a `400`: a vector of
  placeholders is not the vector you asked for.
- The values are kept for as long as the request runs and are never written down or logged. `GET /api/admin/community` counts how
  many were replaced.

**Know what it does not do:**

- **It only replaces what it recognises.** A name not in your list that the finder misses, a nickname, an address written in an odd way,
  a phone number like `555-123-4567` — these are sent as they are. The topic of the request is always visible.
- Pictures, and the `context` of an `/api/generate` call, are sent as they are.
- A model may rewrite a placeholder (`Name_1`, `NAME 1`); then you read it as it was written. Numbers that a task needs to calculate
  with become placeholders too: leave out `amount` and `number` for such work.

| `Community:Names:` | Default | |
|---|---|---|
| `Find` | all | The patterns: `email`, `link`, `iban`, `card`, `phone`, `ip`, `amount`, `number`; `none` for none. |
| `FinderModel` | — | A model on your own nodes that finds people, organisations and places. |
| `FinderSeconds` | `60` | How long the finder may take before the request is refused. |
| `FinderMaxChars` | `32000` | The longest text the finder reads; a longer request with `keep` is refused (`413`). |

### Signed statements: one line per period, a proof per account (v3.143+)

The book's hashes prove its order to whoever holds the file. With `Community:Statements` the coordinator also **publishes** what it
holds: when a period ends it signs one statement of the whole book, the same for everybody, and each account can prove its own line
against it. This is what a payout program — or later a contract — needs, and nothing here talks to a chain or a wallet.

```jsonc
"Community": { "Enabled": true, "Statements": { "Enabled": true, "PeriodHours": 24 } }
```

```http
GET  /api/community/statements                       (any client key)
→ { "coordinator": "3f9a…", "statements": [ { "number": 1, "start": "2026-12-22T00:00:00+00:00", "end": "2026-12-23T00:00:00+00:00",
      "seq": 412, "bookHash": "9c1e…", "root": "51d0…", "accounts": 7, "issued": 50000000, "withdrawn": 0, "key": "MFkw…", "signature": "…" } ] }

GET  /api/community/statements/1/proof   X-InferHub-Points: ihp1.…        (the account's own line)
→ { "statement": { … }, "leaf": { "account": "ih1…", "microPoints": 1250000, "withdrawn": 0 }, "proof": [ { "hash": "…", "left": true }, … ] }

GET  /api/admin/community/statements/1/proof?account=ih1…                 (any line, for the program that pays)
POST /api/admin/community/withdraw    { "account": "ih1…", "points": 1.25 }
→ { "entry": { "seq": 413, "type": "withdraw", "from": "ih1…", "to": "settled", … }, "available": 0 }
```

- **A statement covers everything written before its end**: the last entry's number and hash (which fixes every entry before it), and the
  root of a tree over every account — what it has and all it has withdrawn. It is signed with the key that signs receipts; its fingerprint
  is the `coordinator` above.
- **One per period, written once, when the period is over.** Periods start at whole multiples of `PeriodHours` since 1970 (UTC), so 24 is
  a calendar day. A hub that was down signs one statement over the gap. Statements are kept in `statements.jsonl` beside the book; on start
  each is checked against the book, and a book that no longer says what was signed (an older copy put back) stops the start.
- **Your own line needs your key**: the token a node makes (`POST /api/control/community/token`), whether or not this coordinator charges.
- **A withdrawal is the operator's**: it moves points to an account called `settled`, never more than is available (held points are not),
  and its entry number is what the payout program records. The account's owner asking to be paid, and where to, is the program's business.
- **Check it without us**: `deploy/community/verify_statement.py` checks the signatures, the chain of statements, a proof, and a whole
  `points.jsonl` against its statements, in Python.

**Know what it does not do:** a statement proves what was signed, not that the work was fair or that every earning was written; it is
published to whoever asks this coordinator, so two owners must compare what they were given (one hash each) to catch two books. Points
are still not money.

| `Community:Statements:` | Default | |
|---|---|---|
| `Enabled` | `false` | Needs `Community:Enabled` and `Persistence=file`. |
| `PeriodHours` | `24` | 1–744. |

### A long answer as a job you can follow (v3.103+)

A chat that takes minutes — a big model, a model split across several nodes, a fleet that is full —
does not have to be one HTTP connection held open. Submit it as a **job**: the hub answers at once
with an id, runs the request the way `/api/chat` would, and keeps a status that the caller, the node
running it and the hub itself all read and update.

```http
POST /api/jobs
{ "kind": "chat", "request": { "model": "wizardlm-70b-split", "messages": [ { "role": "user", "content": "…" } ] } }

202 Accepted
Location: /api/jobs/8755d357-7f7a-493b-984b-09eeb1c3797e
{ "id": "8755d357-…", "status": "queued", "stage": "waiting", … }
```

| Route | Answers |
|---|---|
| `POST /api/jobs` | `202` with the status. `request` is the body `/api/chat` or `/api/generate` takes; `kind` is `chat` or `generate`. |
| `GET /api/jobs/{id}` | The status: `queued` · `running` · `succeeded` · `failed` · `cancelled`, the stage, the node, pieces so far, tokens and tokens per second. |
| `GET /api/jobs/{id}/events` | The same status as server-sent events, each time it changes, ending with the last one. |
| `GET /api/jobs/{id}/result` | `200` with the answer `/api/chat` would have given. While it runs: `202` with the text so far and `done: false`. A failed job answers its own error status. |
| `DELETE /api/jobs/{id}` | Cancels a running job (the node is told to stop), or drops a finished one now. |
| `GET /api/jobs` | This client's jobs. |
| `GET /api/admin/jobs` | Every client's jobs, for an operator — also the console's **Jobs** panel. |

The stages of a running job are `sent` (dispatched), `preparing` (the node has it and its engine has
produced nothing yet — it is loading the model or reading the prompt) and `generating`. **`preparing`
is the node's own word**: a node reports on a followed job when it gets it, when the first piece
arrives and every two seconds, so `node.reportedAt` going stale means the node went quiet, not the
model. The node's owner sees the same jobs at `GET /api/control/jobs`.

**For a model split across nodes** the status carries the group: whether it is ready, why not, and
for each member its layers and how much of its share the head has sent it.

```json
"stage": "preparing",
"detail": "group starting: 18420 of 25022 MiB sent to its members",
"group": { "name": "wizardlm-70b-split", "ready": false, "state": "starting",
           "members": [ { "node": "shard-b", "layers": 27, "expectMiB": 12511, "sentMiB": 9210 } ] }
```

What a job does differently from the blocking route:

- **It waits out a `503`.** A full fleet, a group coming back together after a member left, owners
  not sharing right now: `/api/chat` answers these with `Retry-After`; a job stays `queued` with the
  reason as `detail` and goes when it can, for up to `Jobs:QueueSeconds`.
- **It has its own deadline**, `Jobs:DeadlineSeconds` (an hour), instead of `Dispatcher:TimeoutSeconds`.
- **It is not sent twice.** A node that disappears after producing part of the answer fails the job
  (`node_lost`); the caller decides whether to submit again.

A job is its submitter's: another client's id is a `404`. The status holds names, counts and times —
never the request or the answer. **By default everything is in memory**: a finished job and its answer
stay for `Jobs:RetentionSeconds` (ten minutes) or until deleted, nothing is written to disk, and a hub
restart loses every job — unless `Jobs:Persistence=file` (v3.118, below). `Jobs:Enabled=false` turns the
routes off.

A solo node serves the same jobs since v3.120 (below). Not there yet: a retrieval header on a submit
is refused rather than applied; in a cluster a job lives on the hub that accepted it.

#### A job kept across a restart, and asked in OpenAI's shape (v3.118+)

`Jobs:Persistence=file` keeps each job's record, and a finished job's answer, under `Jobs:DataDirectory`
(`/data/jobs` in the image). A hub that restarts reads them back before it answers anything, so a caller
holding a job id still gets its answer:

```json
"Jobs": { "Persistence": "file", "DataDirectory": "/data/jobs", "RetentionSeconds": 600 }
```

- **The answer is kept for `RetentionSeconds` and not one second longer**, counted again on load: a hub
  that was down for a day deletes yesterday's answers before it serves its first request. `DELETE` removes
  the files at once.
- **The request is never written.** A job the restart caught waiting or generating comes back `failed`
  with code `hub_restarted` (503, `Retry-After: 1`) and a sentence telling the caller to submit it again;
  it is not sent a second time, because the hub kept no copy of what was asked.
- `none` (the default) writes nothing, as before. An unknown value stops the hub at startup.

**OpenAI's shape.** The same jobs answer under `/v1/jobs`, where `request` is the body
`/v1/chat/completions` (or `/v1/completions`) takes and the result is the object it returns:

```http
POST /v1/jobs
{ "kind": "chat.completions", "request": { "model": "llama3", "messages": [ { "role": "user", "content": "…" } ] } }

GET /v1/jobs/{id}/result
200 { "object": "chat.completion", "id": "chatcmpl-<job id>", "choices": [ { "message": { "content": "…" }, "finish_reason": "stop" } ], … }
```

While it runs, `/result` is a `202` with the text so far and `finish_reason: null`; errors use OpenAI's
error envelope. On `/api/jobs` the same thing is `"dialect": "openai"`. The node still sees Ollama's
request, as it does for `/v1/chat/completions`.

#### Retry a text job without starting another (v3.119+)

Send an optional `Idempotency-Key` on `POST /v1/jobs` or `POST /api/jobs`. Generate a random UUID
once for each logical job and reuse it if the submit times out or its response is lost:

```http
POST /v1/jobs
Content-Type: application/json
Idempotency-Key: 39514188-76b7-4cc7-a291-bc9d87dfe4c9

{"request":{"model":"llama3","messages":[{"role":"user","content":"Summarize these notes."}]}}
```

For the same client, endpoint, JSON payload and routing options, the hub returns `202 Accepted`
with the original job ID, the same `Location` and the current status. This applies to simultaneous
submissions and finished jobs. Keep the JSON property order and routing headers the same on a retry.
A different valid request with the same key returns `409 Conflict` (`idempotency_key_conflict` in
the OpenAI error envelope). A key must be a single value of 1–128 printable ASCII characters,
excluding spaces and commas. An omitted key starts a new job on each accepted submit.

The key is scoped to the submitting client on one coordinator and is held while the job is retained.
Deleting or evicting the job, or reaching `Jobs:RetentionSeconds` after it finishes, allows the key
to be used again. Send retries to the same coordinator in clustered deployments.
`Jobs:Persistence=file` restores the association after restart from digests of the key and request.
An interrupted job still reports `hub_restarted`. To start a new execution after that failure,
submit with a fresh key.

#### Text jobs on a node with no coordinator (v3.120+)

A node in solo mode (`LocalApi:Enabled=true`) serves `/api/jobs` and `/v1/jobs` itself: the same
bodies, the same status, the same answer in both dialects, `Idempotency-Key`, and `Jobs:Persistence=file`
with the same rules (the image keeps them under `/data/jobs`). It is the coordinator's own code, moved
into the shared library, so the two cannot disagree about what a caller sees or how long an answer is kept.

```http
POST http://localhost:5081/v1/jobs
{ "request": { "model": "llama3", "messages": [ { "role": "user", "content": "…" } ] } }

GET http://localhost:5081/v1/jobs/{id}/result
```

What differs on a node:

- **The wait is the node's slot gate.** With `Node:MaxConcurrency` set, a job that finds every slot
  taken stays `queued` ("all 1 of this node's slots are busy") and goes when one frees, for up to
  `Jobs:QueueSeconds`. With no cap a job goes straight to the engine.
- **One owner.** Every job on the box belongs to the same caller, and `GET /api/jobs` lists them all;
  there is no `/api/admin/jobs`.
- The `Jobs:` section is the coordinator's, with the same defaults.

#### Text jobs across a coordinator cluster (v3.121+)

With [active-active coordinators](#active-active-every-coordinator-serves-v392) behind a load balancer, a job is
submitted on one member and polled on whichever one the balancer picks next:

- **A job goes where the model is.** A submit to `/api/jobs` or `/v1/jobs` for a model no node of this member holds,
  and another member's nodes do, is passed to that member once; the `202` comes back with
  `X-InferHub-Forwarded-To` and a `Location` any member answers.
- **Its id works on any member.** `GET` / `DELETE` of `/api/jobs/{id}` or `/v1/jobs/{id}` — the status, `/result`,
  `/events` — on a member that does not hold the job is passed to the one that does.
- **`Jobs:Persistence=postgres`** keeps each job's record and a finished job's answer in the cluster's own Postgres
  (`Cluster:ConnectionString`, table `text_jobs` in `Cluster:Schema`) for `RetentionSeconds`. Any member then
  reads a finished answer after the member that ran it has gone. A job that was running on a member that stopped
  comes back `failed` with code `hub_restarted`, naming that member, and is not sent again (the request is never
  stored). For the few seconds before the cluster notices a member is gone, asking for its job is a `503` with
  `Retry-After` and code `job_elsewhere`, not a 404. `postgres` is refused at startup without `Cluster:Enabled`.

```jsonc
"Jobs": { "Persistence": "postgres" },
"Cluster": { "Enabled": true, "Mode": "active-active", "InstanceId": "hub-a", "AdvertiseUrl": "http://hub-a:8080/" }
```

In standby mode, a standby now refuses `/api/jobs` (as it refused `/v1/jobs`), and with `postgres` a promoted
standby answers for the old active's jobs. **Still per member:** `GET /api/jobs` lists this member's jobs, and an
`Idempotency-Key` retry that reaches another member starts a second job.

#### A file of requests in, a file of answers out (v3.122+)

Ten thousand prompts to run overnight do not need ten thousand requests. The coordinator speaks OpenAI's Batch API:
upload a JSONL file, create a batch from it, come back for a file of answers. Any OpenAI SDK works unchanged:

```python
from openai import OpenAI
client = OpenAI(base_url="http://hub:5080/v1", api_key="...")

f = client.files.create(file=open("requests.jsonl", "rb"), purpose="batch")
b = client.batches.create(input_file_id=f.id, endpoint="/v1/chat/completions", completion_window="24h")
# ... later
b = client.batches.retrieve(b.id)          # status, request_counts {total, completed, failed}
answers = client.files.content(b.output_file_id).text
```

Each line of `requests.jsonl` is `{"custom_id": "...", "method": "POST", "url": "/v1/chat/completions", "body": {...}}`;
`url` is `/v1/chat/completions`, `/v1/completions` or `/v1/embeddings`, the same for every line of a batch. Each line of
the output is `{"id", "custom_id", "response": {"status_code": 200, "request_id", "body": {...}}, "error": null}`, in the
input's order; lines that did not get a 200 go to `error_file_id` instead.

- **A line is an ordinary request.** It passes the same admission, client limits, routing, queues, organisations,
  providers and metering as the route it names, on behalf of the key that created the batch.
- **A few at a time, behind everyone else.** `Batches:Parallel` (4) lines per batch are in flight at once. With
  [priority classes](#priority-classes-v386) on, they run as `background` (`Batches:Priority`) — they never go above the
  client's own class.
- **"Not now" is waited out.** A full fleet (503) or the client's own rate limit (429) makes the line wait and try again,
  until the batch's window (`Batches:WindowSeconds`, 24 h) ends; the lines still unanswered then are `batch_expired`.
  `POST /v1/batches/{id}/cancel` stops the lines in flight (the node is told) and starts no other.
- **A bad file is refused whole.** The create call checks every line (`custom_id` unique, `method` POST, `url` the
  batch's endpoint, `body.model` set) and answers a `failed` batch with `errors` by line number; nothing is sent.
- **In memory by default.** The files are prompts and answers. They are kept `Batches:RetentionSeconds` (24 h) or
  until `DELETE /v1/files/{id}`, all files together are bounded by `Batches:MaxStoredBytes` (512 MiB; an upload past it is
  a 503, nothing is dropped to make room), and with `Batches:Persistence=none` **a coordinator restart loses every file
  and batch**. The upload is never written to disk, not even as a temp file. To keep batches across a restart, see
  [below](#a-batch-outlives-its-hub-v3123).
- A file and a batch belong to the key that made them. `GET /api/admin/batches` lists every batch with its client and
  counts, never a line. In an [active-active cluster](#active-active-every-coordinator-serves-v392) a batch, its files and
  a create that names an input file are found on the member that holds them.

| Key | Default | |
|---|---|---|
| `Batches:Enabled` | `true` | off answers `/v1/files` and `/v1/batches` with a 404 naming the key |
| `Batches:MaxFileBytes` | 32 MiB | one upload |
| `Batches:MaxRequestsPerBatch` | 10 000 | lines in one file |
| `Batches:MaxActivePerClient` | 4 | unfinished batches per key; then 429 |
| `Batches:LineDeadlineSeconds` | 3600 | one line's dispatch deadline, in place of `Dispatcher:TimeoutSeconds` |

Not offered: a batch on a solo node, `/v1/responses` lines.

#### A batch outlives its hub (v3.123+)

A batch runs for hours, and a coordinator gets updated, restarted or rebooted in the middle of one. With
`Batches:Persistence=file` the hub keeps, under `Batches:DataDirectory` (the image: `/data/batches`):

- each batch's record — status, times, counts, and while it runs each line's `custom_id`;
- **each answer as it arrives**, the line that will go into the output file;
- the output and error files once the batch ends.

**It never keeps the input file.** That file is your prompts, and the coordinator does not write prompts to disk. So a
batch the restart caught is not resumed — it comes back ended, with what it had:

```json
{"id": "batch_…", "status": "failed",
 "errors": {"data": [{"code": "hub_restarted", "message": "the hub restarted while this batch ran: 412 of 1000 requests were answered and are in the output file; …"}]},
 "output_file_id": "file-…", "error_file_id": "file-…",
 "request_counts": {"total": 1000, "completed": 412, "failed": 588}}
```

The output file holds every line answered 200. The error file holds the rest, in the input's order; the lines that
never got an answer carry `"error": {"code": "hub_restarted"}` — resubmit those `custom_id`s and nothing else. Nothing
is sent again by the hub. A batch you had asked to cancel ends `cancelled` instead. Ended batches and their files are
served after the restart as before, and anything past `RetentionSeconds` is deleted when the hub starts, not served.

In a coordinator cluster, `Batches:Persistence=postgres` keeps the same in the cluster's own database (`Cluster:ConnectionString`,
tables `batches`, `batch_answers` and `batch_files` in `Cluster:Schema`; refused at startup without `Cluster:Enabled`).
Any member then serves an ended batch, answers `503 batch_elsewhere` + `Retry-After` while the member running it is alive,
and ends a stopped member's batch the same way a restart would.

The console has a **Batches** panel (every client's batches: endpoint, status, lines answered and failed, where they are
kept — never a line), and `/metrics` carries `inferhub_batches{status}`, `inferhub_batches_ended_total{status}`,
`inferhub_batch_lines_total{outcome}` and `inferhub_batch_stored_bytes` while batches are on.

| Key | Default | |
|---|---|---|
| `Batches:Persistence` | `none` | `file` or `postgres`; an unknown value fails startup |
| `Batches:DataDirectory` | `./data/batches` | where `file` keeps them |

#### Batches on a node with no coordinator (v3.134+)

A node in solo mode (`LocalApi:Enabled=true`) answers `/v1/files` and `/v1/batches` itself, so the same OpenAI SDK script
runs a file of prompts on a laptop overnight with no hub at all:

```python
client = OpenAI(base_url="http://localhost:5081/v1", api_key="your-local-key")
f = client.files.create(file=open("prompts.jsonl", "rb"), purpose="batch")
b = client.batches.create(input_file_id=f.id, endpoint="/v1/chat/completions", completion_window="24h")
```

It is the coordinator's own code, moved into the shared library: the same objects, statuses, errors, caps, window, output
and error files, and `Batches:Persistence=file` with the same rules (the node images keep them under `/data/batches`; a
batch a restart caught ends `failed` with `hub_restarted` and the answers it had, and the prompts are never written).
What differs on a node:

- **Lines run on the node's own engine**, `Batches:Parallel` at a time. When `Node:MaxConcurrency` or the node's resource
  cap says "not now", a line waits and tries again until the window ends — a busy node is never written as a failure.
- **One owner.** Every file and batch on the box belongs to the same caller; `GET /v1/batches` lists them all, and there
  is no `/api/admin/batches`. No priority classes, organisations or providers, and `postgres` persistence fails startup.
- The `Batches:` section is the coordinator's, with the same defaults; `Batches:Priority` is read by a hub only.

### A long context kept on the card, in RAM and on disk (v3.106+)

A model with a big context can hold a whole book, a codebase or months of notes. The cost is time: the first time a model reads
600k tokens it takes half an hour, and if another conversation takes the slot, the next question about the book pays that
again. `Serve:Context` keeps a long context the way a CPU keeps memory, in three tiers:

| tier | where | what it costs to come back |
|---|---|---|
| slot | the engine's KV (on the card, or in RAM with `--no-kv-offload`) | nothing — it is already there |
| RAM | llama.cpp's own prompt cache (`--cache-ram`) | a copy |
| disk | slot files the node writes, restores and deletes | a read |

```json
"Backend": { "Engines": { "ornith": {
  "Type": "llamacpp",
  "Serve": {
    "Executable": "C:/llama/llama-server.exe",
    "Model": "D:/models/ornith-35b-q4_k_m.gguf",
    "Arguments": ["-c", "655360", "-ngl", "99", "--n-cpu-moe", "20", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0",
                  "--rope-scaling", "yarn", "--rope-scale", "4", "--yarn-orig-ctx", "262144"],
    "Context": { "Enabled": true, "DiskMaxGiB": 64, "RamMiB": 16384 }
  } } } }
```

- **What goes to disk is a clean prefix.** Before a turn that grew enough, the node takes the part of the conversation every
  later turn starts with (everything before the last question), has the engine compute exactly that, and writes it. The next
  question only adds to it. A file holding the last answer would be useless to a model that keeps state in recurrent layers,
  as ornith does: it would compute everything again.
- **What stays is decided by use.** When `DiskMaxGiB` is full, the file restored least often and least recently goes first.
  `POST /api/control/context/{engine}/{id}/pin` keeps one forever, for a book you want as memory. `DELETE` removes one.
- **Visible:** `GET /api/control/context` on the node, and the coordinator's Engines panel. Each shows how many requests came
  from the slot, RAM and disk and how many were computed, plus the files and their sizes. Counts and sizes only, never text.

Measured with ornith (35B MoE, Q4_K_M) on a 24 GB card, through the node:

| | time |
|---|---|
| a 34k-token document, first question | 37.6 s |
| the same conversation, next question (slot) | 1.6 s |
| the document again after another one (disk) | 2.5 s |
| after restarting the node or the engine (disk) | 2.1–3.1 s |
| 620k tokens (two novels), computed / restored from disk | 34 min / 5.5 s (6.8 GB file) |

The active context itself is never on disk: every new token reads all of it, so a tier on disk would be a disk read per token.
To make a bigger active context fit, use `-ctk/-ctv q8_0` (half the KV), `--n-cpu-moe N` (a MoE's experts in RAM, more card for
context) or `--no-kv-offload` (all of the KV in RAM, slower). One model behind `Serve:Model`, chat, text only. Ollama has no
slot files; there, `OLLAMA_KV_CACHE_TYPE=q8_0` and `num_ctx` are what you have.

A context this long is good for finding and quoting: three facts hidden at 10 %, 50 % and 90 % of the 620k tokens came back
exactly. It is not a substitute for reading, though: asked about the plot of the epilogue, the model answered wrong.

### A sealed node (v3.82+)

One setting for a node that must not reach the internet: `Node:Sealed=true`. It talks to its
coordinator and to its own network, and nothing else. What it needs from outside, it gets
**through the coordinator**.

```bash
# on the node
Node__Sealed=true
# on the coordinator — the node's one way out
Relay__Enabled=true
```

- **It refuses to start with a door open, and names every one.** A `chatgpt`, `openrouter`,
  `anthropic` or `gemini` engine, or any engine at a public `BaseUrl`. An Ollama outside this
  network. `LocalApi:Urls` on a wildcard or a public address (loopback or one private address is
  fine). A corpus kept elsewhere. `HuggingFace:Enabled` with no coordinator and no local mirror.
  `Ollama:Supervisor:AutoInstall`, `Update:Check`/`Auto`/`AllowFromHub` from GitHub (3.104+: use `Update:Source=coordinator`),
  `Tools:AllowModelDownload` with no coordinator (3.124+: with one, [it goes through the hub](#tool-weights-for-a-sealed-node-v3124)),
  and any `CloudMedia` provider. You get the whole list in one error,
  so you fix it in one edit.
- **"Local"** means loopback, private and link-local addresses, `100.64.0.0/10` (a Tailscale
  mesh), a single-label name (a container, a LAN host), and `.local`, `.lan`, `.internal` and
  `.home.arpa`. A public name counts as outside, even if it resolves to `10.x` today.
- **Running, every HTTP client of the node refuses a non-local host** other than the coordinator.
  The boot check covers the keys, and this covers any code path the list missed.
- **Its Ollama stays home.** The Ollama the node starts gets `OLLAMA_NO_CLOUD=1` (no cloud models,
  no web search) and `HF_HUB_OFFLINE=1`. Tool workers start with a cleared environment and fetch
  only what `Tools:AllowModelDownload` allows. Ollama's cloud models
  are never reported to the hub and are refused if asked for by name. If you started that Ollama
  yourself, the node checks its `/api/status` and logs an error until you set `OLLAMA_NO_CLOUD=1`
  there.
- **Downloads go through the coordinator.** An Ollama pull, a Hugging Face link, the model
  catalogue and *Check fit* all use the hub's relay, at
  `/node/relay/{hf|ollama-registry|ollama-library}/…`, behind the node enrollment secret. The hub
  follows the CDN redirects itself and streams the bytes, ranges included, so the node never
  addresses Hugging Face, `registry.ollama.ai`, `ollama.com` or their CDNs. For an Ollama pull,
  the node opens a registry on its own loopback for the length of that one pull. Ollama pulls from
  it, and the model lands under the name you asked for.
- **What downloads by itself is refused, with the way that works.** A llama.cpp router pull
  (llama-server fetches from Hugging Face itself) and a Strata install (its setup does) are
  refused. For a GGUF, send it as a Hugging Face link instead: the store downloads it through the
  relay.
- `Relay:Enabled` is `false` by default (a 403 that names the key). Point `Relay:HuggingFace`,
  `Relay:OllamaRegistry` and `Relay:OllamaLibrary` at mirrors if the hub must not reach them
  either. A sealed node shows a `sealed` pill in the console and `sealed: true` on `/api/status`.
  The hub logs a warning when a sealed node connects while its relay is off.
- **It is not a firewall.** It is a promise the node keeps about its own code and the processes it
  starts. An Ollama somebody else runs, or a process started by hand, is still yours to fence.

### The hub keeps what it relayed (v3.83+)

Every byte a [sealed node](#a-sealed-node-v382) downloads crosses its coordinator. Without a
cache it crosses again for the next node: ten sealed nodes given the same model pull it ten times
over the one uplink the hub has. `Relay:Cache` keeps each blob the relay passed on, so the second
node's pull comes from the hub's disk.

```bash
# on the coordinator
Relay__Enabled=true
Relay__Cache__Enabled=true
Relay__Cache__MaxGiB=200        # least recently served goes first
Relay__Cache__KeepFreeGiB=20    # never fill the disk past this
```

- **It keeps blobs by the sha256 the upstream named, and nothing else.** An Ollama registry blob is
  addressed by its digest. A Hugging Face LFS file is named by the hash Hugging Face sends on the
  resolve (`X-Linked-Etag`). Manifests, model pages and the catalogue change, are small, and are
  always relayed live.
- **The upstream is still asked every time.** The first hop of every request goes to Hugging Face
  or the registry, with the node's own token. It decides whether this node may have the file (a
  gated repo) and what `main` points at today. Only the body behind its redirect can come from the
  cache. So a node without access to a gated repo does not get it because another node downloaded
  it, and a cached copy can never be an old version.
- **It is hashed while it is written** and kept only if the bytes match. A mismatch is relayed as
  before (the node checks its own download) and counted, never kept.
- **Ollama pulls in parts.** The hub relays the parts as before and fetches the whole blob once,
  beside them, so the first node never waits for a download it did not ask for. A whole download
  (a Hugging Face file) is kept as it passes.
- **You can see it.** Answers carry `X-InferHub-Relay-Cache: hit` or `miss`. `/api/status` has a
  `relay.cache` block (entries, bytes, hits, misses, kept, discarded, skipped, bytes served) and
  `/metrics` has `inferhub_relay_cache_*`. Both appear only while the cache is on.
- **Off by default, and it is the hub's sixth on-disk exception.** It writes under
  `Relay:Cache:DataDirectory` (`/data/relay` in the image). Deleting the directory costs a
  download, never a wrong answer. Nodes need nothing new: a 3.82 node gets the cache the day its
  hub turns it on.

### Models supplied through the coordinator (v3.84+)

A [sealed node](#a-sealed-node-v382) downloads through its hub, and the hub [keeps what it
relayed](#the-hub-keeps-what-it-relayed-v383), but the hub is still a relay: a model is fetched
the moment a node asks for it, and a hub with no internet has nothing to relay. `Relay:Supply`
makes the hub the fleet's source instead. An admin fetches a model once, or imports it from a
disk, and the hub answers its sealed nodes from its own disk without asking anybody.

```bash

# on the coordinator
Relay__Enabled=true
Relay__Supply__Enabled=true
Relay__Supply__Only=true                # optional: nothing that is not supplied, ever
Relay__Supply__ImportDirectory=/import  # where a carried-in disk is mounted
```

```http
POST /api/admin/supply         {"ollama": "qwen3:8b"}
POST /api/admin/supply         {"huggingFace": "owner/repo", "revision": "main", "include": ["*Q4_K_M.gguf"]}
POST /api/admin/supply/import  {"path": "disk1", "name": "qwen3:8b"}
GET  /api/admin/supply         the models, their sizes, and the jobs
DELETE /api/admin/supply/{id}
```

The console has a **Supplied models** panel for the same calls.

- **Fetched once and checked.** A fetch is a job (202). It reads from `Relay:OllamaRegistry` and
  `Relay:HuggingFace`, so a mirror beside the hub works too. Every Ollama blob is checked against
  its digest, every Hugging Face file against its sha256 (or, for a small file, its git oid), and
  every size. A model is supplied whole or not at all: a file that does not match fails the job
  and is deleted.
- **Imported offline.** An air-gapped hub reads a directory under `Relay:Supply:ImportDirectory`,
  in the layout an internet-side machine already has: an Ollama models directory
  (`~/.ollama/models`), a Hugging Face cache (`models--owner--repo`, as `huggingface-cli download`
  leaves it), or another hub's supply directory. Each file is hashed as it is copied, and the source
  is left as it was. A path that leaves the import directory is refused.
- **The upstream is not asked.** That is the difference from the cache. The admin's fetch was the
  decision, so a supplied model is served as it was on the day it was fetched: `main` stays the
  commit it pinned, `qwen3:8b` stays that manifest. Fetch it again to update it.
- **`Only` closes the last door.** With `Relay:Supply:Only=true`, anything not supplied is a `404`
  that names the key, and the hub fetches nothing for a node. A node's pull ends with that sentence,
  not with Ollama's "file does not exist". Browsing the catalogue on a sealed node does not work
  under `Only` (library pages are not models). `GET /api/admin/supply` is the list.
- **Nodes need nothing new.** The hub answers the same paths a 3.82 sealed node already asks
  through the relay: the Ollama registry's manifests and blobs, Hugging Face's revision, tree,
  model info and resolve.
- **You can see it.** Answers carry `X-InferHub-Relay-Supply: supplied` (or `not-supplied` on a
  refusal). `/api/status` has `relay.supply` and `/metrics` has `inferhub_relay_supply_*`. Both
  appear only while the supply is on.
- **Off by default, and it is the hub's seventh on-disk exception.** It writes under
  `Relay:Supply:DataDirectory` (`/data/supply` in the image). Nothing is evicted; a fetch or an
  import that would leave less than `KeepFreeGiB` (20) free is refused before it starts. A gated
  Hugging Face repo needs the hub's own token in `Relay__Supply__HuggingFaceToken`.

### Tool weights for a sealed node (v3.124+)

Before 3.124 a sealed node refused to start with `Tools:AllowModelDownload` on, so Whisper, Piper,
the reranker and the picture models ran only on weights somebody copied onto the box. Now, on a
sealed node with a coordinator, that key means "download through the coordinator", like every other
download the node makes.

```bash
# on the node (the :tools, :diffusion and :all images already set the second line)
Node__Sealed=true
Tools__AllowModelDownload=true
# on the coordinator
Relay__Enabled=true
```

- **The workers ask the node, and the node asks the hub.** The node opens a Hugging Face endpoint on
  its own loopback and gives the workers `HF_ENDPOINT` pointing at it. Every Hugging Face library,
  and Piper's voice fetch, already honours that variable, so no worker changed. The node passes
  each request to the hub's relay with its own credentials. The enrollment secret never reaches a
  Python process, and the address carries a random key so other processes on the machine cannot use it.
- **The relay's cache and supply apply.** With `Relay:Cache`, the second node's Whisper weights come
  from the hub's disk. With `Relay:Supply:Only`, a worker gets only what the admin supplied, and
  its error says so:
  `'hf/api/models/Systran/faster-whisper-tiny/revision/main' is not supplied by this coordinator …
  an admin supplies a model with POST /api/admin/supply`. Supply it, and the next request works:

  ```http
  POST /api/admin/supply  {"huggingFace": "Systran/faster-whisper-tiny"}
  POST /api/admin/supply  {"huggingFace": "rhasspy/piper-voices", "revision": "c10ece1aade47bb51c153c893d14e5bf8e5b7117", "include": ["bg/bg_BG/dimitar/medium/*"]}
  ```

  A Piper voice is pinned to a commit in its catalogue entry (`python/voices/`), so supply it at
  that revision, with `include` naming just its folder: the repository holds every voice.
- **Hub fixes every sealed node gets.** The relay now returns what Hugging Face says about a file on
  the first hop of a download (its commit, sha256 and size), which `huggingface_hub` requires and the
  CDN does not send. A supplied repository's file list now carries the field `snapshot_download`
  reads. Neither change needs anything on the node.
- **With no coordinator it is still refused**, with a sentence that says so. A manifest sandboxed
  with `network: false` cannot reach the loopback either, and the node warns about it as before.

### A sealed node updates through its coordinator (v3.104+)

Until 3.104 a sealed node could not use the [self-update](#a-windows-node-from-one-setup-kept-current-v366):
GitHub is outside its network, so the boot check refused `Update:Check` unless the site ran a
mirror of GitHub's release list. Now the hub's supply holds node releases too, and a sealed node
reads them through the relay it already uses for models.

```bash
# on the coordinator (with Relay:Enabled and Relay:Supply:Enabled)
POST /api/admin/supply         {"release": "latest"}      # or "v3.104.0"
POST /api/admin/supply/import  {"path": "releases"}       # a disk holding the setup and its .sha256

# on each sealed node
Update__Source=coordinator
Update__Check=true
Update__AllowFromHub=true      # press Update in the console's Versions & updates panel
```

- **Only what an admin supplied.** The hub never relays GitHub's release list to a node. A node
  sees the releases in the supply and nothing else, with or without `Only`. A new tag on GitHub
  does not reach a sealed fleet, including nodes with `Update:Auto`, until an admin supplies it.
- **Checked twice.** The hub keeps a setup only if it matches the SHA-256 published beside it,
  and the node checks it again when it downloads it. As before, that checksum comes from the same
  release: it catches a broken download, not a hostile release.
- **Nothing new on the node's side.** `/node/relay/releases` answers in GitHub's shape, so the
  node's own update check reads it unchanged. It asks the hub it is connected to now, so after a
  failover it asks the new one. `Update:Source=coordinator` is refused on a node that is not
  sealed. An older sealed node can use the supply too, with
  `Update:Source=http://<hub>/node/relay/releases` when the hub has a local name.
- **The site plan now installs a node that boots.** In 3.89–3.103, the Windows command in
  `POST /api/admin/site/nodes` installed a sealed node with the setup's default updates (automatic,
  from GitHub), and the sealed boot check refused that. The plan now passes
  `/Updates=request /UpdateSource=coordinator`, and `/Sealed=yes` on its own also sets
  `Update:Source=coordinator`.
- **You can see it.** The **Supplied models** panel has a *Supply a node release* box, `/api/status`
  has `relay.supply.releases`, and the site checklist has a recommended line, `updates-supplied`.
- **Only Windows nodes can apply an update.** A node installed by the setup applies one. A Docker
  node reports what is available, and you update it with `docker pull` from your own registry.

### An audit trail (v3.85+)

Who used which key, from where, for which model, and which machine ran it — without the content.
Turn it on at the hub and it appends one JSON line per request to a file per UTC day.

```bash
# on the coordinator
Audit__Enabled=true                 # off by default
Audit__RetentionDays=90             # day files older than this are deleted
```

```json
{"at":"2026-10-31T19:45:57Z","event":"request","who":"alice","remote":"10.0.0.5","method":"POST",
 "path":"/api/chat","status":200,"ms":20637,"model":"qwen2.5:0.5b","capability":"chat",
 "nodes":["<gpu-d>","<gpu-c>"],"servedBy":"node"}
{"at":"2026-10-31T19:45:41Z","event":"node.disconnected","who":"node","node":"<gpu-d>","nodeName":"gpu-d"}
{"at":"2026-10-31T19:39:54Z","event":"request","who":"admin:d2a23839","method":"POST","path":"/api/admin/nodes/<id>/cordon","status":200}
```

```http
GET /api/admin/audit?from=2026-10-31T00:00:00Z&node=<id>&who=alice&model=&event=&status=401&limit=100
```

- **What a line says.** When; **who** — the client id a key resolved to, `admin:` and the first
  8 hex digits of the admin key's SHA-256, `loopback`, `node` for the relay, or `-` for a key that
  resolved to nobody; the remote address; the method and the **path, never the query string**;
  the status and the milliseconds (a stream is measured to its last byte); the model asked for and
  the kind of work; **every node a job of the request was sent to, in order** — a failover appends,
  so the last one answered it; and `X-InferHub-Served-By`.
- **What it never says.** A prompt, an answer, a body, a query string, a header value, a key, or a
  hash of any of them. The tests write a prompt and both keys through the real guards and grep the
  files for them.
- **What is recorded.** `/api`, `/v1`, the sealed nodes' relay and ChatGPT pairing. Reads of
  `/api/status` and of the admin API are not (the console polls them), **except a refused one** —
  a wrong key is recorded on every method — and a read of the trail itself. The node hub adds
  `node.registered`, `node.refused` (a wrong or missing enrollment secret, with its address; a node
  retrying with a stale secret writes one every five seconds) and `node.disconnected`.
- **Off the request path.** One writer appends; a full queue or an unwritable directory drops a
  line and counts it in `inferhub_audit_dropped_total`, it never slows or fails a request.
- **You can see it.** `/api/status` has `audit` (written, dropped, days, bytes) and `/metrics` has
  `inferhub_audit_*`, only while it is on. The files are plain JSONL; a log shipper can tail them
  (open them with shared read/write, the hub holds today's for append).
- **Off by default, and it is the hub's eighth on-disk exception.** Each coordinator of a cluster
  writes its own. Not covered: which node ran an async image or video job (the submit's line is
  written at its 202), and tamper-evidence — a box's root can edit any file.

### Priority classes (v3.86+)

When nodes fail or every one of them is busy, some work matters more than other work. Give each
client a class, and the hub keeps room for the essential ones and makes background work wait.

```bash
# on the coordinator
Priority__Enabled=true                       # off by default
Auth__Clients__0__Id=ops      Auth__Clients__0__Priority=essential
Auth__Clients__1__Id=team                    # normal, the default
Auth__Clients__2__Id=batch    Auth__Clients__2__Priority=background
Priority__ReserveSlots=1                     # free places background work may not take
Priority__BackgroundMaxWaitSeconds=600       # how long it waits before a 503
```

- **Background work leaves the last free places alone.** The hub counts the free places for the
  model on the nodes it can route to now: per node, what is left of its `MaxConcurrency` and of
  the model's slots, the lesser of the two. Background work goes only while more than
  `ReserveSlots` are free. Otherwise it waits. It is paused, not refused, until
  `BackgroundMaxWaitSeconds`.
- **A failed node is lost capacity.** A node that disconnects, is paused by its owner, is over its
  own limits or is cordoned has already left the count. So when nodes fail, background work is what
  waits first, while essential and normal work runs on what is left.
- **A wait does not overtake a higher class.** Requests waiting for a full fleet
  (`Queue:MaxWaitSeconds`) go in class order for the same model.
- **Essential work is not held for a slot.** With `Queue:SlotWaitSeconds` set, essential work goes
  straight to the engine instead of waiting at the hub.
- **A request may lower its own class** with `X-InferHub-Priority: background`, never raise it.
  A misspelt class in config fails startup.
- **You can see it.** `/api/status` has `priority` (per class: waiting, held, released, timed out,
  requests), `/metrics` has `inferhub_priority_*{class=…}`, and the [audit trail](#an-audit-trail-v385)
  gains `priority`. All only while it is on.
- **What it does not do.** It never stops a running job to make room. It covers chat and generate
  (`/api/chat`, `/api/generate`, `/v1/chat/completions`, `/v1/completions`) and, since v3.128,
  embeddings (`/api/embed`, `/api/embeddings`, `/v1/embeddings`, a batch's embeddings lines). Since
  v3.147 pictures and clips go by class too, [in their own queue](#the-queue-is-in-order-and-one-blocked-job-does-not-stop-it) —
  not tools or audio. A node that declares neither a concurrency cap nor slots has no
  count the hub can reserve from, so nothing is held for it.

### A certificate per node (v3.87+)

Every node used to prove itself with the same enrollment secret. Anyone with it could join, and
taking one node out meant changing the secret on all of them. Now the coordinator can issue each
node its own certificate, and revoke one node on its own.

```bash
# on the coordinator
Identity__Enabled=true                 # off by default
Identity__Require=true                 # optional: no certificate, no connection
```

```http
POST /api/admin/identity/tokens                  {"label": "gpu-3"}   → a one-time token, shown once
GET  /api/admin/identity                         the certificates, their state, the CA fingerprint
POST /api/admin/identity/nodes/{nodeId}/revoke   {"reason": "…"}      → revoked and disconnected now
```

```bash
# on the node, once
Coordinator__EnrollmentToken=ihn_…
```

- **The node's key stays on the node.** With a token and no certificate, the node makes its own
  ECDSA P-256 key under `<Node:DataDirectory>/identity/`, sends only the public half, and gets a
  certificate for its node id (`Identity:CertificateDays`, 90). The token is spent. The node
  renews by itself once two thirds of the certificate's life have passed.
- **Every connection is signed.** The hub connection and every relay request of a sealed node
  carry the certificate and a fresh signature over the node id, the time and a nonce. The hub
  accepts only a certificate it issued and has not revoked, a time within
  `Identity:ClockSkewSeconds`, and a nonce it has not seen. A captured set of headers is useless
  the second time. A certificate cannot register as another node.
- **Revoking is immediate.** The node is disconnected and refused from then on. A certificate that
  fails is never rescued by the shared secret sent beside it.
- **`Require` closes the old door.** Without it a node with no certificate can still use the
  shared secret, so existing fleets keep working while nodes enroll one by one. With it, the shared
  secret alone is refused.
- **Visible.** `/api/status` has `identity` (active, revoked, expired, pending tokens, refused,
  the CA fingerprint), `/metrics` has `inferhub_node_certificates{state}`,
  `inferhub_node_enrollment_tokens` and `inferhub_node_identity_refused_total`, and the
  [audit trail](#an-audit-trail-v385) names a certified node as `node:<id>`. All only while it is on.
- **Keep the directory.** It holds the CA key and the record of what was issued. Losing it means
  every node enrolls again; it never lets a node in. Each coordinator of an HA pair has its own CA.
- **Not mutual TLS.** The proof travels in headers, so it works through any proxy or tunnel in
  front of the coordinator. The certificates are standard X.509.

### Firewall rules for a sealed node (v3.88+)

A [sealed node](#a-sealed-node-v382) keeps InferHub's own code off the internet. It cannot stop
anything else on the machine. That is the operating system's firewall, so now the node writes the
rules for it and checks that they are in place.

```bash
InferHub.Node firewall powershell      # Windows Defender Firewall, run the output as Administrator
InferHub.Node firewall nftables        # Linux: save the output, then nft -f it as root
InferHub.Node firewall nftables --no-dns   # the coordinator is an IP or in /etc/hosts
```

```http
GET  /api/control/firewall?format=nftables&dns=false   the same rules, from the node's control API
GET  /api/control/egress                               what the last check found
POST /api/control/egress/check                         check now
```

- **Rules from the node's own config.** Outbound TCP to each coordinator endpoint (resolved when
  the rules are printed), DNS unless `--no-dns`, loopback and replies kept, and everything else
  dropped. The undo line is at the top. A coordinator name that does not resolve is a comment
  saying so, not a missing rule.
- **Printed, never applied.** They change the whole machine's network, so applying them is the
  machine owner's decision.
- **The check.** A sealed node tries a bare TCP connect to each `Node:Egress:Probes` address (IP
  literals; nothing is sent) at start and every `Node:Egress:CheckMinutes`. Any that connects is an
  open door. The node logs it, `/api/control/egress` shows it, and the coordinator gets it.
- **The coordinator is told.** `/api/status` gains `nodes[].egress` (`probed`, `open`,
  `closed`, `checkedUtc`) and `/metrics` gains `inferhub_node_egress_open{node}` (0 means
  sealed). It logs a warning when a sealed node can reach outside. It does not refuse the node.
- A node that is not sealed probes nothing and reports nothing.

### A closed site, checked and planned (v3.89+)

Phases 3.82 to 3.88 each added one piece of a closed site: sealed nodes, a relay, supplied models,
node certificates, an audit trail, priority classes, firewall rules. The coordinator now checks them
together and plans each node, at `/site.html` or through the API.

```http
GET  /api/admin/site                                   the checklist, and every node's state
POST /api/admin/site/nodes  {"name": "gpu-03"}          a plan for one node, with a one-time token
```

- **The checklist** has eight required lines: an admin key; node certificates on and required;
  the relay on; no cloud provider; and every connected node sealed, holding a certificate, and with
  its own egress check closed. It has four recommended lines: supplied models only, the audit
  trail, priority classes, and keys required on loopback. `ready` means every required line holds.
  A failing line names the nodes that fail it and the key that fixes it. The checklist only reads;
  it changes nothing.
- **A plan per node** creates a one-time enrollment token labelled with the node's name and returns
  the same settings three ways: the Windows setup's silent command, a `docker run`, and environment
  lines for a Linux service. Then it says what to do next (the firewall rules, the checklist
  again). `coordinatorUrl` defaults to the address you reached the coordinator on. Needs
  `Identity:Enabled`.
- **The Windows setup takes the plan.** It has two new silent parameters, `/EnrollmentToken=` and
  `/Sealed=yes|no`, written only when given. The installed service also answers
  `InferHub.Node.Service.exe firewall`.

### Organisations and the grants between them (v3.90+)

When machines from more than one organisation join one coordinator, each organisation decides who
may use its nodes. Turn on organisations, give each client and node one, and write the grants.

```bash
Organisations__Enabled=true
Auth__Clients__0__Id=alice   Auth__Clients__0__Organisation=lab-a
Auth__Clients__1__Id=bob     Auth__Clients__1__Organisation=lab-b
# lab-b's nodes may serve lab-a's clients, for qwen models only
Organisations__Grants__0__Owner=lab-b
Organisations__Grants__0__To=lab-a
Organisations__Grants__0__Models__0=qwen2.5*
```

```http
POST /api/admin/identity/tokens      {"label": "gpu-7", "organisation": "lab-b"}
POST /api/admin/site/nodes           {"name": "gpu-7", "organisation": "lab-b"}
```

- **The rule.** A client reaches the nodes of its own organisation, and those of an organisation
  that granted it the model and the kind of work. `To: "*"` grants every organisation; empty
  `Models` or `Capabilities` mean all of them. Grants go one way and are not transitive.
- **Enforced where every route finds its nodes**, so it holds for chat, embeddings, tools, speech,
  images and video alike. A model that only another organisation's nodes hold is a `404` and
  missing from `/v1/models` and `/api/tags`, exactly as if it did not exist. Admin routes and
  `/api/status` see every node.
- **A node's organisation comes from its certificate.** Give the enrollment token an organisation,
  and the node belongs to it, whatever its own `Node:Organisation` says. Without a certificate a
  node's organisation is its own word, shown as `declared` on `/api/status`. The
  [site checklist](#a-closed-site-checked-and-planned-v389) then requires `Identity:Require`.
- **You can see it.** `/api/status` gains `organisations` (home, grants, refusals) and
  `nodes[].organisation` with `organisationSource`, `/metrics` gains `inferhub_organisation_*`,
  and the [audit trail](#an-audit-trail-v385) records each request's organisation.
- **Off by default.** With it off there are no organisations, and every client reaches every node.

### A private corpus on a networked node

`LocalApi:Retrieval:Private=true` lets a node in a network keep its own documents, with retrieval
through its local API. The hub never learns the corpus exists: no report, no replica, no ownership
row. Its `DataDirectory` must not overlap `Vector:ReplicaDirectory`. Without `Private`, local
retrieval on a networked node still refuses to start, as it always has.

## A node and its Ollama in one container (v3.7+)

Solo mode removed the coordinator. This removes the other half: the Ollama you had to install on
the host, reach through `host.docker.internal` or `172.17.0.1`, and keep alive yourself.

```bash
docker run -d --name inferhub --gpus all \
  -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
  -e LocalApi__ApiKeys__0="$INFERHUB_API_KEY" \
  -v inferhub:/data -p 5081:8080 \
  ghcr.io/dev-art-solutions/inferhub-node:ollama

docker exec inferhub ollama pull llama3.2
```

Then point any OpenAI client at `http://localhost:5081/v1`.

### Three modes, one image

**None of them refuses to start**, and the node says in its first log lines which one it is in.

| | How | What runs |
|---|---|---|
| **GPU inference** (+ RAG) | `--gpus all` | node + Ollama on CUDA |
| **CPU inference** (+ RAG) | leave `--gpus` off | node + Ollama on the CPU — right for embedding models and small ones |
| **Vector store only** | `-e Ollama__Supervisor__Enabled=false` | node + corpus, **no Ollama process at all** |

The third is worth explaining: `/api/vector/{collection}` takes **client-supplied vectors**, so a
node with no inference process is still a complete vector store. It reports zero models, which is
the honest answer — a chat request fails cleanly instead of hanging. Ingesting *documents* does
need an embedder, so in that mode either bring your own vectors or point `Backend:Type=openai` at
an embedding upstream elsewhere. And it is still the 4 GB image: if you only ever want this, the
plain `inferhub-node` image does solo retrieval identically at 340 MB.

### Did it get the card?

The node answers that in its first log lines, both ways:

```
info: CUDA: 1 device(s) visible to this process — NVIDIA GeForce RTX 3090 Ti.
info: CUDA: no devices visible to this process; inference will run on the CPU.
      In a container, pass '--gpus all' to use a card.
```

and on `/api/status` as a `gpu` block. For which device a *loaded model* actually ended up on,
`docker exec inferhub ollama ps` is the ground truth — that is Ollama's own accounting and it is
not something InferHub second-guesses.

`Ollama:RequireGpu=true` turns a missing card into a **startup failure** naming `--gpus all`. It
is off by default, including in this image, because CPU is a supported mode rather than a
misconfiguration. Turn it on for a node whose whole purpose is the card, so a `--gpus` flag
falling out of a unit file is not a silent fiftyfold slowdown.

### What is in it, and what is not

- **~4 GB** (the plain `inferhub-node` image is ~340 MB and does not change). **amd64 only**, and
  **NVIDIA only** — no ROCm, no Intel, no Apple, and arm64 would mean Jetson-specific bundles.
- **No model is baked in and none is pulled at boot.** `docker exec … ollama pull` is the
  interface. **Mount a volume at `/data`** or every `docker run` re-downloads them.
- **Ollama's own port is not published.** The container's surface is InferHub's API, which
  requires a key. `-e OLLAMA_HOST=0.0.0.0 -p 11434:11434` is yours to decide.
- **Every `OLLAMA_*` variable passes through** — `OLLAMA_KEEP_ALIVE`, `OLLAMA_NUM_PARALLEL`,
  `OLLAMA_FLASH_ATTENTION` and the rest are one `-e` away.
- **The node keeps its Ollama alive**, using the [supervisor](#keeping-the-local-ollama-alive-v34):
  it starts it at boot, probes it, and restarts it if it dies or wedges. That matters more in a
  container than on a host, because nothing else in there is watching.
- On **Windows with Docker Desktop** this works through WSL2 — note that `/dev/nvidia*` does not
  exist there, so InferHub detects the GPU by loading the driver rather than by looking for device
  nodes.

It is also a good **mesh** node: set `Coordinator__Url` instead of `Coordinator__Enabled=false`,
and the hub can pull models into it from the console, because the Ollama it manages is genuinely
its own.

```bash
docker compose -f deploy/docker/compose.ollama.yml up -d
```

## What a node is for (v3.8+)

Until v3.8 a node advertised **a list of model names**, and the coordinator routed on that alone.
That is a routing key with one dimension, and it quietly assumes every model on a node does the same
kind of work. It does not: a box holding only `nomic-embed-text` was a perfectly good candidate for
a chat request naming that model, and the error arrived from the backend, after a dispatch.

Since v3.8 a node also declares **capabilities** — what it can *do* — and the unit of routing is the
pair `(capability, model)`:

```bash
curl -s localhost:5080/api/status | jq '.capabilities, .nodes[] | {name, capabilities}'
# { "capability": "chat",  "nodes": 2, "models": ["llama3.2", "qwen2.5"] }
# { "capability": "embed", "nodes": 3, "models": ["llama3.2", "nomic-embed-text", "qwen2.5"] }

curl -s localhost:5080/v1/models | jq '.data[] | {id, capabilities}'
# { "id": "nomic-embed-text", "capabilities": ["embed"] }
```

**Nothing is guessed.** Ollama does not say what a model is for, and inferring it from the name
would be a lookup table that is wrong for somebody. A node declares `chat` + `embed` over everything
its backend reports, and the one thing it cannot work out for itself — that this box is *for*
embeddings — is one line of config:

```jsonc
// src/InferHub.Node/appsettings.json, or Node__Capabilities__Disabled__0=chat
"Node": { "Capabilities": { "Disabled": ["chat"] } }
```

That node then never receives a chat job. A client that asks for one anyway gets a **`503` with
`Retry-After`** naming the capability — not a `404`, because the model is there and this is a fact
about the fleet right now, the same category as every node being busy. A model that genuinely is not
on the fleet is still the `404` it has always been.

In **solo mode** the same key is enforced by the node itself, with the same status and the same
header, because one key must not mean two different things depending on how the node is deployed.
(Its own corpus is exempt: solo RAG still embeds with `embed` disabled, since the node's own
documents are not somebody sending it work.)

**A v3.7 node against a v3.8 coordinator is routed exactly as before** — no declaration means chat
and embed over everything, which is precisely the old behaviour, so a fleet can be upgraded one box
at a time.

This is the seam the next few releases need: a node that can run a speech model, or anything else
that is not a language model, has to be able to say so before anything can be routed to it.

## Tools on a node (v3.9+)

A **tool worker** is a child process a node starts, supervises, talks to over a line protocol, and
restarts when it dies. It is how a node does work its inference backend cannot — transcription,
speech, OCR, whatever you write — and it is off by default.

```jsonc
// the manifest, in Tools:ManifestDirectory
{
  "id": "whisper",
  "capabilities": [ { "kind": "transcribe", "models": ["whisper-small"] } ],
  "command": ["/opt/inferhub/venv/bin/python", "-u", "/opt/inferhub/tools/whisper_worker.py"],
  "env": { "HF_HOME": "/data/tools/hf" },
  "maxWorkers": 1
}
```

```jsonc
// and the two consents on the node
"Tools": { "Enabled": true, "Allowed": [ "whisper" ] }
```

The node then declares `transcribe` as a capability, the coordinator routes
`(transcribe, whisper-small)` to it, and it is reachable the same way on a hub and on a solo node:

```bash
curl localhost:5080/api/tools/transcribe -H "Authorization: Bearer $KEY" \
  -F model=whisper-small -F file=@meeting.m4a
```

**`python/README.md` is the worker author's document** — the protocol, the manifest reference, and
what the node does when a worker misbehaves. `python/inferhub_worker/` is a ~150-line reference
implementation you copy or vendor; it is deliberately not a package.

**`command` (and `workdir`) may be keyed by platform instead of a single argv array (v3.44+)**, for a
node running bare-metal or as the [Windows service](#running-a-node-as-a-windows-service) rather than
the `:tools` image, with a tool built for that box:

```jsonc
{
  "id": "my-tool",
  "capabilities": [ { "kind": "echo", "models": ["echo"] } ],
  "command": {
    "linux":   ["/opt/inferhub/venv/bin/python", "-u", "/opt/inferhub/tools/worker.py"],
    "windows": ["C:\\ProgramData\\InferHub\\Node\\tools\\venv\\Scripts\\python.exe", "-u",
                "C:\\ProgramData\\InferHub\\Node\\tools\\worker.py"]
  }
}
```

One id, both platforms — the branch is picked by the OS the node process is actually running on. A
manifest that names no branch for this node's platform is refused by name (logged, skipped, the node
stays up); `workdir` is optional, so a missing branch there resolves to "unset" rather than a
refusal. The shipped `whisper.json`/`piper.json` are unchanged and stay POSIX-only — they are the
`:tools` image's own manifests, and there is no Windows build of that image.

**Before 3.125, a worker run this way on Windows could hang on its first request** if that request
was the first thing to load a library like numpy (Piper and Whisper both do): it waited until the
node sent the next frame, which was the cancel 300 s later. Two fixes:

- From 3.125 the reference library moves the protocol pipe off the worker's standard input, so loading
  a library no longer waits for the read loop. Every worker that uses `python/inferhub_worker/` gets
  this, yours included. A worker with its own read loop should copy `_protocol_stdin`.
- Whisper on a machine with a GPU but no CUDA 12 runtime now falls back to the CPU when it loads the
  model. Before, it failed the first request and hung on the second. To use the card, put the CUDA
  runtime's `bin` folder on `PATH` in the manifest's `env`.

### Why a subprocess and not a library

Because the libraries are Python, and the alternative — Python.NET, CSnakes, an embedded interpreter
— is a **native binding**: it pins the node to a CPython ABI, and **one bad `import` takes the node
down**, because a segfault in a native extension loaded into this process is not an exception you
catch, it is a process that vanishes mid-stream taking every in-flight inference job with it. A child
process that segfaults is a log line and a restart. It also means a tool that is a Go binary, an
`ffmpeg` invocation or a vendor's CLI works here for free.

InferHub added **zero** dependencies for this. The node knows how to start a process, write a line,
read a line and kill it. It does not know what Python is.

### Opt in twice

`Tools:Enabled` consents to the feature. `Tools:Allowed` names the manifest ids that may actually
run — a manifest on disk that is not in the list is loaded, logged and never started. The two are
not redundant: since v3.11 a coordinator can turn a node's tools and capabilities off through a
[node profile](#configure-the-fleet-not-the-boxes-v311), and **`Tools:Allowed` is the ceiling it can
never raise.** A single switch would make "the operator enabled tools" and "the hub may run any tool
present on this box" the same consent.

### This is not a sandbox (unless you ask for one, v3.48+)

Said plainly, because the alternative is implying safety by listing mitigations.

By default a worker runs **as the node's user, with the node's filesystem and the node's network.**
The node drops its own environment before spawning — a worker gets `PATH`, `HOME`, `LANG`, `LC_ALL`,
`TMPDIR`, `USER`, `SHELL` and whatever the manifest's `env` names, and never
`Coordinator__EnrollmentSecret` or `LocalApi__ApiKeys__0` — and until v3.48 that was the honest
extent of the isolation. **A tool you did not write and did not read has your box.**

An optional `sandbox` field wraps the worker in [bubblewrap](https://github.com/containers/bubblewrap)
(`bwrap`, in the `:tools`/`:diffusion` images already — nothing to install):

```jsonc
{
  "id": "my-tool",
  "command": ["/opt/inferhub/venv/bin/python", "-u", "/opt/inferhub/tools/worker.py"],
  "sandbox": { "mode": "bubblewrap", "network": false }
}
```

The worker gets read-only access to its own venv/script tree and the base OS, read-**write** access
to exactly `Tools:ScratchDirectory` and nothing else, and **no network namespace at all** unless
`network: true` is set. **Absent `sandbox` is unchanged — every manifest that does not write this
field runs exactly as before**, which is every manifest InferHub ships (`whisper.json`, `piper.json`,
`rerank.json`, `diffusion.json` are deliberately left unsandboxed; auditing their real filesystem
needs — HF cache directories outside scratch, voice files — is future work).

**Linux-only, and there is no silent fallback**: a manifest naming `bubblewrap` on Windows/macOS is
refused at load, by name, the node stays up otherwise. Running the *container* itself needs two
extra capabilities `bwrap` requires to build its own namespaces:

```bash
docker run --cap-add SYS_ADMIN --cap-add NET_ADMIN ... ghcr.io/dev-art-solutions/inferhub-node:tools
```

**Not covered**: seccomp syscall filtering and UID-namespace remapping. A sandboxed worker still runs
as the node's own uid and can make any syscall the kernel allows — what changed is what it can *see
and reach*, not what it can *do*. Also not covered: a node that crashes uncleanly (not a normal
shutdown) can orphan a sandboxed worker process — `--die-with-parent` was tried and dropped after it
reliably SIGKILLed workers under .NET's threading model (see `src/InferHub.Node/Tools/CLAUDE.md`,
phase-83).

If you want *more* isolation than this gives you — or want it on Windows — run the tool in its own
container and point a manifest at it: a "process" that is `docker exec` is still a process, and the
protocol does not care.

### What happens when a tool misbehaves

| | |
|---|---|
| Never finishes starting | Killed at `startTimeoutSeconds`, counted against the restart budget |
| Overruns `requestTimeoutSeconds` | Killed; the **job** fails; the node keeps serving inference |
| Dies mid-request | Clean error; the next request starts a fresh worker |
| Fails to start 3× in 10 minutes | The pool gives up, logs once at Error, **withdraws its capabilities from the node's registration** so the coordinator stops routing that work here — and keeps probing every minute, so a fix is noticed without a restart |
| Every worker busy | Waits `Tools:QueueMaxWaitSeconds`, then **503 + `Retry-After`** — the same shape as every other saturation refusal here |

A tool failure is a failed **job**, never a failed node. Attachments are capped at 25 MB
(`Tools:MaxAttachmentBytes`, a 413 at the edge), written to a per-request scratch directory that is
deleted in a `finally` — after success and after failure — and never logged.

### Uploads larger than 25 MB (v3.21)

Set **`Tools:MaxStreamedBytes`** on the coordinator *and* on a node, and an upload past
`Tools:MaxAttachmentBytes` **streams through the hub** instead of being buffered in it: the node
pulls the bytes over the connection it already opened, 64 KB at a time, straight into the scratch
file the worker reads. The hub never holds the body, and raising the key moves Kestrel's own
30 MB request-body ceiling with it — so the 413 you get always names a key you can raise.

It is **off by default (0)**, and with it off a deployment behaves exactly as v3.20 did. Three
things are worth knowing before you turn it on:

- **A streamed job is not retried on another node.** The body has been read and a client's socket
  cannot be rewound, so a node lost mid-upload is a `502` naming `node_lost`, and the caller decides.
  This is a real step down in reliability on a path you opt into by size.
- **Send your form fields before the file part.** The request is routed before the bytes arrive, so
  a `model` that turns up after the file is a `400` that says so. `curl -F model=… -F file=@…` and
  the OpenAI SDKs already do this. A solo node has nothing to route and accepts any order.
- **It applies to `POST /api/tools/{capability}` and `/v1/audio/transcriptions`.** The image routes
  keep the 25 MB cap: an image job is answered *before* it runs, so its bytes would have to outlive
  the request that carried them — which is the image store this project has refused three times.

A fleet with no node that can take a streamed upload answers `503` naming that as the reason,
rather than quietly falling back to buffering and failing at 25 MB.

**v3.9 shipped the machinery and no tool.** The test suite drives a real child process that echoes.
**v3.10 puts Whisper and Piper on it** — see below.

## Speech in, speech out (v3.10+)

Two endpoints, on OpenAI's audio API exactly, against your own hardware:

```bash
# transcription
curl http://localhost:5080/v1/audio/transcriptions \
  -H "Authorization: Bearer $KEY" \
  -F file=@meeting.m4a -F model=whisper-small -F response_format=verbose_json

# speech
curl http://localhost:5080/v1/audio/speech \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"model":"en_US-amy-medium","input":"InferHub can talk now.","response_format":"wav"}' \
  --output out.wav
```

Every SDK in every language already speaks this, so pointing an existing app at your own GPU is a
base-URL change. The same two routes are served by a **solo node with no coordinator at all**, and
by one container:

```bash
docker run -d --gpus all \
  -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
  -e LocalApi__ApiKeys__0="$KEY" -v inferhub:/data -p 5081:8080 \
  ghcr.io/dev-art-solutions/inferhub-node:tools
```

`--gpus` left off is CPU Whisper — roughly real time for `small` on a modern core — and the worker's
first log line says which one it got.

### The six images

*Which one to pull, and the three mistakes worth avoiding, are in
[Which image do I pull?](#which-image-do-i-pull-v313). This is what is inside each.*

| Tag | Size | Arch | What is in it |
|---|---|---|---|
| `inferhub-coordinator` | ~120 MB | amd64 + arm64 | The hub |
| `inferhub-node` | ~340 MB | amd64 + arm64 | A node. No inference engine — point it at an Ollama or an OpenAI-compatible server |
| `inferhub-node:ollama` | ~4 GB | amd64 | The same node with Ollama inside it (v3.7+) |
| `inferhub-node:tools` | ~6 GB | amd64 | The same again, plus Python, `faster-whisper` and `piper` (v3.10+) |
| `inferhub-node:diffusion` | ~12 GB | amd64 | The **plain** node plus PyTorch, `diffusers`, `bitsandbytes` and seven recipes (v3.14+). Does not stack — no Ollama inside |
| `inferhub-node:tts-bg` | — | amd64 | The **plain** node plus PyTorch, `nemo_toolkit` and the `bg-tts-v5` worker (v3.49+). Does not stack; the checkpoint is not baked in |
| `inferhub-node:all` | ~11 GB | amd64 | `:tools` + `:diffusion` in one node, with `Node:OnDemand` on (v3.52+). The only image that turns it on |

The first three are **unchanged** by v3.10. The Python is ~1.5 GB and it is in a layer whether a
flag is on or off, so a flag would grow every existing coordinator+node stack for a feature it does
not use. An operator on the plain image can still run these workers by installing Python themselves
and pointing a manifest at it (`python/requirements-tools.txt` is what the image installs) — the
runtime does not care where the interpreter came from.

### Formats

| | |
|---|---|
| Transcription | `json` (default), `text`, `srt`, `vtt`, `verbose_json` |
| Speech | `wav`, `pcm` natively; `mp3`, `opus`, `flac` where the worker has `ffmpeg` (the `:tools` image does) |

`srt` and `vtt` are formatted at the edge from the segments Whisper produces anyway, so a worker
author never writes a subtitle timestamp. **A format that cannot be produced is a `400` naming the
ones that can** — never a silent substitution, because a caller who asked for mp3 and got a wav has
a corrupted file with a confident content type and finds out in a media player three days later.

### Speech that starts before it is finished (v3.37+)

A paragraph is a couple of minutes of audio, and until v3.37 the socket was silent for all of it.
Add OpenAI's `stream_format` and the samples arrive as they are made — one piece per sentence, split
so each one fits the wire:

```bash
# raw bytes on a chunked body: the shape every SDK already consumes
curl -N http://localhost:5080/v1/audio/speech \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"model":"en_US-amy-medium","input":"One. Two. Three.","response_format":"wav","stream_format":"audio"}' \
  --output out.wav

# or framed as events
  ... "stream_format":"sse"
#   event: speech.audio.delta   {"type":"speech.audio.delta","audio":"<base64>"}
#   event: speech.audio.done    {"type":"speech.audio.done","usage":{...}}
```

Six things are worth knowing:

- **Leaving `stream_format` out changes nothing.** The response is byte for byte what v3.36 returned.
- **`wav` and `pcm` stream; `mp3`, `opus` and `flac` do not**, and asking is a `400` naming the two
  that do. The others need an encoder running for the length of the request and a chunk boundary
  that is not a codec frame boundary — a naive split clicks every third of a second.
- **A streamed `wav` has `0xFFFFFFFF` in both length fields.** The length is not knowable when the
  header goes out. Measured on the published image: `ffprobe` reports the **correct** duration,
  because a saved file has a byte count and ffmpeg prefers it over the header. What the sentinel
  costs is narrower — a consumer that trusts that field alone computes ~4 GB.
- **The sample rate is on `X-InferHub-Audio-Sample-Rate`**, measured from the audio itself rather
  than declared. For `pcm` it is the only place it can be.
- **The `usage` in `speech.audio.done` is three zeros, and they are true** — Piper is a phoneme model
  and nothing is tokenized. What is billed is unchanged: input characters, also on
  `X-InferHub-Speech-Characters`. Putting a character count in a field named `tokens` would be a
  four-to-one error on somebody's invoice.
- **In a mesh, only nodes running v3.37+ take a streaming request.** Older ones keep serving every
  buffered one; a fleet with none new enough answers `503` naming the version rather than pretending
  it cannot synthesise at all.

A solo node serves the identical bytes. `speech.audio.error` — a terminal event carrying the ordinary
error envelope when a stream dies after the first byte — is **not** in OpenAI's schema; it is ours,
because closing silently leaves a client unable to tell an ending from a failure.

### Models and voices

**No weights are baked into the image.** Whisper fetches on first use into `/data/tools/hf`, on the
volume, so it happens once rather than once per `docker run`. That fetch is a reach onto the
internet, so it is behind a **third** opt-in: `Tools:AllowModelDownload` (default `false`, set
`true` in the `:tools` image, because choosing that image is the consent). With it off, a worker
that needs missing weights fails the **job** with the exact pre-fetch command in the message, and
the node keeps serving everything else.

**No voice is fetched until you name one**, because no default voice is right for everyone and a
confident answer in the wrong language is worse than a refusal. Since v3.55 you name it and the
worker does the rest:

```bash
docker run -d -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
  -e LocalApi__ApiKeys__0="$KEY" -e Tools__Speech__Voices__0=bg_BG-dimitar-medium \
  -v inferhub:/data -p 5081:8080 ghcr.io/dev-art-solutions/inferhub-node:tools
```

The id is looked up in the voice catalogue (`python/voices/`, `/opt/inferhub/voices` in the image).
That is one file per voice, pinning a commit of `rhasspy/piper-voices` plus a byte count and a
sha256 for each of the voice's two files. The worker downloads in the background, renames the pair
into `/data/tools/voices` **only once both match**, and offers the voice when it lands. There is no
restart and no `docker exec`. A mismatch is logged with both hashes and nothing is installed.
`Tools:AllowModelDownload` still has the last word: with it off, the log names the two URLs to fetch
by hand. `HF_ENDPOINT` in the manifest's `env` points the fetch at a mirror.

| Voice | Language | Size | Runs on |
|---|---|---|---|
| `bg_BG-dimitar-medium` | Bulgarian, one speaker, 22.05 kHz | 63 MB | a CPU — 5.2 s of speech in 1.5 s here |
| `en_US-amy-medium` | US English, one speaker, 22.05 kHz | 63 MB | a CPU |

`bg_BG-dimitar-medium` is the small Bulgarian voice. `bg-tts-v5` (v3.49, the `:tts-bg` image) is
still the better-sounding one with two speakers, and it wants a card. Any other Piper voice works
the old way: drop its `.onnx` + `.onnx.json` pair into `/data/tools/voices` and restart. The model
name is the file's stem.

```bash
curl http://localhost:5081/v1/audio/speech \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"model":"bg_BG-dimitar-medium","input":"Здравейте! Това е InferHub.","response_format":"wav"}' \
  --output bg.wav
```

### None of it is kept

Design rule 7 at its most literal: a transcription request is a recording of somebody's voice and
the answer is what they said.

- The hub buffers the upload for the dispatch and drops it. No temp file, no cache.
- The node writes it into a per-request scratch directory that is deleted in a `finally`, always.
- **Nothing containing audio bytes or transcript text is logged, at any level.** The line for a
  transcription carries the model, the duration and the outcome — not the filename you chose.
- The usage ledger gains a **duration**, never a transcript.

`AudioPrivacyTests` runs a transcription through a real mesh with a capturing logger and fails if a
known phrase from the fixture appears anywhere in the logs or the ledger.

### Usage and quotas

Audio has no token count, so metering it as tokens would mean inventing a number. A usage row now
carries `units` and a `unitKind` — `tokens`, `audio_seconds` or `characters` — and the token fields
are untouched, so every existing consumer and every existing row keeps working. Two new client
limits go with it:

```jsonc
"Auth": { "Clients": [ { "Id": "acme", "Key": "…",
  "Limits": { "AudioSecondsPerDay": 3600, "CharactersPerDay": 200000 } } ] }
```

They are separate budgets on purpose: a client whose only limit is `TokensPerDay` could otherwise
transcribe a library for free. Over one is the same `402` + `Retry-After` to UTC midnight as the
token budget.

### One transcription at a time

`maxWorkers` defaults to 1 — a second Whisper process on the same card is two copies of the weights
and an out-of-memory error at the worst possible moment. Because routing is per **capability**
(v3.8), a node busy transcribing is still a candidate for chat: "my chat got slow when someone
uploaded a podcast" is the failure that prevents.

**Not in v3.10, and said out loud:** streaming TTS (chunked audio needs a concatenable format and a
client-side contract), diarization, speaker labels, voice cloning, and `/v1/audio/translations`.
The last is one flag on the same worker and can land whenever somebody asks.

## Text to image (v3.14+)

**Stable Diffusion on your own card, through the API your app already calls.**

```bash
curl http://localhost:5080/v1/images/generations \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"model":"sdxl","prompt":"a lighthouse in a storm, oil painting","size":"1024x1024","n":1}' \
  | jq -r '.data[0].b64_json' | base64 -d > out.png
```

…the same on a solo node with no coordinator, and the same inside one container:

```bash
docker run -d --gpus all \
  -e LocalApi__Enabled=true -e Coordinator__Enabled=false \
  -e LocalApi__ApiKeys__0="$KEY" -v inferhub-images:/data -p 5083:8080 \
  ghcr.io/dev-art-solutions/inferhub-node:diffusion
```

It is OpenAI's Images API, so pointing an existing app at your own hardware is a base-URL change.
The capability seam took the whole modality with **no protocol change**: `image` is one more
capability kind, and the router already knew how to find `(capability, model)`.

### The catalogue (v3.16)

| Recipe | Params | Steps | VRAM | Unquantized | Licence | Out of the box? |
|---|---|---:|---:|---:|---|---|
| `sdxl` | 2.6B UNet | 30 | ~8 GB fp16 | — | CreativeML OpenRAIL++-M | yes |
| `sd15` | 0.9B | 30 | ~4 GB fp16 | — | CreativeML OpenRAIL-M | yes — CPU-viable |
| `lcm-dreamshaper` | 0.9B, an LCM of Dreamshaper 7 | **4** | ~3.5 GB fp16 | — | CreativeML OpenRAIL-M (inherited) | yes — **the fast one on a CPU**, and it [edits there too](#editing-on-a-cpu-v357) |
| `flux-schnell` | 12B | **4** | ~12 GB nf4 | **~33 GB** | Apache-2.0 | **needs an HF token** — gated repo |
| `qwen-image` | 20B + 8.3B encoder | 30 | ~19 GB nf4 | **~60 GB** | Apache-2.0 | yes |
| `sd35-medium` | 2.5B MMDiT | 40 | ~16 GB bf16 | — | Stability AI Community | **licence + HF token** |
| `sdxl-turbo` | 2.6B | **1** | ~8 GB fp16 | — | Stability AI Non-Commercial | **accept the licence** |
| `qwen-360` | 20B + a rank-128 LoRA | 25 | ~19.5 GB nf4 | **~60 GB** | Apache-2.0 base, **MIT** adapter | yes — see [360° panoramas](#360-panoramas-v317) |

Two of those numbers are the whole point. **`flux-schnell`, `qwen-image` and `qwen-360` do not fit a
24 GB card at bf16** — 33 GB and 60 GB — and nf4 quantization is what makes them one-card models.
Both figures are in the table because "Qwen-Image needs 19 GB" and "Qwen-Image needs 60 GB" are both
true sentences about different recipes, and a table that gives one is lying to somebody.

**Two repositories are *gated* on Hugging Face, and that is a different thing from the licence.**
`black-forest-labs/FLUX.1-schnell` and `stabilityai/stable-diffusion-3.5-medium` both require you to
accept terms on the model page and present a read token, regardless of what their licence says —
FLUX is Apache-2.0 and still gated. Accepting a licence in `Tools:Image:AcceptedLicenses` tells
*this node* it may run a model; a token is how *Hugging Face* decides whether to hand the weights
over. Set `Tools:Image:HuggingFaceToken`, and note it has to be **that key** rather than an
`HF_TOKEN` environment variable, because the node clears a worker's environment before spawning it.

Without it the fetch fails with a message that says exactly this, rather than a bare `401`:

```
[diffusion] could not fetch 'flux-schnell': GatedRepoError: this repository is GATED on Hugging Face.
            Accept the terms at https://huggingface.co/black-forest-labs/FLUX.1-schnell with the
            account you are using, then set Tools:Image:HuggingFaceToken to a read token.
```

**The `model` you send is a recipe id, not a Hugging Face repo id.** A repo id is a location: it has
a slash in it that every router and metrics label has an opinion about, and it changes when a model
is re-hosted. That is not hypothetical — `runwayml/stable-diffusion-v1-5` was withdrawn, and `sd15`
points at where those weights live now.

Recipes are `python/recipes/*.json` — a repo, a **pinned commit sha**, the variant, the pipeline
class, the aspect buckets, the VRAM figure, the licence and the quantization. Drop one in and restart
the tool. A recipe with no pinned revision is skipped and logged, because "which weights were in
3.16.0" has to have an answer.

### A picture on a CPU in seconds (v3.56)

`lcm-dreamshaper` is `SimianLuo/LCM_Dreamshaper_v7`, a Latent Consistency Model distilled from
Dreamshaper 7 (an SD 1.5 fine-tune). It has the same 0.9B UNet as `sd15` and needs **4 steps instead
of 30**. On a CPU-only node (`Tools:Image:RequireGpu=false`) it is offered with no other setting:

```json
{ "model": "lcm-dreamshaper", "prompt": "a lighthouse on a rocky coast at sunset, oil painting", "size": "512x512" }
```

Measured on a 64-core box, through the worker's own fetch and load code under the pinned
`torch 2.9.1+cpu`:

| Threads | 512×512, 4 steps |
|---:|---:|
| 4 (what `diffusion.json`'s `OMP_NUM_THREADS=4` gives) | 27 s |
| 16 | 9.2 s |
| 32 | 5.9 s |

768×768 took 36 s at 8 threads. The download is ~4.3 GB: the repo has no fp16 files, and its ONNX
copies and single-file checkpoint are never fetched. The licence is declared as **CreativeML
OpenRAIL-M**, inherited from Dreamshaper 7 and SD 1.5, even though the repo is tagged MIT. It is the
stricter of the two readings. Both are permissive here, so nothing is gated.

**It has no negative prompt, and it would not tell you.** An LCM distils guidance into the model,
and its pipeline accepts `negative_prompt` through `**kwargs` and ignores it. So a request to
`lcm-dreamshaper` that carries one is a **400** naming the recipe.

### Editing on a CPU (v3.57)

`lcm-dreamshaper` also takes [`/v1/images/edits` and `/variations`](#editing-a-picture-v318), so a
CPU-only node can change a picture as well as draw one:

```bash
curl http://localhost:5080/v1/images/edits -H "Authorization: Bearer $KEY" \
  -F model=lcm-dreamshaper -F image=@lighthouse.png \
  -F prompt="the same lighthouse in winter, snow" \
  -H 'X-InferHub-Image-Strength: 0.75'
```

A 512×512 edit took about 10 s at 16 threads, and the edit pipeline is derived from the loaded
one, so it needs no second load. 0.75 is the default. At 0.5 the picture keeps its composition and only
starts to follow the prompt, and at 1.0 you get a new picture. **A variation has no prompt to hold
the subject**: at 0.75 our test lighthouse kept its sunset and its coast and came back as a castle.
Send a lower strength if you want more of the same thing.

**Without a mask.** There is no inpainting pipeline for an LCM in `diffusers`, so an edit that sends
a `mask` is a **400** naming the recipe. It is refused before the model loads, not a minute later.
`sd15` inpaints on a CPU, at 30 steps.

**It is billed 4 steps at any strength.** An SD pipeline skips to `int(steps × strength)` and is
billed for that. An LCM uses strength to pick where in the schedule to start, then runs all 4 steps.
Billing it the SD way would have charged 2 at 0.5 and shown a progress bar reading 3 of 2. The
worker now counts the steps a pipeline actually runs. If that differs from what was billed, the node
logs `STEP COUNT MISMATCH` with the pipeline's name.

### A negative prompt that would be ignored is refused (v3.56)

A negative prompt only does anything through classifier-free guidance, and a pipeline that is not
running guidance drops it without a word. Until v3.56 that meant a `200` and a picture of exactly
what you asked it to leave out. Now it is a **400** that says why, before the model loads, in two
cases:

- **The model has none.** `lcm-dreamshaper` and `flux-schnell` (guidance-distilled; its pipeline
  only uses one under `true_cfg_scale`, which the recipe does not set). Recipes say so with
  `"negativePrompt": false`.
- **This request's guidance is 1 or less.** Every other pipeline in the catalogue skips the
  unconditional pass at `guidance <= 1` (read from the pinned `diffusers==0.36.0`), so `sdxl-turbo`
  at its default 0.0 ignored every negative prompt it was sent. Raise
  `X-InferHub-Image-Guidance` above 1, or drop the negative prompt.

The worker's retry for a pipeline that rejects an argument also stopped dropping `negative_prompt`
along with the progress callback. The callback may go; the negative prompt is refused instead.

### Quantization is a property of the model, not of the request

`"quantization": "none" | "int8" | "nf4"`, through `diffusers`' native `bitsandbytes` integration,
applied to the components the recipe names. For `qwen-image` that has to include the **text
encoder**: 8.3B left at bf16 is the difference between fitting on a 24 GB card and not.

It is a recipe field rather than a header because it changes what the model *is*. Two requests to
`qwen-image` that quantized differently would produce different images from the same seed, and a
per-request knob would make reproducibility a function of a header nobody logged. Want both? Ship two
recipes with two ids — which is honest, and is also how you will describe it to your users.

**One mechanism, deliberately.** GGUF, Nunchaku and TensorRT are each faster on some model on some
card, and each is a second thing to reason about when a picture comes out worse than expected.

### A licence you have not read is a model this node will not start

Two of the seven are not permissively licensed. They are **loaded, logged by name and not started**
until their licence id is in `Tools:Image:AcceptedLicenses`:

```
[diffusion] not offering 'sdxl-turbo': its licence is 'sai-nc-community', which is not permissive
            and is not in Tools:Image:AcceptedLicenses. Read it at https://huggingface.co/…/LICENSE.md
            and, if you accept it, add "sai-nc-community" to that list.
```

This is a **fourth** opt-in, and it is not redundant with the other three: `Tools:Enabled` consents
to the feature, `Tools:Allowed` consents to *these tools*, `Tools:AllowModelDownload` consents to
reaching the internet, and none of them says "and I accept the Stability AI Non-Commercial Research
Community License". It is a **list** rather than a boolean for the same reason `Tools:Allowed` is:
`sd35-medium` is free for most people who will run it and `sdxl-turbo` is not usable commercially at
all, so one flag would let somebody who read one licence enable both.

A recipe that says nothing about its licence is treated as **not** permissive — a recipe that forgot
to say is one nobody has read the licence of.

**None of this is legal advice.** It is a refusal to make that call on your behalf, silently.

### The VRAM arithmetic, written down

`Node:Vram:BudgetMiB` is a number **you** set; `Node:Vram:ReserveMiB` (2048) is what is held back for
the inference backend and the display. Unset means no gate and v3.15's behaviour exactly.

| Card | `BudgetMiB` | Headroom | Runs |
|---|---:|---:|---|
| 8 GB | `8192` | 6144 | `sd15` |
| 12 GB | `12288` | 10240 | `sd15`, `sdxl`, `sdxl-turbo` |
| 24 GB | `24576` | 22528 | all seven |
| 24 GB, with `:ollama` holding an 8B model beside it | `24576`, reserve `8192` | 16384 | all but `qwen-image` and `qwen-360` |

A recipe that cannot fit is **not declared**, so the fleet never routes at it and nobody spends a
request finding out. One that would fit but does not *right now* — something else is mid-job on the
card — waits on the tool queue and then gets the same `503` + `Retry-After` as every other limit
here. Never an out-of-memory error inside somebody's job, which is the failure this replaces.

**Declared, not detected**, and that is the decision this section turns on. A node cannot reliably
measure the card it is on: under WSL2 — the most common GPU-with-Docker setup there is — there are no
`/dev/nvidia*` device nodes, the host's `nvidia-smi` cannot see the VM's VRAM, and the only reliable
signal that a GPU exists at all is that `libcuda.so.1` loads. A node that guessed would guess wrong on
the exact platform this project is developed on. A budget that is usually right is worse than one that
is explicitly absent, because the first failure is an OOM at 2am rather than a startup message.

The worker reports what it measures and the node **logs a disagreement**; it never overrides you.

### A card that is also your desktop GPU (v3.50+)

Everything above assumes the card belongs to the node. On a desktop — one GPU, and you want it back
between jobs — turn on `Node:OnDemand`:

```json
"Node": {
  "OnDemand": { "Enabled": true, "ReleaseAfterSeconds": 30, "SwitchWaitSeconds": 300 }
}
```

The local Ollama and every tool (speech, transcription, image, video) then take the card **one at a
time**:

1. A request arrives for a service that does not hold the card. It **waits** until the holder's
   in-flight work finishes — nothing is ever evicted mid-job.
2. The holder is released: Ollama unloads the models **this node** loaded (`keep_alive: 0`) —
   never one another program on the same box loaded through the same Ollama — and a tool's worker
   processes are **stopped** — CUDA context and all, which the idle hint cannot give back.
3. The newcomer starts, loads its model and runs.
4. Once a service has been quiet for `ReleaseAfterSeconds` it is released even if nobody else asked,
   so the card is free for you. `0` releases the moment the last request ends.

Requests for the service already holding the card share it (two chats run side by side). Once
somebody is waiting for the card, new requests for the holder queue behind them, so a steady stream
of chat cannot starve a video job. A request that waits past `SwitchWaitSeconds` gets the usual
`503` + `Retry-After`. What the node declares to the coordinator does not change — a stopped tool is
started again by its next request.

**The price is cold starts.** Every switch pays a model load: seconds for Whisper or Piper, a minute or
more for FLUX or a large LLM. Alternating services request by request is slow by design; this mode is
for a box that does one kind of job at a time and should be idle in between.

**With several such boxes, the coordinator avoids the switch where it can (v3.51+).** Each on-demand
node reports who holds its card on every heartbeat, and again the moment it changes hands. When more
than one node can serve a request, the router prefers, in order: a node whose card already holds the
service the request needs, a node whose card is free, and only then one that would have to switch. It
is a preference and never a refusal: if the only node holding the model is busy with something else,
the request still goes there and waits, exactly as before. A node that does not run on demand counts
as always warm, so a fleet without on-demand nodes routes exactly as it did. `/api/status` shows each
node's `onDemand` state, the console shows `gpu <holder>` / `gpu free` / `gpu switching`, and
`inferhub_node_gpu_holder{node,holder}` is on `/metrics`. The coordinator never tells a node to take
or give back its card — that stays the node operator's decision. There is no new setting.

### Several services on one card, freed by need (v3.148+)

One at a time is the safe default and the wasteful one on a big card: Whisper (about 2 GB) unloads a
9 GB chat model, and the next message loads it again. Tell the node how big the card is and what each
service takes, and they stay side by side while they fit:

```json
"Node": {
  "OnDemand": {
    "Enabled": true,
    "BudgetMiB": 24000,
    "Backend": { "VramMiB": 9000, "Class": "interactive" },
    "Tools": {
      "whisper":   { "VramMiB": 2500,  "Class": "interactive" },
      "diffusion": { "VramMiB": 18500, "Class": "background" }
    }
  }
}
```

- **Nothing is measured.** The figures are yours (`Backend` is the local Ollama with the models this
  node loads; `Tools` is keyed by manifest id). A service with no figure takes the whole card, which is
  exactly what every service did before. `BudgetMiB` 0, the default, is v3.147 unchanged.
- **When a newcomer does not fit, idle services go**: the lowest `Class` first (`background`, then
  `normal`, then `interactive` — the service's own, not a request's), then the one used longest ago, and
  only as many as it takes. A picture that needs 6 GB beside a busy 8 GB clip and an idle 1 GB voice
  waits for the clip; the voice keeps its weights, because freeing it would not have been enough.
- **Nothing running is stopped**, and first come, first served still holds: once something waits for
  room, a smaller service that would fit queues behind it, or a stream of small jobs would starve it.
- A figure nothing would read fails startup: a figure with `BudgetMiB` 0, a figure larger than the
  card, `BudgetMiB` with on-demand off, a class word other than those three.
- `/api/status` shows every service on the card (`onDemand.holders`) and the figures (`budgetMiB`,
  `heldMiB`); `/metrics` has one `inferhub_node_gpu_holder` per service, plus
  `inferhub_node_gpu_budget_mib` and `inferhub_node_gpu_held_mib`. The coordinator prefers a node that
  already holds what a request needs, as before; it does not yet prefer a node with room over one that
  would have to free something.

**On a single card, the `:all` image is the easy way in (v3.52+).** It holds everything
`:tools` and `:diffusion` hold (Ollama, Whisper, Piper, the reranker and every diffusion recipe) in
one node, and it ships with `Node:OnDemand:Enabled=true`. It is the only image that turns this on.
Do not run `:tools` and `:diffusion` side by side on one card: that is two nodes, and neither can
see what the other has loaded.

```
docker compose -f deploy/docker/compose.all.yml up -d
```

### Switching models swaps weights; it does not restart anything

Loading FLUX is 40–90 seconds. A pool that restarted the process per recipe would pay the interpreter
and the import of torch on top of that, on every alternation. So the worker frees the old pipeline,
empties the cache, loads the new one, and reports the swap in the result's `timing` block — so a slow
request has a visible reason rather than being the one somebody remembers as "it was slow that time".

`Tools:Image:ResidentRecipes` (default **1**) allows more than one resident where the budget permits:
a 48 GB card genuinely can hold SDXL and FLUX together and should not thrash. The default is 1
because the expensive default is the one nobody realises they chose.

After `idleTimeoutSeconds` the node sends the worker an **idle hint** and the worker frees its VRAM
and stays alive. What to free is the worker's business — the node knows nothing about torch, and a
node-side unload would be the node reaching into a tool's internals.

### Weights arrive by an explicit pull, or in the background

FLUX is ~24 GB on the wire and Qwen-Image is larger. Since v3.16 you pull them **deliberately**, on
the model-command channel the fleet has had since v2.8:

```
POST   /api/admin/nodes/{nodeId}/tools/diffusion/models/flux-schnell/pull
DELETE /api/admin/nodes/{nodeId}/tools/diffusion/models/flux-schnell
```

Progress relays on the existing `/api/admin/stream` as `model-progress` events, so the console gets a
progress bar for free — along with the coalescing (a second pull of the same model rides the first)
and the property that a hub restart forgets in-flight commands like everything else.

The progress carries **no percentage**, deliberately: Hugging Face gives no download callback, and a
denominator we would have to guess is a number a dashboard would happily plot. What it reports is a
fact — how many mebibytes have landed.

A generation request for a recipe whose weights are absent is a **failed job** naming both that
command and the `huggingface-cli` one. Never a forty-minute wait.

On a fresh volume the node also fetches in the background and starts with `capabilities: []`, filling
in as each model lands:

```
[diffusion] offering recipes: none yet (fetching: sd15, sdxl)
[diffusion] fetching weights for 'sd15' from stable-diffusion-v1-5/…@451f4fe16113 (variant=fp16)
[diffusion] 'sd15' is ready; offering recipes: sd15
[diffusion] 'sdxl' is ready; offering recipes: sd15, sdxl
```

**No request ever waits on a download.** A recipe is declared only once its weights are proven
loadable, so the fleet never routes at a model that is not there — and the node tells its
coordinator the moment one becomes available, without a restart.

That is v3.14.1, and v3.14.0 got it wrong: it fetched inside the request that first named the model,
so the first `sdxl` call on a fresh volume spent the whole 900-second request budget downloading and
returned a `502`. If you want the weights before the container ever runs:

```bash
huggingface-cli download stabilityai/stable-diffusion-xl-base-1.0 \
  --revision 462165984030d82259a11f4367a4eed129e94a7b \
  --include "*.fp16.safetensors" "*.json" "*.txt" "*/*"
```

With `Tools:AllowModelDownload=false` that command is exactly what the log tells you to run.

### Sizes are a list, not a range

SDXL was trained on fixed aspect buckets. A size outside them **does not fail** — it produces
duplicated limbs and doubled horizons, which reads as "this model is bad" rather than "you asked for
1000×1000". So a size the recipe does not have is a `400` naming the ones it does:

| Recipe | Sizes |
|---|---|
| `sdxl` | `1024x1024`, `1152x896`, `896x1152`, `1216x832`, `832x1216`, `1344x768`, `768x1344` |
| `sd15` | `512x512`, `512x768`, `768x512`, `640x640` |
| `flux-schnell` | `1024x1024`, `1152x896`, `896x1152`, `1216x832`, `832x1216`, `1344x768`, `768x1344` |
| `qwen-image` | `1328x1328`, `1664x928`, `928x1664` |
| `sd35-medium` | `1024x1024`, `1152x896`, `896x1152`, `1216x832`, `832x1216` |
| `sdxl-turbo` | `512x512` |
| `qwen-360` | `2048x1024`, `1536x768`, `1024x512` — **all 2:1**, and that is not a coincidence |

Qwen-Image publishes a 4:3 bucket at 1472×1140, and 1140 is not a multiple of 8 — the edge refuses it
before the request reaches a node. Rather than ship a size that 400s or quietly round it to a
neighbour, `qwen-image` offers the three buckets that are expressible.

### Steps, guidance and seed

InferHub extensions, as headers — additive by construction, so they cannot collide with whatever
OpenAI adds next. **An unknown value is a `400`, never a silent fallback.**

| Header | Range |
|---|---|
| `X-InferHub-Image-Steps` | 1–150, capped further by the recipe's `maxSteps` |
| `X-InferHub-Image-Guidance` | 0–50 |
| `X-InferHub-Image-Seed` | any non-negative integer — also accepted as `"seed"` in the body |

`negative_prompt` is a **body** field, deliberately: it is your own words, and a header is the one
part of a request every proxy in the path writes into a log.

Every returned image carries the `seed` that produced it, so the one of four you liked is
reproducible without re-rolling the other three.

### 360° panoramas (v3.17)

`qwen-360` is [`ProGamerGov/qwen-360-diffusion`](https://huggingface.co/ProGamerGov/qwen-360-diffusion)
— a **rank-128 LoRA**, MIT licensed, over Qwen-Image's 20B MMDiT — and it produces **equirectangular**
panoramas whose left edge continues into their right edge.

> **Raise the step count. Measured in v3.28**: at the recipe's default of **25** steps a 2048×1024
> panorama comes out visibly under-denoised — a fine mottled speckle over stone, sky and ground
> alike. At **50** (`X-InferHub-Image-Steps: 50`, the recipe's `maxSteps`) with the same seed it is
> gone: 181 s instead of 107 s, and twice the megapixel-steps on the meter. **`seam_delta` moves by
> 0.0016 between those two images**, so nothing in the pipeline will tell you — this is a judgement
> the metric cannot make for you. Note that `steps`, `guidance` and `seed` travel as
> `X-InferHub-Image-*` **headers**; only `seed` is also read from the body.

```bash
curl http://localhost:5080/api/images/jobs \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"model":"qwen-360","prompt":"a Bulgarian mountain monastery courtyard at golden hour, photograph","size":"2048x1024"}'
```

The response, once it succeeds, carries the projection on every image:

```json
{
  "created": 1785000000,
  "data": [{ "b64_json": "iVBORw0…", "size": "2048x1024", "seed": 42,
             "projection": "equirectangular", "seam_delta": 0.014, "revised_prompt": null }],
  "prompt_augmented": true,
  "trigger": "360 degree panorama with equirectangular projection"
}
```

**A 2:1 aspect is not a suggestion.** 360° of longitude over 180° of latitude is exactly two to one,
and a render at any other ratio does not fail — it produces a panorama that looks perfectly fine flat
and wraps wrongly in a viewer, which somebody discovers three days later wearing a headset. So a
non-2:1 size for this recipe is a `400` that says *why*, not only which sizes exist.

**The trigger phrase is appended, not demanded and not silently inserted.** The model wants
"equirectangular" or "360 panorama" in the prompt. Refusing a prompt without it would make the first
request everybody sends a `400`; rewriting one silently would be the one thing nothing in InferHub
does. So it is appended when absent and the response says so — `prompt_augmented`, plus the phrase.
Turn it off with `"autoTrigger": false` in the recipe; the flag is reported either way. The trigger is
a **recipe constant**, so unlike your prompt it may appear in a log — which matters, because "why does
this not look like a panorama" is almost always "the trigger did not apply".

**The seam is measured on every panorama, and repaired only if you ask.** `seam_delta` is the mean
absolute difference between the first and last columns — the pair that becomes adjacent once the
image is wrapped — normalised to 0–1. Over `Tools:Image:SeamWarnThreshold` (default `0.08`) the
result carries a `"warnings": ["seam"]` entry. It is a warning and never a failure: a slightly
visible seam is your own problem and your own aesthetic judgement.

Since **v3.23** you can close it, through two gates. The operator sets `Tools:Image:SeamRepair` on
the node — `off` by default, then `blend`, `diffuse` or `any` — and the request picks within that:

```bash
curl http://localhost:5080/v1/images/generations \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -H 'X-InferHub-Image-Seam-Repair: blend' \
  -d '{"model":"qwen-360","prompt":"a lighthouse at dusk","size":"2048x1024"}'

# → 200  "seam_delta": 0.011, "seam_delta_before": 0.134, "seam_repair": "blend"
```

**Nothing repairs by default, and no threshold ever triggers one.** The threshold decides whether to
*warn*; a number that decides to spend your GPU is the tool overriding you with a helpful expression
on. Send no header and the response is what v3.22 sent, byte for byte.

- **`blend`** is a wrapped feather across the join: numpy on the array the VAE already produced —
  milliseconds, no VRAM, **no steps and nothing on your bill**. It closes a *tonal* discontinuity and
  not a *structural* one: a seam through a doorway comes back with no visible step in brightness and
  the doorway still not lining up. That is what the other one is for.
- **`diffuse`** rolls the join into the middle of the picture and inpaints a band of it — upstream's
  `fix_seam`, over the same resident weights. It costs `int(steps × 0.4)` more steps, metered in
  `megapixel_steps` and included in `total_steps` from the first progress frame, so the bar never
  restarts.

`diffuse` does **not** imply `blend`: these name mechanisms rather than tiers, so an operator who
thinks a feathered band is worse than an honest seam can permit only the real repair. `any` is how
you say both. **A repair that does not lower the number is discarded and says so** — you get the
original image, the mechanism, and two equal numbers, because a pass that quietly made your panorama
worse is the one outcome nobody would ever go looking for. `seam_delta` is always the image you were
handed; `seam_delta_before` is what it measured first. On the content route the same three facts
arrive as `X-InferHub-Image-Seam-Repair`, `-Seam-Delta` and `-Seam-Delta-Before`.

**Since v3.53 a panorama can come back as a cubemap**, which is what a game engine, three.js'
`CubeTextureLoader` or a KTX/DDS cube texture wants instead of a 2:1 sphere:

```bash
curl http://localhost:5080/v1/images/generations   -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json'   -H 'X-InferHub-Image-Reproject: cubemap'   -d '{"model":"qwen-360","prompt":"a lighthouse at dusk","size":"2048x1024"}'

# → 200  "projection": "cubemap", "size": "2048x1024" — and the PNG is 3072x512
```

- **One PNG, six square faces in a row, left to right `+X −X +Y −Y +Z −Z`** — the OpenGL cube-map
  order, which three.js, Babylon, KTX and DDS share — each `width / 4` on a side, oriented as the
  OpenGL cube-map table defines it. The panorama's centre column faces +X (three.js' own
  equirectangular origin), so its join lands on the vertical centre line of −X.
- **`size` stays the render's.** The steps ran on the 2048×1024 render and that is what you are
  billed for. `"projection": "cubemap"` is what tells you the bytes are a `6·(w/4) × (w/4)` strip.
- **The seam comes first.** `seam_delta` and a repair describe the panorama the faces were cut from,
  so `X-InferHub-Image-Seam-Repair: blend` plus `cubemap` closes the join and then cuts the cube.
- It is about a second of CPU at the largest size, no VRAM and no steps, so there is no operator
  key: nothing is spent that needs a ceiling. A flat recipe is refused, since a flat picture is not
  a sphere, and an unknown value is a `400` naming `cubemap`. If the cut itself fails, you get the
  panorama back declared `equirectangular` with a `reproject` warning, so a two-minute render is
  never thrown away and the response still says what the bytes are.

**Where the projection turns up:** in the response body per image, on the job document
(`GET /api/images/jobs/{id}`), and as `X-InferHub-Image-Projection` on the content route — which is
the one request that has no JSON to read it from. A flat recipe reports `"flat"` rather than omitting
the field, because an absent projection is indistinguishable from a node too old to have one.

**A viewer ships with it**, at `/console.html` → *360° viewer*: paste a job id, and it picks its
renderer from the declared projection rather than from the aspect ratio — which is what everything
else does, and is wrong for every 2:1 landscape photo. It is
[`wwwroot/pano.js`](src/InferHub.Coordinator/wwwroot/pano.js), ~330 lines of hand-written WebGL, no
npm, no CDN script, no three.js.

**`qwen-image` and `qwen-360` are two model ids over one base.** Not one model with a scale
parameter: the router keys on `(capability, model)` and a client asking for `qwen-image` must never
receive a panorama. The worker keeps the base resident and swaps only the LoRA when you alternate
between them, which is seconds rather than the 40–90 s a 20B reload costs — an optimisation, invisible
to the contract, and reported in the result's timing block.

### You need a card, and this says so rather than being quietly slow

`Tools:Image:RequireGpu` defaults to **true**: with no reachable CUDA device the worker refuses to
start and names the key to unset. A tool that loads happily on a CPU and then serves four-minute
requests is a node the fleet keeps routing to, and every caller pays for the discovery.

Unset it and only recipes marked `cpuViable` are offered — `sd15` at 512×512, and not `sdxl`.
`Tools:Image:AllowSlowCpu=true` offers the rest anyway: your hardware, your call. There is no
"CPU ✅" anywhere in this README for the feature as a whole, because that tick would be true of one
recipe and a lie about the other.

The worker's first log line names the device it picked. Four gigabytes of CUDA and a silent CPU
fallback is an afternoon of blaming the model.

### No URL, no gallery, no prompt in a log

- `response_format=url` is a **`400`** naming `b64_json`. Serving a URL means the hub keeps the
  bytes, and keeping the bytes means an image store, a retention window and a question about whose
  pictures those are that we have not agreed to answer.
- **A prompt is content.** Nothing logs one, at any level, on either host. The line for a generation
  carries the model, the image count, the megapixel-steps and the outcome.
- The node writes images into a per-request scratch directory that is deleted in a `finally`,
  always — after success and after failure.
- **There is no bundled safety classifier**, and that is a decision: `diffusers`' checker returns a
  *black image*, which is indistinguishable from a broken VAE, a bad seed or an OOM, so the operator
  gets a bug report instead of a policy signal. This box generates what you ask it to generate; the
  policy is yours.

`ImagePrivacyTests` runs a generation through a real mesh with a capturing logger and fails if the
prompt appears anywhere in the logs or the ledger.

### Batches are bounded by bytes, not by count

`n` is capped by `Images:MaxBatch` (4) *and* by an upper-bound byte estimate checked **before a step
runs**, with the refusal naming the largest `n` that fits at that size. The budget is clamped by
`Tools:MaxAttachmentBytes`, because that cap is what sizes the mesh's SignalR message limit — and
exceeding a SignalR limit tears the node's connection down rather than failing the message. Raising
one without the other gets you no change, deliberately.

A batch runs on **one** node: fanning it across the fleet would mean four different seeds' worth of
scheduling for a request you think is atomic, and a partial failure would have no honest status.

### Usage and quotas

Metered in **megapixel-steps** — `width × height × steps / 1e6`, from what the worker actually
produced. Not "images": a 512² render at 4 steps and a 2048×1024 one at 30 steps are both one image,
and the second is 47× the work.

```jsonc
"Auth": { "Clients": [ { "Id": "acme", "Key": "…",
  "Limits": { "MegapixelStepsPerDay": 5000 } } ] }
```

Over it is a `402` with `Retry-After` pointing at UTC midnight, the same shape as every other budget.

## Editing a picture (v3.18+)

**Inpainting, image-to-image and variations — on OpenAI's edits API, multipart and all.**

```bash
curl http://localhost:5080/v1/images/edits -H "Authorization: Bearer $KEY" \
  -F model=sdxl -F image=@room.png -F mask=@mask.png \
  -F prompt="a tall window with morning light" \
  -H 'X-InferHub-Image-Strength: 0.75' \
  | jq -r '.data[0].b64_json' | base64 -d > edited.png
```

Three shapes, and the difference between them is what you send:

| Route | Sends | Is |
|---|---|---|
| `POST /v1/images/edits` with a `mask` | image + mask + prompt | **inpainting** — change the masked region only |
| `POST /v1/images/edits` with no mask | image + prompt | **img2img** — change the whole picture, `strength` far |
| `POST /v1/images/variations` | image | **more of this picture**, no prompt at all |

### The mask convention everybody gets backwards

**OpenAI's edits API treats a fully *transparent* pixel as the area to edit. `diffusers` takes a mask
where *white* is the area to inpaint. These are opposite.**

```
   your mask (OpenAI)              what the pipeline wants
   ┌──────────────────┐            ┌──────────────────┐
   │▓▓▓▓▓▓░░░░░▓▓▓▓▓▓▓│            │      █████       │
   │▓▓▓▓▓▓░░░░░▓▓▓▓▓▓▓│   ──────▶  │      █████       │
   │▓▓▓▓▓▓░░░░░▓▓▓▓▓▓▓│            │      █████       │
   └──────────────────┘            └──────────────────┘
    ▓ opaque = keep                  █ white = inpaint
    ░ transparent = EDIT THIS        (blank = keep)
```

Get it backwards and nothing errors — it edits everything *except* what you selected, which reads as
a broken model rather than a backwards mask. So the conversion is explicit, it happens in the worker
(the only thing in the path that may open a PNG), and there are two refusals rather than a guess:

- **A mask with no alpha channel is a `400`.** Under OpenAI's convention a fully opaque image selects
  nothing, which nobody has ever intended; reading it as "edit everything" would be a silent
  substitution of the most destructive possible interpretation.
- **A mask whose size differs from the image is a `400` naming both.** A mask names *which pixels*,
  so it is never rescaled — the edit would land next to what you selected.

Already have a white-is-edit mask? Say so:

```
X-InferHub-Mask-Convention: luminance      # openai (default) | luminance
```

An unknown value is a `400` that names both **and says which is which**, because two words whose
difference is invisible until you look at the picture are not a helpful list.

### Strength is a header, and it is the whole knob

OpenAI's edits API has no `strength`, and image-to-image without one is meaningless.

```
X-InferHub-Image-Strength: 0.75      # 0 keeps your picture, 1 ignores it
```

Absent, the recipe's `defaults.strength` applies (0.75 for every editable recipe). Out of range is a
`400`. It is a header rather than a body field for the same reason `steps` and `guidance` are:
additive by construction, so it cannot collide with whatever OpenAI adds next.

**What gets metered is the steps that actually ran.** `diffusers` enters the schedule at
`int(steps × strength)`, so 30 steps at 0.6 denoises for 18 — and 18 is what the ledger gets. Billing
the asked-for 30 would charge for work nobody did. **`lcm-dreamshaper` is the exception, and it runs
more, not less:** its scheduler uses strength to pick where to start and still runs all 4 steps, so 4
is what it reports at any strength ([v3.57](#editing-on-a-cpu-v357)).

### Not every model can edit

Editing is its own capability, `image-edit`, declared per recipe from its `operations` field:

| Recipe | `operations` |
|---|---|
| `sdxl`, `sd15` | `generate`, `edit`, `variation` |
| `lcm-dreamshaper` | `generate`, `edit` **without a mask**, `variation` (v3.57) |
| everything else | `generate` |

FLUX.1-schnell has no official inpainting pipeline; SDXL does. So an edit against a generate-only
recipe is a `503` that **names the ones that can**:

```json
{ "error": { "code": "capability_unavailable", "message":
  "no node currently provides 'image-edit' for model 'flux-schnell'. Models on this fleet that do: sd15, sdxl" } }
```

That is a fleet-state answer rather than an authorization one, which is the distinction v3.8 wrote
down. A second capability kind rather than a per-model operation list, because the router filters on
`(capability, model)` and nothing else — and teaching it to read a nested operation set would mean
teaching the affinity, the queue and the saturation logic the same thing.

### Editing is a job like any other

Same queue, same per-step progress, same cooperative cancel, same five-minute in-memory retention.
The async route takes multipart too, and names its operation:

```bash
curl http://localhost:5080/api/images/jobs -H "Authorization: Bearer $KEY" \
  -F operation=edit -F model=sdxl -F image=@room.png -F mask=@mask.png \
  -F prompt="a tall window with morning light"
```

JSON generates; multipart edits. A multipart submission that names no `operation` is a `400` naming
both — this is InferHub's own contract, where ceremony is cheaper than a silent substitution.

### What comes in is content too

`Images:MaxRequestBytes` (25 MB) caps the picture and the mask **together**, refused with a `413` at
the edge before anything is buffered onward; each part is additionally capped by
`Tools:MaxAttachmentBytes`. Nothing is retained: the bytes are held for the dispatch, written into a
per-request scratch directory the node deletes in a `finally`, and dropped. **The filename you chose
never leaves the edge** — the parts travel as `image` and `mask`, because what you called a file on
your disk is metadata about your day.

**Not in v3.18, and said out loud:** ControlNet, IP-Adapter and reference-image conditioning (each is
a per-base-model zoo of auxiliary weights with its own preprocessors, and every preprocessor is image
processing); an outpainting helper (it is inpainting with a canvas you prepare, and preparing it on
the hub would mean decoding a pixel); multi-image edit chains; and FLUX inpainting, which has no
official pipeline to wrap.

## A job that takes two minutes (v3.15+)

An SDXL render at 50 steps is not a request, it is a job. Before v3.15 you sent one and held a
connection open, and the only two things you could learn were "it worked" and "something timed out"
— usually from a proxy in the path, with a status nobody could act on.

```bash
# submit
ID=$(curl -sS http://localhost:5080/api/images/jobs -H "Authorization: Bearer $KEY" \
  -H 'Content-Type: application/json' \
  -d '{"model":"sdxl","prompt":"a lighthouse in a storm","size":"1024x1024"}' | jq -r .id)

# watch  (SSE: queued → running(step 7/28) → succeeded)
curl -N http://localhost:5080/api/images/jobs/$ID/events -H "Authorization: Bearer $KEY"

# collect (read-once, in memory, expiring)
curl -sS http://localhost:5080/api/images/jobs/$ID/content/0 -H "Authorization: Bearer $KEY" -o out.png

# a job with n > 1: every picture in one read, as JSON (data[].b64_json). The first read drops them all (v3.127.1+)
curl -sS http://localhost:5080/api/images/jobs/$ID/content -H "Authorization: Bearer $KEY"

# or change your mind
curl -X DELETE http://localhost:5080/api/images/jobs/$ID -H "Authorization: Bearer $KEY"
```

A submitted job answers `202` with a **place in line**, not a wait-then-503: you already accepted
asynchrony, so making you retry would be strictly worse than telling you where you are. The states
are `queued → running → succeeded | failed | cancelled | expired`, with `cancelling` in between, and
the transition table is data both hosts and the tests read from the same place.

### There is no `background: true` flag, and that is on purpose

OpenAI has no asynchronous Images API to adopt, and where there is no dialect to adopt this project
does not invent an OpenAI-shaped one — work with no existing shape travels as its own honest contract
under `/api`. A `background: true` field on `/v1/images/generations` returning a non-OpenAI body
would make one route answer two incompatible shapes depending on a flag, which every typed SDK gets
wrong, and would turn "is this endpoint OpenAI-compatible?" into a question with a footnote.

`/v1/images/generations` is **unchanged**. Internally it became "submit a job and wait for it", so a
synchronous call and an asynchronous one queue in the same line and are metered by the same code —
the alternative, two paths to a GPU with two ideas of fairness, is how a fleet grows a fast lane
nobody documented. Past `Images:SyncMaxWaitSeconds` (120) it answers `503` naming the job id and the
async route; the job **keeps running**, because throwing away a minute of GPU because an HTTP client
got bored is your decision, not the hub's.

### Cancel does not kill the worker

A `DELETE` sends a `cancel` frame down to the worker, which honours it from its per-step callback and
answers with an error coded `cancelled`. Then it is **still alive, still holding its weights**.

Killing it would be simpler and is wrong. A diffusion worker's weights took tens of seconds to load —
and twelve to twenty gigabytes taking a minute or more once the catalogue grows — so killing it to
abandon one job punishes the *next* caller for your change of mind, and the punishment gets worse
with every model added. A worker that has not answered within `Tools:CancelGraceSeconds` (20) is by
definition not cooperating, and *that* one is terminated and restarted.

**Cancellation is best-effort and this says so.** A job cancelled at step 27 of 28 may still succeed,
and if it does you get your image. Discarding a finished result to honour a state name would be worse
than telling you what actually happened.

### Results live for five minutes, in memory by default

- `Images:Jobs:RetentionSeconds` (300) — a finished job's record and bytes are dropped this long
  after completion, read or not.
- `Images:Jobs:MaxRetainedBytes` (512 MB) — a global ceiling, LRU-evicting **completed** results and
  never an in-flight one, enforced **on insert** rather than on a timer. An evicted job reads as
  `expired` with a reason, so arriving late is a `410` that says what happened rather than a `404`
  that looks like a bug.
- **Read-once by default** — a delivered image is dropped immediately. `Images:Jobs:KeepAfterRead`
  exists for a console's benefit and is the setting that makes the hub briefly an image cache.
- **Nothing touches disk by default.** No temp file, no spill under memory pressure, no cache
  directory. Under pressure the answer is eviction and a `503` on submit, not a file. A restart
  forgets in-flight and completed jobs, exactly like every other counter on the hub.

### A job can survive a restart, if you say so (v3.24)

`Images:Jobs:Persistence=file` writes a finished job's record and its bytes under
`Images:Jobs:DataDirectory`, so a deploy no longer turns a job id from thirty seconds ago into a
`404`. It is **off by default**, and turning it on is answering a data-retention question rather than
flipping a performance switch — which is why it was argued as the *fourth* exception to this
project's "no persisted state" rule rather than added quietly. What that argument bought you:

- **Durability does not extend retention.** The window is applied *on load*: a hub that was down for
  an hour comes back and deletes everything past `RetentionSeconds` before it serves the first
  request. Restarting is never a way to keep a picture longer than you allowed.
- **Read-once means read-once from the disk too.** Delivery, eviction and expiry each unlink the file
  in the same operation that drops the bytes, so the API's answer and the directory's contents cannot
  disagree.
- **An interrupted job is never resumed.** It comes back `failed` with reason `hub_restarted` and a
  sentence saying so, because **nothing durable holds your prompt** — there is no field for one, and
  a re-dispatch would have needed it. Submitting again is your call, exactly as it is when a node
  disappears mid-job.
- **There is no `postgres` here, deliberately.** Image bytes are not row data, and half a gigabyte of
  PNGs in a `bytea` column is WAL amplification per render plus a database dump that now contains
  pictures.
- **Under `Cluster:Enabled` this is per instance.** A promoted standby does not hold the old
  primary's pictures. The hubs share a Postgres, not a directory.

The container images set `Images__Jobs__DataDirectory=/data/images`, so mounting a volume at `/data`
is what makes it survive a `docker run` as well as a restart.

### The queue is in order, and one blocked job does not stop it

A GPU running diffusion is a resource there is exactly one of, so the hub gives each capable node one picture or clip at a time
and takes the queue in order of arrival. Shortest-job-first would let a stream of four-step requests starve a fifty-step one
indefinitely, and the starvation would be invisible.

**Since v3.147** a job that no free node can take is stepped over instead of holding up everything behind it: a clip waiting for
the one machine with its model no longer stops pictures another machine could be making. It loses nothing by it, because whatever
starts behind it runs on a machine it could not have used. When a machine frees up, the queue is read from the front again.

**With [`Priority:Enabled`](#priority-classes-v386) the queue goes by class.** Essential first, then normal, then background, in
order of arrival inside a class:

```http
POST /v1/videos
X-InferHub-Priority: background
```

- The client's class comes from `Auth:Clients[].Priority`; the header only lowers it.
- **A running job is never stopped.** The higher class is next, not now.
- **Nobody waits for ever.** A job overtaken for `Priority:MediaMaxOvertakenSeconds` (1800) goes before every class.
- **Background work cannot fill the queue for others.** `Images:Jobs:MaxQueueDepth` (32) counts only jobs of the same class or a
  higher one. With classes off it counts them all, as before.
- **No machine is kept free.** `Priority:ReserveSlots` is for chat; on a fleet with one card, a reserve would mean background
  pictures never run.
- `queuePosition` and `priority` are in `GET /api/images/jobs` and `GET /api/videos/jobs`. The position is the place in line; a job
  behind may still start first, on a machine this one cannot use.

A full queue is `503` + `Retry-After`, the same status and header as every other limit here, so your retry logic behaves
identically whichever one it hit.

### A node that disappears mid-job fails the job, and never retries it

An image job that died at step 22 produced no output, so it is *technically* retryable — and
retrying it would silently double the GPU-minutes and the ledger units for one request. It fails with
`node_lost` and you decide. A job still `queued` when its node goes away has spent nothing and is
simply routed again.

### Every route is yours only

A job id belonging to another client is a `404`, byte-identical to one that does not exist — never a
`403`. On a surface whose ids are only knowable by having been issued one, the difference between
"not yours" and "not there" *is* the isolation boundary.

### Solo mode gets the same five routes

A standalone node serves `/api/images/jobs` itself, with the same bodies and the same statuses — one
job at a time, because it is a box with a card in it. The deployment least likely to have a proxy
that tolerates a two-minute request is the one somebody is running on a laptop.

## Text to video (v3.25+)

A node with a card and the `:diffusion` image can render short clips, and the API is **OpenAI's
Videos API** — not one of ours:

```bash
curl -s http://localhost:5080/v1/videos   -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json'   -d '{"model":"wan-t2v-1.3b","prompt":"a paper boat on a puddle, slow dolly in","seconds":5}'
# {"id":"video_8f3c…","object":"video","model":"wan-t2v-1.3b","status":"queued","progress":0,
#  "seconds":5,"size":"832x480","created_at":1755400000}

curl -s http://localhost:5080/v1/videos/video_8f3c… -H "Authorization: Bearer $KEY"
# …"status":"in_progress","progress":42…

curl -s http://localhost:5080/v1/videos/video_8f3c…/content -H "Authorization: Bearer $KEY" -o out.mp4
```

`GET /v1/videos/{id}` polls, `/content` fetches the bytes **once**, and `DELETE` cancels and drops
it. That is the whole surface.

> **Measured in v3.28, on a 3090 Ti, and worth knowing before you first run one.** A five-second
> `wan-t2v-1.3b` clip at 832×480 is **~143 s of cold model load plus ~340 s of generation** — 378 s
> end to end, 81 frames, 982 KB of H.264. Two things follow. **Set
> `Dispatcher:Deadlines:video` to 3600** (v3.54; before it, raise `Dispatcher:TimeoutSeconds` for
> everything): the default of 300 covers tool jobs too and gives up while the model is still loading. And the first pull is **~29 GB**, because "1.3B" names the transformer
> only — the UMT5 text encoder is ~11B and every weight in that repository is fp32 with no fp16
> variant.

### Why this one is adopted and the image one was invented

[v3.15](#a-job-that-takes-two-minutes-v315) built `/api/images/jobs` because OpenAI has no
asynchronous *Images* API to adopt, and this project's rule is to speak the dialect clients already
speak and to invent only where there is none. Video has one, and it is asynchronous by construction
— create, poll, fetch, delete — so `client.videos.create(...)` in any OpenAI SDK works against a
hub that can serve it.

Two of that dialect's routes are **501s that say why** rather than 404s that read like an old
server. `GET /v1/videos` would enumerate your jobs, and this coordinator holds no such index — the
id it handed you *is* the capability to fetch the bytes. `POST /v1/videos/{id}/remix` needs the
request kept after the job ends, and nothing durable here holds a prompt.

### It is the same job model, so it is the same everything else

The queue, the per-step progress, the cooperative cancel that leaves the worker holding its weights,
the five-minute read-once retention and [v3.24's optional
durability](#a-job-can-survive-a-restart-if-you-say-so-v324) are the code the image jobs already
run. `Images:Jobs:*` configures both, and `Images:MaxResponseBytes` bounds both — one wire, one
ceiling, clamped by `Tools:MaxAttachmentBytes` as always.

A video id will not open an image route and an image id will not open a video route: both are the
same `404` an unknown id earns.

### Three models since v3.26, and four things worth knowing about all of them

| Recipe | Geometry | Clock | VRAM | Download |
|---|---|---|---|---|
| `wan-t2v-1.3b` | 832×480 / 480×832 | 16 fps, 2–5 s | ~15.5 GB, bf16 | ~29 GB |
| `wan-t2v-14b-720p` | 1280×720 / 720×1280 | 16 fps, 2–5 s | **~24 GB at nf4** (~50 GB at bf16) | ~75 GB |
| `cogvideox-2b` | 720×480 only | **8 fps**, one 6 s offer | ~16 GB, fp16 | ~13 GB |

All three are **Apache-2.0**, so none of them needs a licence decision.
**`wan-t2v-14b-720p` does not fit a 24 GB card**, and that is the VRAM gate doing its job rather
than an oversight: a node with 24 GB never declares it, so the hub never routes to it and nobody
finds the ceiling four minutes into a render. A recipe's figure is sized at the **largest**
`(size, seconds)` pair it offers, because the gate is handed one number before any caller exists.

**`cogvideox-2b` is why `fps` is a required field.** It runs at 8 where Wan runs at 16, and a
worker that fell back to 16 would encode its 49 frames at twice their rate — not an error, a clip
that plays at double speed. 49 frames at 8 fps is **6.125 s**, so `seconds: 6` is the label and
6.125 is what comes back.

- **"1.3B" names the transformer only.** The text encoder beside it is UMT5-XXL at ~11B, every
  weight in the repo is stored fp32 with **no fp16 variant**, and the first pull is **~29 GB**. The
  recipe declares 15 500 MiB of VRAM for that reason, not for 1.3B of it.
- **Sizes divide by 16, not by 8.** `840x480` is a perfectly good *image* size and an invalid video
  one; the refusal says so at the edge rather than four minutes into a job.
- **`seconds` is a label, and the response reports the measurement.** A latent video pipeline puts
  frames on a 4k+1 grid, so `seconds: 5` means 81 frames and 81 frames at 16 fps is **5.06 s** —
  which is what comes back. A duration the model does not offer is refused naming the list, never
  rounded to the nearest one.
- **`fps` is not yours to set — and since v3.26 the recipe must state it.** It is the rate the model
  was trained at; re-timing the frames at encode changes how fast the world moves. A recipe that does
  not declare it is skipped and logged by name rather than assumed to be 16.

### A clip from a picture, and a clip with sound (v3.149)

Two more recipes, and OpenAI's own field for the picture a clip starts from. Send the request as
`multipart/form-data` with the picture in `input_reference`:

```bash
curl -s http://localhost:5080/v1/videos -H "Authorization: Bearer $KEY" \
  -F model=kandinsky6-lite -F prompt="the dragon wakes and spreads its wings" \
  -F seconds=5 -F input_reference=@dragon.jpg
```

Without a picture the JSON body works exactly as before. The picture is **centre-cropped to the
clip's shape** and scaled to its size, so a portrait photo sent for a landscape clip loses its top
and bottom rather than being squashed. A model that cannot start from a picture says so, naming what
it can do; a picture named in a JSON body is a `400` rather than ignored. A Google model behind a
cloud provider refuses a picture for now.

| Recipe | Geometry | Clock | From a picture | Sound | VRAM | Download |
|---|---|---|---|---|---|---|
| `kandinsky6-lite` | 864×480 / 480×864 | 24 fps, 5 s | yes | **yes**, 44.1 kHz AAC | ~21 GB | ~27 GB |
| `wan2.2-ti2v-5b` | **1280×704** / 704×1280 | 24 fps, 5 s | yes | no | ~21 GB | ~34 GB |

Both are permissive (MIT and Apache-2.0). Both keep their text encoder **off the card** between
prompts (`cpuOffload` in the recipe): Kandinsky's encoder is 16.6 GB beside a 6.4 GB model, and Wan
2.2's 720p clip does not fit 24 GB with everything resident. That costs seconds a clip, not minutes.
`kandinsky6-lite` is distilled: it runs at 10 steps and **guidance 1.0 only**, so it refuses another
`X-InferHub-Video-Guidance` and any negative prompt before it loads.

Measured on a 3090 Ti, one 5-second clip each, and every clip watched:

| | Wall | Peak on the card |
|---|---|---|
| `kandinsky6-lite`, text, first clip after the load | 675 s | 23 744 MiB (about 3 GB of it other programs) |
| `kandinsky6-lite`, from a picture, warm | 256 s | 23 315 MiB (the same) |
| `wan2.2-ti2v-5b`, text | 1 150 s | 20 171 MiB (the same) |
| `wan2.2-ti2v-5b`, from a picture | 1 152 s | 21 116 MiB (0.7 GB of it other programs) |

Kandinsky's first clip pays for moving its encoder on and off the card for the first time; the
second spends 40 s before the first step instead of 207. Wan 2.2 at 1280×704 is about 22 s a step,
50 steps.

The `:diffusion` image moved to `diffusers` 0.44 and `transformers` 5 for these, and the recipes
that shipped before were rendered again on the published image before this was written.

### A clip in, a clip out: restyle, inpaint, extend (v3.150)

OpenAI's Videos API defined two more routes, `POST /videos/edits` and `POST /videos/extensions`.
Both name the source clip as `{"video": {"id": …}}`, a video the vendor kept. This hub keeps no
finished clip (it is handed out once), so the same routes take the **file**, as `multipart/form-data`
with the clip in a `video` part:

```bash
# restyle: the same motion, a new look
curl -s http://localhost:5080/v1/videos/edits -H "Authorization: Bearer $KEY" \
  -F model=wan-vace-1.3b -F video=@dragon.mp4 \
  -F prompt="a red dragon on a pile of gold in a sunlit cave, an oil painting"

# inpaint: redraw only what the mask selects (transparent = redraw, OpenAI's convention)
curl -s http://localhost:5080/v1/videos/edits -H "Authorization: Bearer $KEY" \
  -F model=wan-vace-1.3b -F video=@dragon.mp4 -F mask=@flowers.png \
  -F prompt="a red dragon on gold coins in a sunlit cave, a grassy river bank"

# extend: the whole clip back, with four new seconds after it
curl -s http://localhost:5080/v1/videos/extensions -H "Authorization: Bearer $KEY" \
  -F model=wan-vace-1.3b -F video=@boat.mp4 -F seconds=4 \
  -F prompt="the paper boat drifts on, the camera keeps moving"
```

Each answer is an ordinary video object. Poll it and fetch `/content` once, as with any clip. A
JSON body, a stored-video id included, is a `400` that says to send the file.

- **One picture masks every frame.** It must be the clip's size, and it is cropped and scaled with
  the frames. `X-InferHub-Mask-Convention: luminance` takes a white-is-change mask instead.
- **The clip is read at the model's rate and size.** A 30 fps phone clip is picked by time, not
  slowed down, and centre-cropped to 832×480 or 480×832. An edit renders 2–5 s. A longer source is
  refused unless `seconds` says how much of its start to edit, or, since v3.151, a hub with
  [segments](#one-long-clip-many-machines-v3151) on cuts it.
- **An extension returns the source plus 4 s**, and is billed for the 81 frames the model actually
  denoised (the last second of the source and the four new ones), not for the clip it returns.
- **The source's sound is kept** under the new picture; an extension is silent after it ends.

| Recipe | Geometry | Clock | Operations | VRAM | Download |
|---|---|---|---|---|---|
| `wan-vace-1.3b` | 832×480 / 480×832 | 16 fps, 2–5 s edits, +4 s | restyle, inpaint, extend | ~15.5 GB, encoder off the card | ~19 GB |

`video-edit` is a capability of its own beside `video`: a model that edits clips is never sent a
text-to-video request, and `Node:Capabilities:Disabled` can turn either off.

**What it does well and what it does not**, from watching every clip on a 3090 Ti:

- **Restyle keeps the motion and changes the look.** The dragon clip came back with the same camera, the
  same wing beats and the same dragon in every frame, in heavy, saturated paint. It changes the palette
  and the texture. It did not produce the named medium: a prompt that asked for watercolour got paint.
- **Inpaint fills the selection from the scene around it, with no seam.** A mask over the flowers on a
  river bank came back as grass, and a mask over part of a stream came back as more water. Outside the
  mask the frames are unchanged. It did not add the thing a prompt asked for: a campfire on the bank and
  lava in the stream were tried three times (guidance 5 and 8), and none appeared. Use it to remove or
  replace with background, not to add an object.
- **An extension continues the clip with no visible join.** The scene and the light carry on. Over four
  new seconds a paper boat changed shape, so read long extensions as a continuation of the scene, not
  of every object in it.

| 81 frames, 832×480, 30 steps | Wall | Peak on the card |
|---|---|---|
| restyle | 705 s | 16 054 MiB |
| inpaint | 682 s | 15 965 MiB |
| extend (+64 frames, 145 back) | 697 s | 16 016 MiB |

About 0.9 GB of each peak is other programs. A 2-second edit (33 frames) takes about 190 s.

### One long clip, many machines (v3.151)

An edit takes at most the model's longest clip, 5 s on `wan-vace-1.3b`. With segments on, the hub takes
a longer one and spreads it over every machine that has the model:

```json
"Images": { "Video": { "Segments": { "Enabled": true, "MaxSegments": 24, "MaxAttempts": 2 } } }
```

```bash
curl -s http://localhost:5080/v1/videos/edits -H "Authorization: Bearer $KEY" \
  -F model=wan-vace-1.3b -F video=@walk-30s.mp4 -F prompt="the same street, thick oil paint"
```

- **A machine plans the cut.** It reads the clip's length (no frame decoded, no model loaded) and
  answers: 5-second segments overlapping by half a second, the last one moved back to end on the
  clip's last frame. A clip that fits in one piece runs exactly as before.
- **Each segment is a job of its own**, for any free machine with the model. Every segment gets the
  same seed, size and steps. Four free machines take four segments at the same time.
- **One machine joins them.** Each overlap is crossfaded, and the source's sound is laid over the
  whole clip, never cut with the picture.
- **A machine lost mid-way costs its segment, not the clip.** The segment is sent again, up to
  `MaxAttempts` times in all. A model's refusal is not sent again.
- **Billed once**: the segments that came back, and the joined clip's seconds. The lost attempt's
  card time is not on the caller's bill.
- A picture or a clip of a higher class starts at the next segment boundary, not after the whole
  clip. A cancel stops the segments that are running and sends none of the rest.

Only a restyle or an inpaint of the whole clip is cut. An explicit `seconds` still edits the start of
the clip, and an **extension is never cut**: each piece would start from the last frame of the one
before, a chain, not parallel work. Extend twice instead. A solo node still refuses a clip longer
than the model's longest: on one card the segments would only run one after another.

**Run on one 3090 Ti, through a hub and a node built from this release** (one machine, so this shows
the segments travel and survive a loss; it is not a speed figure):

| Clip | Segments | What happened | Wall |
|---|---|---|---|
| 9 s, 832×480, with a sound track | 2 × 81 frames | segment 0 in 669 s; the node was **killed** two thirds into segment 1 and started again; segment 1 was sent again and ran 694 s; joined in 1.9 s; billed for two segments | 1 836 s |
| 4 s (a test recipe cut to 2 s segments) | 3 × 33 frames | 196, 194 and 184 s; joined in 2.5 s | 596 s |

Peaks on the card were 16.1–17.3 GB, with about 2 GB held by other programs. The sound track came
through on both.

**What the seams look like.** The motion carries across every join: the boat is where it was, moving
the way it was. The first clip showed the problem the overlap alone does not solve: the two segments,
one seed and one prompt, came back in **two palettes**, warm amber and then cold blue, and the
crossfade made that a half-second dissolve between two looks. The join now gives every segment the
first one's colours, measured over the frames they share. The second clip kept one palette from start
to end. What remains is shape: the model draws the boat slightly differently in each window, and in
the overlap that shows as a brief double outline. A longer `segmentOverlap` (in the recipe) makes
that dissolve slower; it does not make the two drawings agree.

### Lip sync: a clip and a voice in (v3.152)

A clip of somebody talking and a voice in; the same clip out, as long as the voice, with the mouth
following the words and the voice under it:

```bash
curl -s http://localhost:5080/v1/videos/lipsync -H "Authorization: Bearer $KEY" \
  -F model=musetalk-1.5 -F consent=true -F video=@interview.mp4 -F audio=@new-words.wav
```

The answer is a `video` object like any other: poll `GET /v1/videos/{id}`, fetch
`/v1/videos/{id}/content` once.

**It is off until you turn it on, twice.** It puts words in a real person's mouth, so a node offers
it only with both of these:

```json
"Tools": { "Image": { "LipSync": { "Enabled": true }, "AcceptedLicenses": [ "musetalk" ] } }
```

MuseTalk's code and weights are MIT; its training data's commercial terms are yours to read, which is
why the licence is a separate grant. **Every request must send `consent=true`**, stating that the
people in the clip agreed. The server cannot check that, so it refuses a request that does not say
it. **Every answer is marked as made by AI** in the mp4's metadata (`comment`, `description`,
`ai_generated=true`). That is a label a re-encode drops, not a watermark. Whether it is enough for the
EU AI Act's rule on deepfakes, or for your country's, is a question for a lawyer, not for this README.

- **As long as the voice.** A shorter clip is looped forwards and backwards, never with a jump; a
  longer one is cut where the voice ends. At most 120 s of voice and 1920×1080 a frame.
- **The face only.** The mouth and jaw are redrawn at 256×256 and pasted back; the rest of the
  frame is the clip's own. A frame with no face is left as it was, not billed, and the answer warns
  how many there were. A clip with no face at all is refused.
- **Billed** as one step per frame with a face, at the clip's size, and the clip's seconds.
- **No prompt.** A prompt is a 400: the voice is the only thing that changes the clip.
- **With segments on** (above), a long voice is cut into pieces of 250 frames that meet end to end:
  each frame depends only on its own picture and its own slice of the voice, so nothing is blended
  and the voice is laid once over the joined clip.

**Run on one 3090 Ti**, through a hub and a node built from this release: a 480×832 portrait and a
10.6 s synthetic voice. The model loads in about 11 s (1.9 GB); the 169 frames took 15–16 s, with a
3.0 GB peak, 22 s from submit to done. The same clip in three segments came out within about 1/255 a
pixel of the whole one, with nothing visible at the cuts. The mouth opens on the words and closes in
the pauses (measured: the lip opening follows the voice's loudness at r = 0.48, against 0.05 for the
clip without lip sync). The beard and chin come back slightly softer than the rest of the frame; the
next paragraph is the fix.
**Not tried yet**: a real person's face and voice, a face turned to the side, and several faces.

**A sharper mouth, if you want it (v3.152.1).** MuseTalk draws the face at 256×256, so the mouth,
teeth and beard come back soft. One node key runs GFPGAN v1.4 (Apache-2.0) over each generated face
at 512×512 before it is pasted back, mixed over MuseTalk's face by the amount you set:

```json
"Tools": { "Image": { "LipSync": { "Enabled": true, "Sharpen": 0.7 } } }
```

`0`, the default, is off: nothing is downloaded or run, and the answer is exactly what v3.152.0 made.
`0.7` is sharp and keeps some of the beard's own texture; `1` is GFPGAN's face alone. Turning it on
fetches one 350 MB file once (pinned by sha256, through the hub's relay on a sealed node), so it needs
`Tools:AllowModelDownload` or the file already in the cache. On the same clip: 22.5 s instead of
16.2 s, 335 MiB more at the peak, and the sync unchanged (r = 0.49). GFPGAN draws the face it
expects, which is why it is off by default: check that a real person still looks like themselves.

### Usage, and the two units

A video meters **both**: `megapixel_steps` — `width × height × frames × steps / 1e6`, because a
video transformer denoises the whole latent stack on every step — and `video_seconds`. The first is
the card's real cost and spends the same `MegapixelStepsPerDay` budget an image does, because it is
the same card: a 5-second 832×480 clip at 30 steps is about **970** megapixel-steps against an SDXL
image's 31. The second is the number a human asks about, and neither can be derived from the other.
`inferhub_video_seconds_total{kind,model}` is on `/metrics`, and emits nothing at all on a fleet
that has never rendered one.

**Since v3.27 both units are also gates.** `VideoSecondsPerDay` is the budget in the unit a person
sizes; `MegapixelStepsPerDay` remains the one that describes the card. A submission is refused if
*either* is spent, with a `402` naming which — before v3.27 only the megapixel-step budget was
checked, so a fleet that meant "an hour of video a day" had no way to say it.

### Watching one from the console

`/console` has a **Video** panel: submit a prompt, watch the row (queue position, step *n* of *m*,
elapsed, which node), cancel, and play the clip in the page. It speaks `/v1/videos` — the same routes
an SDK calls — for everything except listing, which that dialect refuses on purpose; the listing is
`GET /api/videos/jobs` and is client-scoped, so the panel holds a **client** key rather than the
admin key. A fetched clip is consumed: it lives in the browser tab and the hub has dropped its copy.

Underneath it, **Video recipes on the fleet** answers "why can I not use that model" for clips the
way the Images panel does for pictures — the licence, the card, a profile, or weights that are not
there yet. `wan-t2v-14b-720p` showing `over-budget` on a 24 GB box is the ceiling working, not a
fault, and the row says so.

### What the video track does not do yet

**No caller-chosen fps.** **No sound from the Wan recipes**: they produce none, and a silent track
added to look complete is a lie in a container — `kandinsky6-lite` is the one that makes sound
([v3.149](#a-clip-from-a-picture-and-a-clip-with-sound-v3149)). **No 480p entry for the 14B** — the same weights at a
second geometry means two recipe ids over one loaded pipeline, which the residency map would count
twice against one card; that is a phase, not a JSON file. **No listing on `/v1/videos`** — an id is
the capability to fetch the bytes, so the dialect's enumeration stays a `501` that says why, and the
console's listing is a client-scoped route of our own. **`wan-t2v-14b-720p` and `cogvideox-2b` have still not been run here**: what is said about those two
comes from their configs, their model cards and the pinned `diffusers` wheel. `wan-t2v-1.3b` was
watched in v3.28, the two v3.149 recipes before they shipped, and `wan-vace-1.3b` in v3.150. **No
moving mask and no 14B VACE yet**: one picture masks every frame, and the bigger model has not been run here.
**Segments (v3.151) have no speed figure yet**: there is one card here, and two nodes over one card
prove the segments travel, not that the clip is faster.
**Lip sync (v3.152) makes no voice**: it takes yours. A voice made here and then lip-synced is a
pipeline, and it is the next track item but one.

## Configure the fleet, not the boxes (v3.11+)

Twenty nodes means twenty `appsettings.json` files and twenty restarts. A **node profile** is the
coordinator saying what a node should be doing — and the node deciding whether it may:

```bash
curl -X PUT http://localhost:5080/api/admin/profiles/gpu-boxes \
  -H "Authorization: Bearer $ADMIN" -H 'Content-Type: application/json' -d '{
    "selector": { "labels": { "tier": "gpu" } },
    "capabilities": { "embed": false },
    "tools": { "whisper": true, "piper": false },
    "models": { "ensure": ["llama3.2"], "remove": [] },
    "maxConcurrency": 4
  }'
```

Every node whose labels match applies what it can, and reports back what it would not do and why.
`GET /api/admin/nodes/{id}/profile` is the answer to "I wrote that and the box still does what it
did before".

### The hub can only ever narrow a node, and the check runs on the node

This is the design decision the feature exists around, and most systems in this space get it the
other way round. A profile can switch a capability **off**; it cannot re-open one the box's own
`Node:Capabilities:Disabled` closed. It can **stop** a tool; it cannot introduce one — a tool id that
is not already in that node's `Tools:Allowed` is refused by name, and there is no field anywhere in a
profile for a command, a path or an interpreter. It can **lower** `MaxConcurrency`; raising it is
refused, because that number is a statement about hardware you own and the coordinator does not.

The clamp that enforces all of this runs **on the node**, not on the hub. A clamp on the hub is a
clamp an attacker skips by not being the hub: the point is that a compromised or misconfigured
coordinator cannot turn a fleet of GPU boxes into fleet-wide remote code execution. What a profile
can do is bounded by what you already put in the file on the machine.

### Desired state, so a rebooted node fixes itself

A profile is not a command. A node asks for its profile every time it registers, so a box that was
being rebuilt when you wrote one converges on the way back in, with no operator action and nothing
for the hub to remember. Re-applying the same revision changes nothing and says so — which is why
that reconnect is safe to run unconditionally instead of re-pulling forty gigabytes of weights.

Refusals are **per item**: a profile asking for one impossible thing and four possible ones applies
the four and reports the one. A profile is never a startup dependency and **never restarts a node** —
switching a tool off stops its workers in place, and switching it back on starts them again.

### Selectors, conflicts and persistence

Selectors are exact: a `nodeId`, or a set of `labels` of which **every** pair must match. No globs,
no expression language — a pattern dialect pointed at a security boundary is how somebody's node ends
up matched by a rule that reads correct. A selector that names nothing matches **nothing**, and is
refused with a 400 rather than quietly applying to every box you own.

If two profiles match one node, neither is sent. The node keeps what it last applied and `/api/status`
and the console show it as `conflict` until you fix the selectors — silent precedence is how a node
ends up in a state no single document explains.

Profiles are in memory by default and a coordinator restart forgets them; set
`Fleet:Profiles:Persistence` to `file` or `postgres` to keep them (`postgres` is what an HA pair
wants, so both hubs read one fleet configuration). Losing them is survivable by design: every node
falls back to its own configuration, which is never a wrong answer and never a capability nobody
granted.

## A corpus on every node (v3.12+)

Retrieval used to be the hub's, or a standalone node's, and never both. From v3.12 the coordinator can
**turn retrieval on for a node, choose its vector engine, and have the node bring it up** — without
editing a file on the box and without restarting it:

```bash
curl -X PUT http://localhost:5080/api/admin/profiles/edge-boxes \
  -H "Authorization: Bearer $ADMIN" -H 'Content-Type: application/json' -d '{
    "selector": { "labels": { "site": "sofia" } },
    "retrieval": {
      "enabled": true,
      "provider": "qdrant",
      "url": "http://qdrant.sofia.internal:6333",
      "credentialRef": "sofia-qdrant",
      "collections": ["site-sofia-docs"],
      "embeddingModel": "nomic-embed-text"
    }
  }'
```

The node starts the corpus while it keeps answering chat. Switch it off and the retrieval routes go
back to 501 with the sentence they have always had, the in-flight retrievals drain rather than fault,
and the corpus is still there when you switch it back on.

### One authority per collection name, and the hub knows who it is

v3.6 refused to let a meshed node hold its own corpus, because a node with hub-derived replicas *and*
an authority under the same names is a collection with two truths and a replication pass waiting to
overwrite one of them. **That rule is not relaxed** — a node that sets `LocalApi:Retrieval:Enabled` by
hand while meshed still refuses to boot.

What changed is that the hub can now be the one who *assigns* the corpus, and can therefore be the one
who *knows*:

- The hub records an **owner** per collection: `hub`, or `node:{id}`.
- A hub-side create of a node-owned name is a **409 naming the owner** — not a mystery conflict.
- **Replication and healing never target a node-owned collection.** There is nothing hub-side to
  derive replicas from, and pushing an empty snapshot at the owner would be the hub deleting somebody's
  corpus while reporting success.

### The client API does not move

A client posts to `/api/collections/{c}/documents` and searches at `/api/collections/{c}/search`
exactly as before, whether the chunks are in the hub's store or on a box in another city. The hub
sees a node-owned collection and dispatches the work to its owner over the connection the node already
opened — so client scoping, quotas and the response shapes are all the ones you already had.

Two things are said out loud rather than left to be discovered:

- **PDF is a 415 on a node-owned collection.** The PDF extractor ships with the coordinator only, and
  a hub that extracted the text and shipped chunks would be a second ingestion path with different
  chunking and a different failure mode. Convert to text or Markdown, or use a hub-owned collection.
- **An owner that is not connected is a 503 naming the node**, never a quiet answer from the hub's own
  store. A confident answer from the wrong corpus is the failure nobody notices.

### Federated retrieval across corpora (v3.40+)

A single query can now fan out to several collections at once — hub-owned and node-owned, mixed —
and come back as one ranked list:

```bash
curl localhost:5080/api/retrieve/federated -H 'Content-Type: application/json' -d '{
  "collections": ["site-sofia-docs", "release-notes"],
  "query": "how does node ownership work",
  "k": 5
}'
```

Each name runs through the exact single-collection path `/search` already uses — nothing about how a
collection is searched changes — in parallel, bounded by a per-collection `maxWaitMs` (4s default).
The ranked lists are combined by Reciprocal Rank Fusion, keyed by `(collection, id)` so two unrelated
corpora's identically-named chunk ids are never merged into one. The response names every source's
outcome:

```jsonc
{
  "matches": [{ "collection": "site-sofia-docs", "id": "c1", "score": 0.031, "payload": "…" }],
  "sources": [
    { "collection": "site-sofia-docs", "status": "ok", "matches": 3, "elapsedMs": 42 },
    { "collection": "release-notes", "status": "timeout", "matches": 0, "elapsedMs": 4000 }
  ]
}
```

A collection outside the caller's scope or that genuinely doesn't exist reports `not_found` — the two
are indistinguishable, exactly as a single-collection request already keeps them (phase-31 D3). An
owner that is offline reports `unavailable` rather than being silently dropped or answered from the
wrong corpus. A slow source times out without failing the other collections' answers. At most 16
collections per call.

### A node-owned collection can survive its owning node (v3.42+)

Until now, a node-owned collection lived only on that node's own disk — if the box was gone for good,
so was the corpus. An admin can now assign a **standby**:

```bash
curl -X POST localhost:5080/api/admin/collections/site-sofia-docs/standby/gpu-box-2 \
  -H 'Authorization: Bearer <admin-key>'
```

While the primary is healthy, the hub relays its snapshot and every subsequent write to the standby —
without ever holding a copy itself, the same "this hub deliberately holds no copy of it" guarantee a
node-owned collection always had. If the primary is confirmed gone (not a reconnect blip — a
configurable grace period, off by default via `CorpusFailover:Enabled`), the standby is promoted: it
becomes the collection's new owner through the exact same profile mechanism an admin's own assignment
uses. There is no automatic failback — a primary that comes back afterward holds a stray copy an
operator resolves by hand.

Two things worth knowing: this covers the `local` provider only for now (`qdrant`/`postgres`-owned
collections have no standby path yet), and it is off on both ends by default — a node forwards nothing
unless `LocalApi:Retrieval:ReplicateOwnedCollections` is set, and the hub promotes nothing unless
`CorpusFailover:Enabled` is set.

### The engine, the secret and the disk stay the operator's

A profile names `provider` and `credentialRef`. It cannot name a **secret**: `credentialRef` is a
*name*, resolved on the node against `LocalApi:Retrieval:Credentials:{ref}`, and a name the box does
not have is a refusal naming the key — never a fall back to an unauthenticated connection to your
Qdrant. There is no field anywhere in a profile for a data directory, either.

A node runs `local` (its own disk), `qdrant` or, since v3.38, `postgres` — the same
`PostgresVectorStore` the coordinator uses, shared via a project the node references directly. The
one asymmetry with Qdrant: `postgres` has no `credentialRef` path, because a connection string
already carries its own password and has nowhere clean to graft a hub-resolved secret onto — set
`LocalApi:Retrieval:Postgres:ConnectionString` on the node itself.

A start that fails — unreachable engine, unresolvable credential, wrong dimension — leaves the node
with **no corpus and a reported refusal**, visible on `/api/status` and in the console, while the node
goes on serving chat.

## One box, one container: chat, RAG and speech (v3.13+)

Six releases add up to one story, and the sections above tell it in pieces. Here it is once, top to
bottom. **A coordinator on a small always-on host, one GPU box, and everything else configured from
the hub** — no file edited on the GPU machine after the first `docker run`, no restart, and inference
never stops while you do it.

**1. The hub.** Anywhere; no GPU.

```bash
docker run -d --name inferhub-hub \
  -e Auth__AdminApiKeys__0="$ADMIN_KEY" \
  -e Auth__ApiKeys__0="$CLIENT_KEY" \
  -e Auth__NodeEnrollmentSecret="$ENROLL" \
  -v inferhub-hub:/data -p 5080:8080 \
  ghcr.io/dev-art-solutions/inferhub-coordinator
```

**2. The GPU box.** One container. It carries Ollama *and* the speech workers, dials out to the hub,
and needs no inbound rule of its own. The labels are what a profile will select on in step 4.

```bash
docker run -d --name inferhub-node --gpus all \
  -e Coordinator__Url=http://hub.example:5080 \
  -e Coordinator__EnrollmentSecret="$ENROLL" \
  -e Node__Labels__role=gpu \
  -e Tools__Enabled=true -e Tools__Allowed__0=whisper -e Tools__Allowed__1=piper \
  -v inferhub-node:/data \
  ghcr.io/dev-art-solutions/inferhub-node:tools

docker exec inferhub-node ollama pull llama3.2
```

`Tools:Allowed` is the operator's grant and **the ceiling the hub can never raise** — step 4 can
switch those two tools off, and can never introduce a third.

**3. Chat, already.** Point anything that speaks Ollama or OpenAI at the hub.

```bash
curl http://hub.example:5080/v1/chat/completions \
  -H "Authorization: Bearer $CLIENT_KEY" -H 'Content-Type: application/json' \
  -d '{"model":"llama3.2","messages":[{"role":"user","content":"Hello!"}]}'
```

**4. Give the box a corpus — from the hub, with no file edited on the box.**

```bash
curl -X PUT http://hub.example:5080/api/admin/profiles/gpu-boxes \
  -H "Authorization: Bearer $ADMIN_KEY" -H 'Content-Type: application/json' \
  -d '{
        "name": "gpu-boxes",
        "selector": { "labels": { "role": "gpu" } },
        "maxConcurrency": 2,
        "retrieval": {
          "enabled": true, "provider": "local",
          "collections": ["handbook"], "embeddingModel": "all-minilm"
        }
      }'
```

The node pulls the profile, **clamps it against its own configuration**, brings the corpus up at
runtime, and reports what it applied and what it refused. Ingest and search stay on the hub's own
API — the hub dispatches them to the owner:

```bash
curl -X POST http://hub.example:5080/api/collections/handbook/documents \
  -H "Authorization: Bearer $CLIENT_KEY" -F file=@handbook.md

curl http://hub.example:5080/v1/chat/completions \
  -H "Authorization: Bearer $CLIENT_KEY" -H 'Content-Type: application/json' \
  -H 'X-InferHub-Retrieve: handbook' \
  -d '{"model":"llama3.2","messages":[{"role":"user","content":"What is our refund window?"}]}'
```

**5. Speech, on the same box, with no extra deployment.** The `:tools` image already carries the
workers; routing is per `(capability, model)`, so **a node busy transcribing is still a candidate for
chat**.

```bash
curl -X POST http://hub.example:5080/v1/audio/transcriptions \
  -H "Authorization: Bearer $CLIENT_KEY" \
  -F file=@meeting.m4a -F model=whisper-small -F response_format=srt
```

**6. Watch all of it on one page.** `http://hub.example:5080/console.html`, admin key in the bar at
the top.

### Driving all of it from one page (v3.13+)

The console is plain HTML, CSS and JavaScript served by the coordinator — no build step, no bundler,
no framework, and nothing to install. It reads `/api/status` and `/api/admin/*` and adds no API of
its own.

| Panel | What it answers |
|---|---|
| **Needs attention** | Everything that is *not* doing what it was told, with the reason. Above the fold, hidden when there is nothing to say. |
| **Capabilities** | Node × capability, plus a fleet row: how many boxes serve `chat`, `embed`, `transcribe`, `speak`, and over how many models. |
| **Cloud providers** (v3.34) | Every place a prompt can go that is not one of your machines — policy, credential, claimed models, dispatched, failed, and the vendor's own words on the last failure. The one panel that stays visible when it is empty, to say nothing leaves your machines. |
| **Tools** | Per node and manifest: allowed or not, running / suspended / stopped / not-allowed, live workers, requests, and the last error in the worker's own words. |
| **Node retrieval** | Which node hosts which corpus, on which engine, with how many records — and why it is not running, when it is not. |
| **Node profiles** | The profile book, an editor, apply and delete — and a table of which boxes took which revision, and what each refused. |

**Desired beside effective, always.** A profile that says `maxConcurrency: 8` against a box whose
own config caps it at 2 is not an error and not a silent no-op: the node applies the 2, reports the
refusal with the key that stopped it, and the console shows both. That is the whole design —
[the hub can only ever narrow a node](#the-hub-can-only-ever-narrow-a-node-and-the-check-runs-on-the-node),
so "it did not take" needs "and here is what stopped it" beside it or it reads as a bug.

A worked example of the confusion this removes: you drop `whisper.json` into the manifest directory
and nothing happens. The node logs it, but the node is a box you are not tailing. The console shows a
**not-allowed** row and one sentence — *the manifest is on the box but `Tools:Allowed` does not name
it* — which is the difference between one config line and an afternoon.

### What `/metrics` gained

The [Prometheus endpoint](#prometheus-metrics-v210) grew the series this track needs:

| Series | Labels |
|---|---|
| `inferhub_capability_nodes`, `inferhub_capability_models` | `capability` |
| `inferhub_tool_requests_total` | `node`, `tool`, `outcome` |
| `inferhub_tool_workers` | `node`, `tool`, `state` |
| `inferhub_tool_pool` | `node`, `tool`, `state` |
| `inferhub_audio_seconds_total`, `inferhub_audio_characters_total` | `kind`, `model` |
| `inferhub_profile_state` | `profile`, `state` |
| `inferhub_node_backend_health` | `node`, `state` — **v3.36+** |
| `inferhub_node_corpus_records` | `node`, `collection` |

**Absence stays absence.** A capability nobody serves, a tool nobody loaded, a profile nobody wrote
and a corpus nobody assigned each produce **no series at all** rather than a zero — the same rule the
per-node throughput gauges have followed since v2.10. A dashboard reading `transcription capacity: 0`
on a fleet that was never asked to transcribe would page somebody at three in the morning about a
feature nobody turned on.

The two audio counters are deliberately separate: a transcription is metered in **seconds** and a
synthesis in **characters**, and one summed `units` series would add the two into a number nobody can
tell is wrong. `inferhub_profile_state{state="refused"}` and `{state="conflict"}` are the two worth
alerting on — both mean a box is not doing what your fleet configuration says it should.

`inferhub_node_backend_health{state="unreachable"}` and `{state="wedged"}` are the third: a node
that is *connected* and cannot answer. It follows the same absence rule — a node that reports no
opinion (one older than v3.36, one with `Ollama:Supervisor:Watch` off, or one whose backend is a
cloud vendor) emits **nothing**, because `state="healthy" 0` would read as a measurement that came
back bad rather than a question nobody asked.

## One box, one card: a picture, a panorama, an edit (v3.19+)

The image track is six releases and the sections above tell it in pieces. Here it is once, top to
bottom, on **one GPU box beside the fleet you already have** — and the point of putting `:diffusion`
in its own container is that this box does nothing else.

**1. The node.** A card, a volume, and the same enrollment secret your other nodes use.

```bash
docker run -d --name inferhub-diffusion --gpus all \
  -e Coordinator__Url=http://hub:8080 \
  -e Coordinator__EnrollmentSecret="$ENROLL" \
  -e Node__Vram__BudgetMiB=24576 \
  -v inferhub-diffusion:/data \
  ghcr.io/dev-art-solutions/inferhub-node:diffusion
```

It comes up in seconds and declares **nothing**. That is correct: weights are fetched on a background
thread and a recipe is offered only once it is proven loadable, so the fleet never routes at a model
that is not there. Watch it fill in:

```
[diffusion] device: cuda (NVIDIA GeForce RTX 3090 Ti), 23285 MiB free of 24563 MiB
[diffusion] offering recipes: none (editing: none) (fetching: sd15, sdxl)
[diffusion] 'sd15' is ready; offering recipes: sd15 (editing: sd15)
[diffusion] 'sdxl' is ready; offering recipes: sd15, sdxl (editing: sd15, sdxl)
```

**2. A picture**, through the API your app already calls — the hub routes `image` to this box and
`chat` to whatever else you have:

```bash
curl http://hub:5080/v1/images/generations -H "Authorization: Bearer $CLIENT_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"model":"sdxl","prompt":"a lighthouse in a storm, oil painting","size":"1024x1024"}' \
  | jq -r '.data[0].b64_json' | base64 -d > out.png
```

**3. A slow one, as a job.** A 50-step render is not a request. Submit it, watch the steps, and
cancel it if you change your mind — the worker stays warm either way:

```bash
ID=$(curl -sS http://hub:5080/api/images/jobs -H "Authorization: Bearer $CLIENT_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"model":"qwen-360","prompt":"a mountain monastery courtyard at golden hour","size":"2048x1024"}' | jq -r .id)

curl -N http://hub:5080/api/images/jobs/$ID/events -H "Authorization: Bearer $CLIENT_KEY"
curl -sS http://hub:5080/api/images/jobs/$ID/content/0 -H "Authorization: Bearer $CLIENT_KEY" -o pano.png
```

**4. Look around it.** `/console.html` → **360° viewer**: paste the job id. It picks its renderer from
the projection the worker *declared*, not from the aspect ratio.

**5. Change it.** A mask whose transparent pixels are the region to edit:

```bash
curl http://hub:5080/v1/images/edits -H "Authorization: Bearer $CLIENT_KEY" \
  -F model=sdxl -F image=@room.png -F mask=@mask.png \
  -F prompt="a tall window with morning light" \
  -H 'X-InferHub-Image-Strength: 0.75' | jq -r '.data[0].b64_json' | base64 -d > edited.png
```

**6. Operate it from one page.** `/console.html` → **Images**: live jobs with a step bar and a cancel
button, every recipe on the fleet with **why** it is or is not offered, and the card's arithmetic —
budget, reserve, what is resident, what the worker actually measured.

That last one is the part worth clicking before you need it. A recipe whose licence you have not
accepted, or one too big for the budget you declared, is **not offered** — which is the right routing
behaviour and, without this panel, indistinguishable from a model nobody installed.

Here is that table on a box sharing its card with a chat container, so the reserve is 8192 rather
than the 2048 the dedicated run above uses:

| Recipe | Offered for | Why not |
|---|---|---|
| `sdxl` | generate, edit | — |
| `sd15` | generate, edit | — |
| `sdxl-turbo` | — | licence `sai-nc-community` is not permissive and is not in `Tools:Image:AcceptedLicenses` |
| `qwen-image` | — | wants 19000 MiB; `BudgetMiB: 24576` minus `ReserveMiB: 8192` leaves 16384 |

On the dedicated box above — 24576 with the default 2048 held back — **every recipe in the catalogue
fits**, and the only row that would say anything is `sdxl-turbo`'s licence.

**Nothing about it is a gallery.** Thumbnails in that panel live in your browser tab and vanish on
reload; the hub drops a result on delivery or after five minutes, whichever comes first. There is no
history endpoint and there is not going to be one — that is the same refusal as "no URL in the
response", one layer up.

### The image series

| Series | Labels | Present when |
|---|---|---|
| `inferhub_image_queue_depth`, `inferhub_image_jobs_active`, `inferhub_image_retained_bytes` | — | **always, at zero** — a hub with a queue and nothing in it is saying something |
| `inferhub_image_jobs_total` | `recipe`, `media`, `outcome` | a recipe has finished at least one job |
| `inferhub_image_job_seconds` (histogram) | `recipe`, `media` | ditto — buckets at 1/5/15/60/300s, from **submission**, so queue time counts |
| `inferhub_image_megapixel_steps_total` | `kind`, `model` | work has been metered |
| `inferhub_image_recipe` | `node`, `recipe`, `media`, `reason` | a node reports recipes of either medium |
| `inferhub_node_vram_budget_mib`, `_reserve_mib`, `_resident_mib` | `node` | **a budget is declared** |
| `inferhub_node_vram_measured_mib` | `node` | the worker reported a reading |

`inferhub_image_recipe{reason="unlicensed"}` and `{reason="over-budget"}` are the two to alert on:
both mean a model you configured is not being served and nothing else in the fleet will tell you.

**`media` is a label rather than a second family of series (v3.27).** These counters have included
video since v3.25 with nothing to separate it; a four-minute clip and a nine-second picture in one
histogram make both unreadable. Existing queries keep working and now sum both media, which is the
honest arithmetic — add `media="image"` or `media="video"` to split them. `inferhub_image_recipe`
gained the same label in the release that started reporting video recipes at all: before it, a clip
model refused for its licence or the card was simply missing from the hub's view.

**A node with no declared VRAM budget emits no VRAM series at all** — not a zero. Undeclared is not
"this box has no card"; it means nobody set `Node:Vram:BudgetMiB` and there is no gate on that box.

## OpenAI-compatible API

Everything else in this ecosystem speaks the OpenAI wire format and exposes exactly one knob
for pointing somewhere new: a base URL. Set it to your coordinator's `/v1`.

| Endpoint | Notes |
|---|---|
| `POST /v1/chat/completions` | Blocking and SSE streaming. Maps to the `chat` job kind. |
| `POST /v1/completions` | Legacy text completion. Maps to `generate`. |
| `POST /v1/embeddings` | `float` and `base64` encodings (the Python SDK asks for base64 by default). |
| `GET /v1/models`, `GET /v1/models/{id}` | The models your nodes advertise. |

```python
from openai import OpenAI

client = OpenAI(base_url="http://your-coordinator:5080/v1", api_key="YOUR_API_KEY")

stream = client.chat.completions.create(
    model="llama3",
    messages=[{"role": "user", "content": "Explain NAT traversal in two sentences."}],
    stream=True,
)
for chunk in stream:
    print(chunk.choices[0].delta.content or "", end="")
```

Retrieval comes along for free — OpenAI clients let you set default headers, so a grounded
answer over your own collection is a two-line change to an existing app:

```python
client = OpenAI(
    base_url="http://your-coordinator:5080/v1",
    api_key="YOUR_API_KEY",
    default_headers={"X-InferHub-Retrieve": "my-collection"},
)
```

### Vision (v2.11+)

Send an image the way the OpenAI SDK does and it reaches whichever GPU in the fleet is holding
a vision model (`llava`, `llama3.2-vision`, `qwen2-vl`, `moondream`, …):

```python
client.chat.completions.create(
    model="llava",
    messages=[{"role": "user", "content": [
        {"type": "text", "text": "What is in this image?"},
        {"type": "image_url", "image_url": {"url": f"data:image/png;base64,{b64}"}},
    ]}],
)
```

**The image must be inlined as a `data:` URL.** A remote `http(s)` image URL is rejected with a
`400` that says why, and that is deliberate: fetching a caller-supplied URL would make the
coordinator issue outbound requests to arbitrary hosts (an SSRF surface) and would pull
third-party bytes through a hop whose whole design is to retain nothing. Every OpenAI SDK can
inline a file in one line; the coordinator is not going to be a fetcher.

Images pass through in flight, exactly like text — nothing is stored, nothing is logged, and
usage stays counts-only (an image contributes to the prompt tokens the node itself reports; we
do not measure pixels). Vision works through an OpenAI-backed node too (vLLM, LM Studio, a
hosted provider): the image is re-emitted as a data URL on the way upstream, with its media type
sniffed from the bytes rather than guessed.

A text-only model handed an image will refuse at the node, and that refusal is forwarded as-is —
there is no capability registry here, because Ollama is the source of truth for what a model
accepts.

**Where the translation is lossy — stated plainly rather than papered over:**

- `n > 1` is **rejected** with a `400`, not quietly served once.
- Tool calls are mapped in **both blocking and streaming** modes. A streamed call arrives as
  one `delta.tool_calls` frame with `index: 0` (Ollama emits the whole call at once, not
  incrementally — we do not fabricate OpenAI-style argument-fragment streaming it never
  produced), and the terminal frame resolves `finish_reason: tool_calls`. The full loop —
  streamed call → tool result → grounded answer — works with the OpenAI SDK's string-form
  arguments.
- `logprobs`, `logit_bias` and `user` are **accepted and ignored** (logged at debug).
- Audio and video content parts are **rejected**, not silently dropped — a model should
  never answer confidently about something it was never sent.

Errors on `/v1/*` use the OpenAI envelope (`{"error": {"message", "type", "param", "code"}}`),
because an SDK reads `error.message` and would otherwise surface a useless "unknown error".

## Anthropic-compatible API (v3.129)

The coordinator answers Anthropic's Messages API. Anything that speaks it — the Anthropic SDKs, Claude Code,
an agent framework with an Anthropic provider — needs a base URL and a model name your nodes hold.

| Endpoint | Notes |
|---|---|
| `POST /v1/messages` | Blocking and streaming (Anthropic's named SSE events). Maps to the `chat` job kind. |
| `GET /v1/models` | Anthropic's list shape when the request carries `anthropic-version`; OpenAI's otherwise. |
| `POST /v1/messages/count_tokens` | **501.** This server has no tokenizer for the models it serves; the counts of a request are in the `usage` of its answer. |

```python
import anthropic

client = anthropic.Anthropic(base_url="http://hub.example:5080", api_key="your-inferhub-key")

message = client.messages.create(
    model="qwen3.8",
    max_tokens=1024,
    messages=[{"role": "user", "content": "Why is the sky blue?"}],
)
print(message.content[0].text)
```

Claude Code, pointed at a fleet:

```bash
export ANTHROPIC_BASE_URL=http://hub.example:5080
export ANTHROPIC_AUTH_TOKEN=your-inferhub-key
export ANTHROPIC_DEFAULT_HAIKU_MODEL=qwen3.8     # the small model it asks for titles
claude --model qwen3.8
```

The key goes in `x-api-key`, as Anthropic's SDKs send it, or in `Authorization: Bearer`. It is the same client
key, with the same limits: a request is admitted, routed, queued, failed over and metered exactly as a chat is,
because by the time it leaves the edge it *is* one. `X-InferHub-Retrieve`, `X-InferHub-Provider` and
`X-InferHub-Conversation` work as they do on the other two dialects.

What is translated:

- **`system`**, as a string or as blocks; **`max_tokens`** (required, as on the real API) becomes the answer's
  limit, and an answer cut by it says `stop_reason: "max_tokens"`; `temperature`, `top_p`, `top_k`,
  `stop_sequences`.
- **Tools.** `tools` with an `input_schema`, `tool_use` blocks in the answer, `tool_result` blocks in the next
  request. In a stream a call arrives whole: one `tool_use` block and one `input_json_delta`.
- **Images**, as base64. A remote URL is a 400: the coordinator does not fetch a caller's URLs.
- **Thinking.** With `thinking: {"type": "enabled"}` or `"adaptive"`, a model's reasoning comes back as
  `thinking` blocks. Without it the reasoning is dropped. The field never switches a model's thinking on.
- **Structured output.** `output_config.format` with a JSON schema becomes the model's output format.
- **Errors**, in Anthropic's envelope with the type its SDKs read: `invalid_request_error`,
  `authentication_error`, `not_found_error`, `rate_limit_error` (with `Retry-After`), `overloaded_error`,
  `api_error`. A stream that fails after its first byte ends in an `error` event.

What is not there, and says so:

- **Server tools** (web search, code execution) run at Anthropic. A request naming one is a 400.
- **`tool_choice`** is passed to the engine. Ollama does not enforce it; `{"type": "none"}` does work, because the
  tools are withheld.
- **Prompt caching, batches and files.** `cache_control` is accepted and ignored. For a file of requests use the
  [Batch API](#a-file-of-requests-in-a-file-of-answers-out-v3122).
- **A context the model does not have.** Claude Code's own prompt is about 30 000 tokens before your first word.
  Serve it a model with the context for that.

`inferhub_anthropic_requests_total` on `/metrics` counts the requests that arrived in this dialect. A
[solo node](#solo-mode--just-the-node-v35) answers the same routes.

**Also in v3.129, for every dialect:** the node's Ollama client is OllamaClient 2.2.0. With 2.0.1 an answer cut by
its token limit reached the client as one that finished — `finish_reason: "stop"` on `/v1/chat/completions` where
Ollama had said `length`.

## OpenAI's Responses API (v3.130)

The coordinator also answers `POST /v1/responses`, the newer of OpenAI's two chat APIs. Anything that speaks
it — the OpenAI SDKs' `responses.create`, Codex CLI, an agent framework on the Responses API — needs a base URL
ending in `/v1` and a model name your nodes hold.

| Endpoint | Notes |
|---|---|
| `POST /v1/responses` | Blocking and streaming (the API's typed SSE events). Maps to the `chat` job kind. |
| `POST /v1/responses/input_tokens` | **501.** No tokenizer here; the counts of a request are in the `usage` of its response. |
| `GET`/`DELETE /v1/responses/{id}`, `…/input_items`, `…/cancel` | **404.** Nothing is kept, so there is nothing to fetch. |

```python
from openai import OpenAI

client = OpenAI(base_url="http://hub.example:5080/v1", api_key="your-inferhub-key")

response = client.responses.create(
    model="qwen3.8",
    instructions="Answer in one sentence.",
    input="Why is the sky blue?",
)
print(response.output_text)
```

Codex CLI, pointed at a fleet, in `~/.codex/config.toml` (with the key in `INFERHUB_KEY`):

```toml
model = "qwen3.8"
model_provider = "inferhub"

[model_providers.inferhub]
name = "InferHub"
base_url = "http://hub.example:5080/v1"
env_key = "INFERHUB_KEY"
wire_api = "responses"
```

A request is admitted, routed, queued, failed over and metered exactly as a chat is, with the same client key and
limits. `X-InferHub-Retrieve`, `X-InferHub-Provider` and `X-InferHub-Conversation` work here too.

What is translated:

- **`input`** as a string or as items: messages (text and base64 images), `function_call` and
  `function_call_output`. **`instructions`**, **`max_output_tokens`** (an answer cut by it is `status: "incomplete"`
  with `incomplete_details.reason: "max_output_tokens"`), `temperature`, `top_p`.
- **Tools.** `function` tools, and `namespace` tools, whose functions the model sees by their own names; a call to one
  comes back with its `namespace`. `tool_choice` is passed on.
- **Streams**: `response.created`, `response.in_progress`, the output items with their deltas, then
  `response.completed`, `response.incomplete` or, when it fails after the first byte, `response.failed`. Every event
  has its `sequence_number`. There is no `[DONE]`; this API has none.
- **Thinking.** A model's reasoning comes back as a `reasoning` item of `reasoning_text`.
  `reasoning.effort` switches nothing on.
- **Structured output.** `text.format` with a JSON schema, or `json_object`.

What is not there, and says so:

- **Nothing is kept.** Every response says `store: false`. `previous_response_id`, `conversation` and
  `item_reference` are a 400; send the whole conversation as input items, as Codex does. `background: true` is a 400
  naming [text jobs](#a-long-answer-as-a-job-you-can-follow-v3103).
- **Hosted tools** (web search, file search, code interpreter, image generation, remote MCP) run at OpenAI. Offered,
  they are withheld from the model and named in the `X-InferHub-Tools-Withheld` response header; demanded by
  `tool_choice`, the request is a 400. Codex offers `web_search` on every request, which is why this is not a refusal.
- **Tools in the client's own grammar** (`custom`, `local_shell`, `shell`, `apply_patch`, computer use) are a 400:
  the engine has no field for them.
- **`tool_choice: "required"`** is not enforced by Ollama.

The requests count in `inferhub_openai_requests_total`. A [solo node](#solo-mode--just-the-node-v35) answers the same
routes.

## Google's Gemini API (v3.131)

The coordinator also answers Google's Gemini API — the `google-genai` SDKs, the Gemini CLI, LangChain's Google
integration. Point them at the hub's root URL and use a model name your nodes hold. Both path versions are served:
the Gemini CLI calls `/v1beta`, and `google-genai` 3.x calls `/v1`.

| Endpoint | Notes |
|---|---|
| `POST /v1beta/models/{model}:generateContent` | Blocking. Also under `/v1/models/…`. Maps to the `chat` job kind. |
| `POST …/models/{model}:streamGenerateContent` | Streaming: server-sent events with `?alt=sse` (what every SDK sends), one JSON array without it. |
| `POST …/models/{model}:embedContent`, `:batchEmbedContents` | Through the same admission as `/v1/embeddings`. |
| `GET /v1beta/models`, `GET /v1beta/models/{model}` | The fleet's models with the methods each answers. `GET /v1/models` answers in this shape when the request carries `x-goog-api-key`. |
| `POST …/models/{model}:countTokens` | **501.** No tokenizer here; the counts of a request are in the `usageMetadata` of its answer. |

The key goes in `x-goog-api-key` (or `Authorization: Bearer`). **A key in the URL (`?key=`) is not read**: it would
land in every proxy's access log.

```python
from google import genai
from google.genai import types

client = genai.Client(api_key="your-inferhub-key",
                      http_options=types.HttpOptions(base_url="http://hub.example:5080"))

response = client.models.generate_content(model="qwen3.8", contents="Why is the sky blue?")
print(response.text)
```

The Gemini CLI, pointed at a fleet (and `"security": {"auth": {"selectedType": "gemini-api-key"}}` in its settings):

```bash
GOOGLE_GEMINI_BASE_URL=http://hub.example:5080 GEMINI_API_KEY=your-inferhub-key gemini -m qwen3.8
```

A request is admitted, routed, queued, failed over and metered exactly as a chat is, with the same client key and
limits. `X-InferHub-Retrieve`, `X-InferHub-Provider` and `X-InferHub-Conversation` work here too. In an
active-active cluster a member passes a Gemini request on by the model in its path.

What is translated:

- **`contents`** with `user` and `model` turns: text, pictures as `inlineData`, `functionCall` and
  `functionResponse`. **`systemInstruction`**. Fields are read in either spelling, `mimeType` or `mime_type`, as
  Google's own endpoint reads them.
- **`generationConfig`**: `temperature`, `topP`, `topK`, `seed`, `maxOutputTokens` (an answer cut by it ends in
  `finishReason: "MAX_TOKENS"`), `stopSequences`, the two penalties, and structured output — `responseSchema`
  (OpenAPI's `"type": "OBJECT"` is converted), `responseJsonSchema`, or `responseMimeType: "application/json"`.
- **Functions.** `functionDeclarations` with `parameters` or `parametersJsonSchema`; `toolConfig.functionCallingConfig`
  `AUTO`, `ANY` (with `allowedFunctionNames`) and `NONE`. Automatic function calling in the SDK works.
- **Thinking.** With `thinkingConfig.includeThoughts`, a model's reasoning comes back as parts with `thought: true`.
  The budget switches nothing on.

What is not there, and says so:

- **Nothing is kept.** `cachedContent` and `fileData` parts (the Files API) are a 400; send pictures inline.
- **Hosted tools** (`googleSearch`, `codeExecution`, `urlContext` and the rest) run at Google. Offered, they are
  withheld from the model and named in the `X-InferHub-Tools-Withheld` response header.
- **One candidate, text out.** `candidateCount` above 1, audio or image `responseModalities` and `responseLogprobs`
  are a 400. `safetySettings` is read past: no filter runs here.
- **`outputDimensionality`** on an embedding is a 400: a vector cut short is only right for a model trained for it.
- **Vertex AI paths** (`projects/…/locations/…`) are not served.

The requests count in `inferhub_gemini_requests_total`. A [solo node](#solo-mode--just-the-node-v35) answers the same
routes.

## Model aliases (v3.132)

Claude Code asks for `claude-sonnet-…`, the Gemini CLI for `gemini-…`. Write which of your models answers such a name,
in the coordinator's `appsettings.json`, or in a [solo node's](#solo-mode--just-the-node-v35):

```json
"Models": {
  "Aliases": [
    { "Name": "smart",    "Models": [ "qwen3.8:latest", "llama3.1:8b" ] },
    { "Name": "claude-*", "Models": [ "qwen3.8:latest" ] }
  ]
}
```

As environment variables: `Models__Aliases__0__Name=smart`, `Models__Aliases__0__Models__0=qwen3.8:latest`.

- **`Name`** is exact, or ends in `*`. An exact name wins over a pattern, and a longer pattern over a shorter one. A
  name that really is a model is always that model.
- **`Models`**, first choice first. The next is used only when nobody can serve the one before it; a busy model is
  waited for as always, and an answer that has begun is never moved. **An embedding uses the first only**: vectors
  from two models cannot be compared.
- A **cloud provider's** model may be listed if that provider already maps it. Nothing goes to a cloud otherwise.
- The answer carries the name that was asked for, and the **`X-InferHub-Model`** header says which model gave it.
- **Limits and usage are the real model's.** `AllowedModels` names models, not aliases.
- Since v3.146 `qwen3.8` and `qwen3.8:latest` are the same model here too.
- It covers chat and completions in every dialect, embeddings, text jobs, batches and the MCP tools. Image, audio,
  video and rerank models, Brio and a collection's embedding model keep their own names.
- The file is read again when it changes; a section that is wrong stops the start and says which key. Members of a
  cluster each need the section.

The console shows each alias and what answers it now (`GET /api/admin/model-aliases`), and exact names are in the
model lists.

**Coding tools.** With `claude-*` and `gemini-*` written down, Claude Code and the Gemini CLI run with no model set.
**Codex is different:** for an OpenAI model name it sends its tools in a grammar Ollama has no field for, and gets a
400. Give it an alias OpenAI does not have, `model = "smart"` in its `config.toml`.

## colibri — a model bigger than your RAM (v3.58)

[colibri](https://github.com/JustVugg/colibri) (Apache-2.0) runs Mixture-of-Experts models that do
not fit in memory: the dense part stays in RAM and the routed experts are streamed from disk as the
router asks for them. A 7B OLMoE runs in 8 GB; a 744B GLM-5.2 runs in ~25 GB of RAM from a 372 GB
directory on an NVMe. No GPU needed — a card only makes it faster. v3.58 makes it a node backend:

```bash
# convert a model once with colibri's own tools, then:
docker run -d --name inferhub-colibri \
  -e LocalApi__Enabled=true -e Coordinator__Enabled=false -e LocalApi__ApiKeys__0=your-key \
  -e Colibri__Serve__ModelId=olmoe \
  -v /nvme/olmoe:/models/colibri \
  -p 5081:8080 ghcr.io/dev-art-solutions/inferhub-node:colibri
```

The node launches `coli serve` on loopback inside the container, relaunches it if it exits, watches
its `/health`, and reports the model to the hub when it is up. Or drive an engine you started
yourself: `Backend:Type=colibri` and `Upstream:BaseUrl` (default `http://127.0.0.1:8000/v1`).

What is different from pointing `Backend:Type=openai` at it — each one measured against a real engine:

- **It declares `chat`, and since v3.59 `score` — never `embed`.** colibri has no embeddings endpoint,
  so the hub refuses an embedding request before the hop instead of routing it to a box that will
  fail it. `score` is [Brio](#brio--a-closed-question-answered-with-a-distribution-v359).
- **It declares its KV slots as its concurrency.** The engine runs one generation per slot. Twelve
  parallel requests sent straight at it got seven answers and five dropped connections; through a
  node the hub queues them and all of them answer.
- **Every request body carries a `Content-Length`.** The gateway is Python's `http.server` and answers
  a chunked body with a 400 — which is every request a generic OpenAI client sends.
- **`Colibri:KvSlots` > 1 pins each conversation to a slot** by a hash of its opening, so the engine can
  reuse its KV prefix. Since colibri 2.0 every text engine accepts up to 16 slots (with v1.12.1 only
  the GLM-5.2/5.3 engines did). The default is one slot.
- **`COLI_DEBUG` is not passed to the engine**: it tees prompts to stderr, and the node logs that
  stream. Every other `COLI_*` variable passes through.

**The model directory must be readable and writable by uid 1654**: colibri writes its learned expert
usage and KV files beside the weights, and its converter, run as root, writes the shards `0600`
(`chown -R 1654:1654 /nvme/olmoe`). Expect CPU speeds: on a 32-core box OLMoE answered at ~26
tokens/s, and a 3 300-token prompt took about a minute to prefill.

**Also in v3.58, for every backend:** a streamed request on the OpenAI surface (`/v1/chat/completions`,
`/v1/completions`) that the backend refuses now answers **502 with the backend's sentence** — before
v3.58 it answered 200 and an empty `finish_reason: "stop"`, which reads as an empty answer. A refusal
after the first token arrives as an `error` event, which the OpenAI SDKs raise on.

## Brio — a closed question answered with a distribution (v3.59)

> **colibri 2.0 removed `/v1/brio`.** Its one decision API is now System One — see
> [`/v1/systemone`](#colibri-and-strata-told-their-limits-colibri-20-and-strata-022-v375) (v3.75). `/v1/brio` below
> still works against a colibri 1.12 engine; against 2.0 it answers a 404 that says where to go.

colibri has a second way to ask a model something: **Brio**. Instead of generating, the engine reads
the log-probability of each answer you allow and normalises over those answers alone. You get every
option's probability and an entropy — "the model does not know" is a number, not a confident
sentence. v3.59 puts it on the fleet, at the route colibri's own clients already call:

```http
POST /v1/brio
Authorization: Bearer your-key

{"model": "olmoe",
 "state": "The pull request removes the retry loop around the file upload and adds no test.",
 "question": "What should the reviewer do?",
 "options": ["merge", "request changes", "close"]}
```

```jsonc
// a real answer from OLMoE int8 through a hub and a colibri node, on a CPU
{"object": "brio.choice", "answer": "request changes", "entropy": 0.394847,
 "choices": [{"option": "request changes", "p": 0.8817, ...}, {"option": "merge", "p": 0.0851, ...},
             {"option": "close", "p": 0.0332, ...}],
 "usage": {"prompt_tokens": 32, "completion_tokens": 0, "read_tokens": 4, "total_tokens": 36}}
```

Three forms, exactly one per request — colibri's own ([docs/brio.md](https://github.com/JustVugg/colibri)):
`options` (one question), `questions` (many questions over one `state`, which is read once) and
`schema` (`{"field": ["allowed", "values"]}` → a JSON object filled field by field; it cannot come out
malformed, because the model never writes it). The body is passed to the engine untouched, and its
own refusals come back as a 400 in its own words.

- **Routing.** A colibri node declares a capability called `score` beside `chat`; any other node does
  not, and the hub answers a Brio request it cannot place with a **503 naming `score`** (an unknown
  model is still the 404). `Node:Capabilities:Disabled: ["score"]` switches it off on one box. The
  same route works on a solo colibri node, and `/api/tools/score` reaches it generically.
- **Metering.** Brio generates nothing, so the usage row (kind `score`) carries everything the engine
  read — the shared prefix plus every option token — as prompt tokens, against the same token quota
  as chat. A refused or failed request is not billed.
- **Slots.** The node adds nothing to the body: colibri pins a Brio request to a KV slot by hashing
  its `state` itself, so many questions about one document land on one slot.
- **Privacy.** Nothing logs the `state`, a question or an option, on either host — the log line
  carries the model, the form, the count and the tokens.

## Several engines on one node — ollama, llama.cpp and colibri (v3.60)

Until v3.59 a node ran exactly one backend. From v3.60 it can run **several at once**, by name, and the
coordinator decides which of them are running:

```jsonc
// the node's appsettings.json (or Backend__Engines__qwen__Type=llamacpp … in the environment)
"Backend": {
  "Engines": {
    "ollama":  { "Type": "ollama" },
    "qwen":    { "Type": "llamacpp",
                 "Serve": { "Executable": "/opt/llama/llama-server",
                            "Model": "/models/qwen2.5-7b-instruct.Q4_K_M.gguf", "Port": 8080 } },
    "nomic":   { "Type": "llamacpp", "Embeddings": true, "Autostart": false,
                 "Serve": { "Executable": "/opt/llama/llama-server",
                            "Model": "/models/nomic-embed-text.gguf", "Port": 8081 } },
    "colibri": { "Type": "colibri", "Autostart": false }
  }
}
```

- **One node, one hub entry, every engine's models.** Each request goes to the engine that reported
  its model — `qwen2.5:0.5b` to Ollama, `qwen2.5-7b-instruct.Q4_K_M` to `llama-server`, `olmoe` to
  colibri — and each model is declared under its own engine's capabilities: a colibri model `chat` +
  `score`, an embedding `llama-server` only `embed`. Clients change nothing.
- **The node launches `llama-server`** when `Serve:Model` names a GGUF (loopback, `--alias` = the file
  name, relaunched if it exits) and colibri through `Colibri:Serve:Model`, as in v3.58. An engine with a
  `BaseUrl` instead is one already running beside the node.
- **The coordinator starts and stops them.** `POST /api/admin/nodes/{id}/backends/{name}/start` and
  `…/stop`, or the **Engines** panel on `/console.html`. A stop withdraws the engine's models from routing
  at once, lets in-flight requests finish (`Backend:StopDrain`, 30 s), then kills a launched process —
  or unloads, from Ollama, only the models this node loaded. It is written to the node's profile, so a
  stopped engine stays stopped across a reboot of either side.
- **The node's list is the ceiling.** The hub can start an engine the box lists with `Autostart: false`
  and stop any of them; it cannot add one, name a binary, a model path or a port. A name the box does
  not list is refused on the node, whatever the hub sent.
- **Each engine says what it is doing** on `/api/status` (`engines`: `running`, `starting`, `stopped`,
  `unreachable`, `failed` and why). One engine down withdraws only its own models.

Rules: at most one `ollama` and one `colibri` engine (each is its own section); a prompt-logging flag
(`-v`, `--verbose`) in a `llama-server`'s arguments is refused at startup; `Backend:Type` beside
`Engines` may only be the default `ollama` (on the `:colibri` image, set `Backend__Type=`). A node
without `Engines` is exactly the single-backend node it was.

## All of llama.cpp — a router, models from Hugging Face, its own routes (v3.61)

v3.60 launched one `llama-server` per GGUF: one model, fixed at launch, chat or embeddings. From v3.61 a
`llamacpp` engine can be **llama.cpp's router** — one process over a directory of GGUFs, each loaded on
first use — and the hub manages its models the way it manages Ollama's:

```jsonc
"Backend": {
  "Engines": {
    "ollama": { "Type": "ollama" },
    "gguf":   { "Type": "llamacpp",
                "Serve": { "Executable": "/opt/llama/llama-server",
                           "ModelsDir": "/models",          // every .gguf here is a model, by file name
                           "MaxLoaded": 2,                  // at most two in memory, least recently used goes
                           "Presets": {
                             "nomic":       { "Model": "/models/nomic-embed-text.gguf", "Embeddings": true },
                             "jina-rerank": { "HfRepo": "gpustack/jina-reranker-v1-tiny-en-GGUF:Q8_0", "Reranking": true },
                             "qwen-long":   { "Model": "/models/qwen2.5-7b.gguf", "Settings": { "ctx-size": "32768" } }
                           } } }
  }
}
```

- **Models load when they are asked for.** A chat for `qwen2.5-7b` loads it; past `MaxLoaded` the least
  recently used one is unloaded. A sub-directory holding a model and its `mmproj` is one vision model.
- **Pull from Hugging Face through the hub.** `POST /api/admin/nodes/{id}/models/bartowski%2FSmolLM2-135M-Instruct-GGUF%3AQ4_K_M/pull?engine=gguf`
  — llama.cpp downloads it, the node reports it the moment it is done, and it is routable. Then
  `…/warm`, **`…/unload`** (new, Ollama too) and `DELETE` (downloaded repos only — a file in
  `ModelsDir` is the box's to remove). `?engine=` is needed only when another engine on the node (Ollama)
  can pull too, and the node refuses a guess naming both. The console has the field and the button.
- **llama.cpp's own routes reach clients**: `POST /v1/llamacpp/completion` (with a GBNF `grammar`),
  `/infill` (for editor plugins), `/tokenize`, `/detokenize`, `/apply-template`, `/embedding`, and
  `GET /v1/llamacpp/props?model=`. The body goes through untouched and the engine's errors keep their
  words; no streaming (use `/v1/completions`), no `/slots` (it holds prompts). Billed in tokens.
- **`POST /v1/rerank`** — Jina/Cohere shape (`query`, `documents`, `top_n`, `return_documents`), answered
  by a llama.cpp reranker or the cross-encoder tool, so `Retrieval:RerankModel` can name either.
- **Ollama's sampler options reach llama.cpp**: `top_k`, `min_p`, `typical_p`, `repeat_penalty`,
  `repeat_last_n`, `mirostat*`, `num_keep`.

A preset says what its model is for (`Embeddings`, `Reranking`); everything else chats. An already
running router is `"BaseUrl": "http://host:8080/v1", "Router": true`. A v3.60 config is unchanged.

## Many colibri models on one node — loaded on request, freed when idle, picked from the hub (v3.62)

`coli serve` holds one model. Since v3.62 a colibri node holds a **catalogue**: point
`Colibri:Serve:ModelsDir` at a directory of converted models (each sub-directory with a `config.json`
is one, named after the directory) and every one of them is listed to the hub — loaded or not.

```bash
docker run -d --name inferhub-colibri   -e Coordinator__Url=http://hub:5080 -e Coordinator__EnrollmentSecret=...   -e Colibri__Serve__Model=   -e Colibri__Serve__ModelsDir=/models   -e Colibri__Serve__OnDemand=true   -v /nvme/colibri:/models   ghcr.io/dev-art-solutions/inferhub-node:colibri
# /nvme/colibri/olmoe, /nvme/colibri/qwen3-moe, /nvme/colibri/glm-5.2 → three routable models
```

- **A request loads its model.** The node launches one `coli serve` per loaded model (ports
  `Serve:Port` upward) and waits for it to answer. `Serve:MaxLoaded` (default **1**) is how many may be
  in RAM at once: when a different model is asked for, the least recently used one with nothing in
  flight is **stopped first**, then the new one starts — two models never share the box by accident.
- **On demand frees the RAM.** With `Serve:OnDemand=true` a model idle for `Serve:IdleUnload`
  (default 10 minutes) is stopped — the process, not a hint, so the memory really comes back.
- **The coordinator picks what stays loaded.** The console's **Colibri models** panel shows every model
  on every colibri node — `loaded`, `loading`, `unloaded` or `failed`, pinned or not, idle for how
  long — with **Load** / **Unload** per model and **On demand** / **Keep loaded** per node. They write
  the node's profile, so the choice survives a reboot of either side:

  ```
  POST /api/admin/nodes/{id}/colibri/models/{model}/load      # pin it; on a one-model node, a switch
  POST /api/admin/nodes/{id}/colibri/models/{model}/unload    # unpin it and stop it
  POST /api/admin/nodes/{id}/colibri/on-demand/enable|disable
  # or in a profile: "colibri": { "loaded": ["olmoe"], "onDemand": true }
  ```

  A pinned model is never evicted or idled out. The node is the ceiling: a name it does not have, or
  more pins than `MaxLoaded`, is refused by the node with the list of what it has.
- `Serve:Preload` names models loaded at boot (until a profile says otherwise); `Serve:Models`
  `{name: dir}` adds models outside `ModelsDir`; `Serve:LoadTimeout` (15 min) bounds a cold load.
  Warm and unload from **Model management** work too; a pull is refused — a colibri model is made with
  `coli convert`, not downloaded.
- Works the same as a colibri engine under [`Backend:Engines`](#several-engines-on-one-node--ollama-llamacpp-and-colibri-v360):
  stopping the engine stops every loaded model.

`Serve:Model` (one model, the v3.58 shape) still works unchanged; it cannot be set beside a catalogue,
which is why the example clears the image's default. A cold load of a large model takes minutes —
**Load** it from the console first, or raise `Dispatcher:Deadlines:chat` on the hub.

## Models from a Hugging Face link — downloaded once by the node, served by llama.cpp or colibri (v3.63)

Paste a Hugging Face link in the console (**Model management → Download to node**) or post it, and
the node fetches the model itself and keeps it:

```
POST /api/admin/nodes/{id}/huggingface   {"url": "https://huggingface.co/bartowski/SmolLM2-135M-Instruct-GGUF", "quant": "Q4_K_M"}
POST /api/admin/nodes/{id}/huggingface   {"url": "https://huggingface.co/allenai/OLMoE-1B-7B-0924-Instruct"}
```

```jsonc
"HuggingFace": { "Enabled": true },                       // off by default: the box reaches the internet only when you say so
"Backend": { "Engines": {
  "gguf":    { "Type": "llamacpp", "Serve": { "Executable": "/opt/llama/llama-server", "ModelsDir": "/models/gguf", "Port": 8090 } },
  "colibri": { "Type": "colibri" } } },
"Colibri": { "Serve": { "Model": "", "ModelsDir": "/models/colibri" } }
```

- **A GGUF goes to llama.cpp.** The node downloads it into the router's `ModelsDir` as its own
  directory (`/models/gguf/SmolLM2-135M-Instruct-Q4_K_M/`), resuming an interrupted download and
  checking each file's sha256, then restarts the router, which only reads its directory at launch.
  `quant` picks the file; a repo with several and no quant is refused with the list; a link to one
  `.gguf` takes that file; split files and an `mmproj` come along.
- **A safetensors checkpoint is converted for colibri.** colibri cannot read GGUF; it has its own format,
  made by `coli convert` from a Mixture-of-Experts checkpoint of a family it knows (OLMoE, Qwen MoE,
  GLM, DeepSeek, Kimi). The node runs it (one at a time — it can take a long time) and the result lands
  in the colibri catalogue under the repo's name. The `:colibri` image carries the converter (CPU torch).
- **Downloaded once.** A second pull of the same thing is "already downloaded"; the models are there
  after a restart. Progress — bytes for a GGUF, the converter's own lines for a checkpoint — is in the
  console's command feed.
- Gated or private repos: `HuggingFace__Token`. Several llama.cpp routers: `HuggingFace:LlamaCppEngine`.
  Delete: `DELETE /api/admin/nodes/{id}/models/{name}?engine=huggingface` — only what the node downloaded.

One file never feeds both engines: llama.cpp needs a GGUF, colibri its converted format. For the same
model on both, pull its GGUF repo *and* its checkpoint.

## Strata — a 125B model on one gaming GPU, its sizes picked and installed from the hub (v3.64)

[Strata](https://github.com/Niko1221/Strata) runs **Qwen3.8-Flash-Next** — 125 billion parameters,
24,576 experts — on one 12 GB+ NVIDIA or AMD card plus 32–64 GB of RAM: the busiest experts on the
card, all of them in RAM, a lookup table on the SSD. It comes in many sizes over several versions (21
installable from the hub since v3.75, Strata 0.2.2's Gyro, NVFP4 and Qwen3.6-35B-A3B among them), and
since v3.64 a node serves a Strata install the way it serves a colibri catalogue: **every installed
size is a model**, the one a request names is started, and the coordinator picks which stays loaded.

```jsonc
"Backend": { "Type": "strata" },              // or a Backend:Engines entry of Type "strata", beside ollama/llama.cpp
"Strata": { "Root": "/opt/strata" },          // a Strata checkout set up with its own installer
"HuggingFace": { "Enabled": true }            // only if the hub may install more sizes
```

- **Every size Strata's setup installed is listed** — `strata-iq2_xs`, `strata-coder-iq1_m`,
  `strata-unsloth-ud-iq4_xs`… (one `strata-*.json` config each, named by its file), loaded or not.
- **A request starts its model.** The node runs Strata's own `serve/server.py` for that config on a
  loopback port and waits until its `/health` says loaded (it maps 25–60 GB first; `Serve:LoadTimeout`
  is 20 minutes). `Serve:MaxLoaded` is **1** by default, so asking for another size is a switch: the
  first is stopped before the second loads. `Serve:OnDemand` stops an idle one to give the RAM back.
- **The coordinator picks.** The console's **Strata models** panel works like the colibri one —
  **Load** / **Unload**, **On demand** / **Keep loaded** — and writes the node's profile:

  ```
  POST /api/admin/nodes/{id}/strata/models/{model}/load|unload
  POST /api/admin/nodes/{id}/strata/on-demand/enable|disable
  # or in a profile: "strata": { "loaded": ["strata-coder-iq1_m"], "onDemand": true }
  ```

- **Installed from Hugging Face, through the hub.** With `HuggingFace:Enabled`, the panel offers every
  size Strata knows (**Install on node**), or post a name or a link to one of Strata's repos:

  ```
  POST /api/admin/nodes/{id}/strata/install   {"model": "strata-coder-iq1_m"}
  POST /api/admin/nodes/{id}/huggingface      {"url": "https://huggingface.co/ISTA-DASLab/Qwen3.8-Flash-Next-GSQ-RCO-GGUF", "quant": "IQ2_XS"}
  ```

  The node runs **Strata's own setup** (`setup.py --setup --yes --no-start`), which downloads the pinned
  files, checks them, resumes a cut download and prepares them for that box — 58–111 GB each, one
  install at a time, byte progress in the console's command feed. `Strata:DataDir` is where the files
  go; `Strata:Install:Arguments` passes setup flags such as `--kv q4_0` or `--low-ram on`.
- The config's own API key is used if it has one (`Strata__ApiKey` overrides it). `STRATA_DEBUG` is
  never passed to the server and `--api-monitor` is refused: no prompt reaches a log.
- `Strata:Serve:Engine=mock` runs Strata's own canned engine — no GPU, no weights — to check a node's
  wiring before a 70 GB download. Without `Root`, `Backend:Type=strata` is a Strata server somebody else
  runs, at `Upstream:BaseUrl` (Strata's default `http://127.0.0.1:8080/v1`).

### Pictures, per size (v3.65)

Strata reads pictures when a size is set up with its image encoder. Each model on the panel and in
`/api/status` says so (`"images": true`, a **pictures** chip), and a chat with an `image_url` part goes
to it like any other:

```
POST /api/admin/nodes/{id}/strata/install   {"model": "strata-coder-iq1_m", "vision": "yes"}
```

- `"vision": "yes"` (the encoder on the GPU), `"cpu"` or `"no"`; left out, the node's
  `Strata:Install:Vision` decides (default `no`). In the console: tick **with pictures** beside Install.
- **On a size already installed without pictures it adds them**: setup runs again for that size, skips
  everything that is there, and fetches only the ~0.9 GB encoder. The node passes the config's own
  context and KV choice back, so nothing else about the size changes. Not while that size is loaded —
  unload it first.
- **A picture sent to a size without the encoder is a 400 at once**, with the call that fixes it —
  not a 400 after the one-to-three-minute load (that would also have evicted the loaded size).

Measured (RTX 3090 Ti): pictures added to the installed Coder IQ1_M through the hub in about two
minutes; a 448×448 picture through the hub was described correctly in 15 s, and streamed with the
first byte in 40 ms.

Strata's Anthropic and Responses routes are not used — the hub has its own edges. Sizes are removed
with Strata's setup on the box — they share files, and only it knows which.

## A Windows node from one setup, kept current (v3.66)

`InferHub-Node-Setup-3.66.0-win-x64.exe`, attached to every release from v3.66, installs a node as the
**InferHubNode** Windows service and asks how to run it: join a coordinator (URL and enrollment secret) or
run solo (address and API key), the node's name, labels, job cap and VRAM budget, where Ollama answers,
which account runs the service — and how it should stay current. Its answers go to
`C:\ProgramData\InferHub\Node\node.settings.json` (SYSTEM and Administrators only — it holds the secret),
never into `Program Files`, so an update replaces every program file and keeps every setting.

| Updates | What happens |
|---|---|
| **Automatically** (`Update:Auto`) | the node finds a new release, waits for its running jobs (up to 30 min), and installs it itself |
| **When an admin says** (`Update:AllowFromHub`) | the console's **Versions & updates** panel shows it; **Update** installs it |
| **Report only** (`Update:Check`) | the panel shows it; you update on the box |
| **Never** | nothing is checked |

```
GET  /api/status → nodes[].update  {"current":"3.65.99","available":"3.66.0","state":"available","auto":false,"allowFromHub":true,"canApply":true}
POST /api/admin/nodes/{id}/update/check
POST /api/admin/nodes/{id}/update/apply   → 202; 409 with the node's own reason when it may not
```

On the box, whatever the answer: Start menu → *Check for InferHub Node updates*, or
`InferHub.Node.Service.exe update [--check] [--yes]`.

- **A release counts once its setup and `.sha256` are attached** — a workflow builds them minutes after the
  tag. The node downloads into `C:\ProgramData\InferHub\Node\updates`, checks the SHA-256, and runs the
  setup silently; the setup stops the service, replaces it and starts it again, **on failure too**. After
  the restart the panel says `updated 3.65.99 → 3.66.0`, or names the setup's log.
- **The checksum catches a broken download, not a hostile release** — it is published beside the setup. A
  node that updates itself runs what is published; choose *report only* if that is not a trust you extend.
- **Only a node installed by the setup and running as LocalSystem applies updates.** Under the virtual
  account, from a hand-copied build, or in Docker it reports the release and says why it cannot.
- **Silent**: `/VERYSILENT /Mode=mesh /CoordinatorUrl=… /EnrollmentSecret=… /NodeName=… /Updates=auto` —
  and a silent run with no parameters keeps every setting, which is how the node updates itself.

Measured on a Windows 11 box against a real hub: an admin's **Update** took a node from 3.65.99 to 3.66.0
in about 10 s, settings and identity kept; with *automatically* the node did it by itself a minute after
starting; a setup whose checksum did not match was deleted and never run, and the service kept serving.
Full runbook: [deploy/windows/README.md](deploy/windows/README.md).

## Hard limits per runtime — the node's ceiling, the hub's narrowing (v3.67)

A node can cap what each runtime it starts may use — **every process of that runtime together**:

```jsonc
"Node": {
  "ResourceLimits": {
    "Engines": {
      "llamacpp": { "CpuPercent": 50, "Cores": 8, "MemoryMiB": 16384 },
      "strata":   { "VramMiB": 20000, "Gpus": "0" },
      "ollama":   { "Gpus": "1" },
      "tools":    { "CpuPercent": 25, "Gpus": "none" }
    }
  }
}
```

The runtimes are `ollama`, `llamacpp`, `colibri`, `strata` and `tools` (any other name fails startup).
`CpuPercent` is a share of the whole machine, `Cores` the first N logical processors, `MemoryMiB` and
`VramMiB` are summed over the runtime's processes — three `llama-server`s share one `llamacpp` budget —
and `Gpus` is the list it may see (`"none"` for none).

**These are the ceiling.** A coordinator sees them, and may set lower ones of its own — in the console's
*Runtime limits* panel, with `PUT /api/admin/nodes/{id}/limits/{runtime}` (`{"cpuPercent": 30,
"vramMiB": 12000}`), or in a profile's `limits` block. It can never raise or clear the node's: a value
above it is a `409` naming the node's number, and a profile written around that is refused by the node
itself, which keeps its own value. In force is the smaller of the two, per field. `DELETE` takes the
hub's back.

**How each one is held is reported, never assumed** — in `/api/status` (`nodes[].limits`), in the
console, and on the node's own page:

| Limit | Windows | Linux |
|---|---|---|
| `cpuPercent` | Job Object hard cap | cgroup `cpu.max`, if this process may make one — otherwise reported as **not held** |
| `cores` | Job Object affinity | `sched_setaffinity`, every thread, re-applied each poll |
| `memoryMiB` | Job Object memory limit — an allocation past it fails | cgroup `memory.max`, otherwise watched and the runtime stopped above it |
| `vramMiB` | watched (`GPU Process Memory` counters) and stopped above it | watched (NVML) and stopped above it |
| `gpus` | `CUDA_/HIP_/ROCR_/GGML_VK_VISIBLE_DEVICES` at launch; a change restarts the runtime | same |

No operating system caps GPU memory, so VRAM is a watchdog: the runtime is stopped, its own supervisor
starts it again, and the node counts the breach with the numbers. A cgroup on Linux needs a writable
cgroup namespace in a container or `Delegate=yes` for a systemd service. Only processes **this node
starts** are held — an Ollama running as its own service, or somebody else's server, is not.

The node's own page, `/api/admin/engine-limits` (with `LocalApi:Enabled=true`, loopback only), shows
every runtime's ceiling, the hub's request, what is in force, how it is held and what it uses now, and
edits the ceiling: saved to `node.local.json` and in force within one `PollInterval`, no restart.

## Sign in with ChatGPT — your plan, on the coordinator and on a node (v3.68)

OpenAI lets an open-source, self-hosted app run requests on a user's **ChatGPT plan** through its
Responses API, after a browser sign-in — no API key. InferHub has it in two places, and they are two
separate things: **the coordinator** signs in as one account and serves it as a cloud provider, and
**a node** signs in as its own account (the same one or another) and serves it as a backend. Neither
ever sees the other's tokens, and neither ever falls back to a paid API key.

**On the coordinator**, it is a provider of `Type: chatgpt`:

```jsonc
"Providers": {
  "plan": {
    "Type": "chatgpt",
    "Policy": "only",
    "ModelMap": { "chatgpt": "@selected", "sol": "gpt-6.1-sol" }
  }
}
```

The map is still the consent. A value is the account's model slug, or `@selected` for the model you
pick in the console. Then, in the console: **Cloud providers → ChatGPT (Coordinator) → Continue with
ChatGPT**. The coordinator is usually on another machine, and a sign-in comes back to `127.0.0.1` —
which is *your* computer, not the server — so the console gives you a one-time pairing code and you
run the helper where your browser is:

```text
inferhub-signin --hub https://hub.example.com
Pairing code from the coordinator's console: ihp_…
Waiting for the browser on http://127.0.0.1:1234/auth/callback …
Signed in as you@example.com. Handing the session to the coordinator …
The coordinator's provider 'plan' is signed in and may use the ChatGPT plan.
```

`inferhub-signin` is attached to each release for Windows, Linux and macOS; a Windows node's
`InferHub.Node.Service.exe chatgpt pair --hub …` does the same. The helper signs in with the
*coordinator's* host id and a nonce the coordinator chose, exchanges the code itself and hands the
result over once, in a request body, over HTTPS. The code works once and expires in ten minutes. Port
1234 is preferred; if it is taken, another free port is used, and only the port ever changes.

**On a node**, it is `Backend:Type=chatgpt`, or one engine beside Ollama:

```jsonc
"Backend": { "Engines": { "ollama": { "Type": "ollama" }, "plan": { "Type": "chatgpt" } } }
```

Sign it in at the node itself — `InferHub.Node chatgpt login`, or `InferHub.Node.Service.exe chatgpt
login` for the Windows service, run as the user whose browser should open (a service never opens one).
The running node picks the session up with no restart, reports the account's models to the coordinator
by name, and runs them in solo mode or when the coordinator routes a job here. `chatgpt status`,
`chatgpt logout` and `chatgpt use --account <id>` do what they say; a solo node also has a page at
`/api/admin/chatgpt`.

**What it will and will not do.**

- **Signed in is not allowed.** Plan usage is the `chatgpt.tokens.use.direct` permission granted at
  sign-in. Without it the account is shown as signed in, and every request is a `403` naming the fix.
- **The status is the vendor's.** A plan usage limit is a `429` (and pauses that account for
  `ChatGpt:UsageLimitPauseSeconds`), a region or permission refusal a `403`, an ended session a `401`.
  The other provider types keep their `502`.
- **Ollama options are dropped.** The route refuses `temperature`, `top_p`, `num_predict` and the rest,
  so they are not sent. A request that declares **tools** is refused with a `400` rather than answered
  without them. Chat only — no embeddings.
- **No token leaves where it belongs.** Sessions are encrypted at rest (AES-GCM, key file beside them,
  owner-only) under `ChatGpt:DataDirectory` on the hub and `<Node:DataDirectory>/chatgpt` on a node. No
  token is in a URL, the console, `/api/status` or a log.
- **The `openai-compatible` provider and the node's `openai` backend, with an API key, are unchanged.**
  A `chatgpt` provider or engine with an `ApiKey` fails startup.

Whether a ChatGPT plan may be used through a self-hosted app — and from a remote server — is OpenAI's
to decide; the sign-in shows what was granted.

## Pictures, voices and transcripts from OpenAI and Google — with an API key (v3.69)

A box with no GPU can now answer `/v1/images/generations`, `/v1/images/edits`, `/v1/audio/speech` and
`/v1/audio/transcriptions` from a vendor, through the same routes, envelopes and usage units a GPU node's
workers use. It works in two places, each with its own keys: **a coordinator provider's `Media` map**, and
**a node's own `CloudMedia` section**.

**What a ChatGPT sign-in can do here: read pictures, not make them.** OpenAI's Sign in with ChatGPT lists
image generation, audio and transcription as unsupported, so those need an API key. A picture *in* a chat
is supported, and a `chatgpt` provider already passes an OpenAI `image_url` part (or an Ollama `images`
entry) through as an `input_image`.

**On the coordinator**, add `Media` to an `openai-compatible` or `gemini` provider. The local name is the
consent, exactly like `ModelMap`, and each name belongs to one provider per capability:

```jsonc
"Providers": {
  "openai": {
    "Type": "openai-compatible",
    "BaseUrl": "https://api.openai.com/v1",
    "Media": {
      "image":      { "gpt-image": "gpt-image-1.5" },
      "image-edit": { "gpt-image": "gpt-image-1.5" },
      "speak":      { "tts": "gpt-4o-mini-tts" },
      "transcribe": { "whisper": "whisper-1" }
    }
  },
  "google": {
    "Type": "gemini",
    "Media": {
      "image":      { "imagen": "imagen-4.0-generate-001", "nano-banana": "gemini-2.5-flash-image" },
      "image-edit": { "nano-banana": "gemini-2.5-flash-image" },
      "speak":      { "gemini-tts": "gemini-2.5-flash-preview-tts" },
      "transcribe": { "gemini-stt": "gemini-2.5-flash" }
    }
  }
}
```

Keys come from the environment (`Providers__openai__ApiKey`, `Providers__google__ApiKey`). The answer
carries `X-InferHub-Served-By: provider:<id>`. `Policy` decides node or vendor per name. Under `no-node`
(the default) the vendor serves a name only when no node declares it. Under `prefer` or `only` the vendor
goes first. **A failed vendor call is not retried on a node**, because the vendor may already have charged.

**On a node**, the same map goes under `CloudMedia:Providers` with `Type` `openai` or `gemini`, and the
node's own key (`CloudMedia__Providers__openai__ApiKey`). The node declares those names as tool
capabilities, so a hub routes to them like any tool and a profile can narrow them. Solo mode serves them
too. The hub never sends a node a key.

**What a vendor cannot do is refused before anything is sent**, with a 400 that says what works:

- a negative prompt
- panorama seam repair or reprojection
- a mask to Gemini, or a `luminance` mask to OpenAI
- a Gemini voice in anything but `wav`/`pcm` (it answers raw 24 kHz PCM), or with a `speed`
- a size that is not one of Gemini's aspect ratios
- `stream_format` on a cloud voice

`steps`, `guidance` and `seed` are answered without and listed in the response's `warnings`. Usage is
metered the same way: a cloud picture counts one step per megapixel, a voice counts characters, and a
transcript counts the seconds the vendor reports (whisper-1) or a WAV header's length, otherwise zero.
Uploads over `Tools:MaxAttachmentBytes` stream to nodes only. The vendors' own limits are 25 MB (OpenAI)
and 20 MB per inline request (Gemini).

## Video from Google — Veo and Gemini Omni, with an API key (v3.70)

`/v1/videos` and `/api/videos/*` now work on a box with no GPU. A `gemini` provider's `Media` map (or a node's
`CloudMedia` section) can name `video`, and the clip is queued, reports progress, and is fetched once from
`/content` exactly like a clip from a GPU node.

```jsonc
"Providers": {
  "google": {
    "Type": "gemini",
    "Media": {
      "video": { "veo": "veo-3.1-generate-preview", "veo-fast": "veo-3.1-fast-generate-preview", "omni": "gemini-omni-1.1-flash" }
    }
  }
}
```

```python
video = client.videos.create(model="veo", prompt="waves on black rocks at dusk", seconds="8", size="1280x720")
```

- **Veo** is a long-running job: the hub submits it, asks every ten seconds, and fetches the file when it is done.
  It renders **4, 6 or 8 seconds**, and 1080p only at 8.
- **Gemini Omni** answers in one call and chooses its own length; `seconds` becomes a warning, and the real length
  is read from the MP4's header.
- `size` is `1280x720`, `720x1280`, `1920x1080` or `1080x1920` (default `1280x720`). Anything else, a duration Veo
  does not render, or a `negative_prompt` fails the job with a 400 sentence **before the vendor is called**.
- The clip is fetched with your key **only from Google's own host**. Google's download redirects to storage; the
  redirect is followed without the key.
- A clip is never submitted twice. A cancel stops the polling; Veo has no cancel, so it may still be billed.
- Usage: `video_seconds`, and one megapixel-step per megapixel per second.

**There is no OpenAI video.** OpenAI shut Sora 2 and its Videos API down on 2026-09-24, so `video` on an OpenAI
provider fails startup and says so.

## Provider limits — the five-hour and weekly windows, rate limits and spend (v3.70)

The console's **Provider limits** panel, and `GET /api/admin/quota` (admin key), list every cloud provider —
**the coordinator's own and each node's own, side by side** — with how close it is to a limit:

- **A ChatGPT sign-in:** the percentage of the **five-hour** and the **weekly** window used, and when each resets.
- **An API key:** the requests-per-minute and tokens-per-minute windows OpenAI and Anthropic report on every
  response.
- **Billing:** this month's spend against `Billing:MonthlyBudgetUsd`, when the vendor will say what you spent.
- **A refusal:** the vendor's last 429 or 402, in its own words (`insufficient_quota`,
  `subscription_sharing_usage_limit_exceeded`, `RESOURCE_EXHAUSTED`), until the next request succeeds.

It refreshes on every response and every `Quota:RefreshSeconds` (300); the panel re-reads it every 30 seconds, and
**Refresh** asks the coordinator's vendors now.

```jsonc
"Providers": {
  "openai": { "Type": "openai-compatible", "Billing": { "MonthlyBudgetUsd": 50, "WarnPercent": 80 } }
}
// env: Providers__openai__Billing__AdminApiKey=sk-admin-...
```

**Where each number comes from:**

| Provider | Windows | Spend |
|---|---|---|
| ChatGPT sign-in | `x-codex-*` response headers, then OpenAI's Codex usage endpoint (`Quota:ChatGptUsageUrl`, `""` turns it off) | none — a plan has windows, not a bill |
| OpenAI key | `x-ratelimit-*` | `/v1/organization/costs` with an **admin** key (`Billing:AdminApiKey`) |
| Anthropic key | `anthropic-ratelimit-*` | `/v1/organizations/cost_report` with an **admin** key |
| OpenRouter | — | `/key`, with the ordinary key, including a limit set on the key itself |
| Gemini | — | none; a Cloud Billing cap shows only as the 429 it causes |

A node lists its own vendor backend and engines (`Upstream:Billing`, `Backend:Engines:<name>:Billing`) and its own
ChatGPT sign-in, and reports them to the hub. An `openai` backend pointed at a vLLM is left out.

**Nothing is estimated and nothing is enforced.** A percentage is one the vendor stated, or the vendor's spend over
your budget. A budget reached turns the row red; the vendor's own cap is the one that refuses. Sign in with ChatGPT
documents no usage API at all: the Codex endpoint is undocumented, and when it refuses, the panel says so and waits
for the headers of the next real request.

## Jobs side by side, and a cancel that arrives (v3.71)

**Until v3.71 a meshed node ran one hub job at a time**, whatever `Node:MaxConcurrency` it declared and however many
the hub had sent it: SignalR hands a client the hub's calls one by one and waits for each, and the node waited for the
whole job. A second chat to a node already answering one sat in line — 5.6 seconds in one measurement — while the
backend was idle enough to take it. Now each job runs off that line, so a node takes as many at once as the hub sends,
and the hub still holds it to `Node:MaxConcurrency` exactly as before. `Node:MaxConcurrency: 1` is the way back to one
at a time.

**And a cancel now reaches the node.** Looking at why that change broke three cancel tests found something older: a
blocking job whose caller went away — a chat whose client hung up, a picture or a clip `DELETE`d mid-render — was
marked cancelled at the hub and **never cancelled on the node**, which carried on to the last token or the last step.
The hub now tells the node every time, and a cancelled picture or clip waits for the node's answer before the next job
goes to that worker; a job cancelled on its last step may still come back `succeeded`, as the API always said.

**And an Ollama node's stream now streams.** Running it found the reason so many abandoned streams were never
stopped: the client library a node uses for Ollama read a whole streamed answer before handing over its first line, so
`stream: true` through an Ollama node — on a hub or in solo mode — arrived all at once at the end. Measured on a warm
`qwen2.5:0.5b`: first line at 6.3 s of a 6.3 s answer before, 0.016 s after. The chunks are byte-for-byte what they
were; only when they arrive changed. A model pull's progress moves while it downloads for the same reason.

Two things behave differently with no config changed, and all of it is the point:

- A burst at a tool with one worker now waits in that pool's own queue (`Tools:QueueMaxWaitSeconds`, 30 s) and then
  gets `503` + `Retry-After` — what a solo node always answered — instead of waiting out of sight until the hub's
  deadline.
- A local Ollama now receives a node's jobs in parallel; `OLLAMA_NUM_PARALLEL` decides how many it runs at once.

## A free slot for the model (v3.72)

**Ollama runs one request per model at a time unless told otherwise.** Its `OLLAMA_NUM_PARALLEL` defaults to 1: six
chats sent at once to a warm `qwen2.5:0.5b` here finished at 0.9, 1.4, 2.0, 2.5, 3.0 and 3.5 seconds — one after
another. Different models do run at once. The hub did not know that. It balanced by **jobs per node**, so with two
nodes holding a model — one answering a chat with it, the other busy embedding with a different model — both looked
equally busy, and every other new chat went to the first node, where it waited inside Ollama while the second node's
copy of the model sat idle.

Since v3.72 a node tells the hub how many requests one model runs at once, and the hub counts its own jobs per node
**and per model**. A request now goes first to a node with a free slot for that model, then by load as before.

- **An Ollama node reads `OLLAMA_NUM_PARALLEL`** from its own environment — the same one Ollama reads in the images,
  the Windows service and a supervised Ollama — and declares 1 when it is unset, as Ollama does. If Ollama runs with
  settings this process cannot see, say so with `Node:ModelSlots`.
- **It is a preference, never a refusal.** When every node holding the model is full, the request goes where it went
  before and Ollama queues it as it always did. A single node, or a fleet of backends that declare nothing (every
  non-Ollama backend, and a node with several engines), routes exactly as in v3.71. `Node:MaxConcurrency` is still the
  way to make the hub queue.
- `GET /api/status` shows it: `nodes[].modelSlots`, and `nodes[].modelsInFlight` while the hub has jobs out.

## Slots the engine reports (v3.73)

**v3.72's number came from configuration, and only Ollama had one.** llama.cpp runs several requests per model at once
by default — `llama-server` picks its slot count itself, and on this box it picked 4 — and it says so: `GET /props`
answers `total_slots`. Since v3.73 a llama.cpp engine is asked, for each **loaded** model, and that number travels with
the model to the hub, which uses it before the node's own.

- **Only loaded models are asked, and the question loads nothing.** A llama.cpp router loads any model a request
  names, so the node asks with `autoload=false`. An unloaded model has no number until it loads; a warm or an unload
  now re-reports the node's models at once, so the hub hears the new number without waiting for the next refresh.
- **A node with several engines** — an Ollama and a llama.cpp on one box — now declares its Ollama's number as the
  default for the models nothing answered for. `Node:ModelSlots` still overrides that default; an engine's own answer
  overrides both.
- `GET /api/status` shows the answers as `nodes[].slotsByModel`. `/api/tags` and the fleet's model list are unchanged.

## Waiting for a free slot (v3.74)

**v3.72 and v3.73 tell the hub which node can start a chat now. When none can, the chat used to go anyway** — to the
least busy node, where it waited inside that node's engine. Two nodes with one slot each and a third chat: the third
was committed to node A's queue on arrival, and if node B finished first, B sat idle while it waited for A.

Since v3.74 the hub can hold it instead and send it to whichever node frees a slot first:

```json
"Queue": { "SlotWaitSeconds": 20 }
```

- **Off by default.** `0` sends every request on at once, exactly as v3.73 did.
- **It never refuses.** If no slot frees within `SlotWaitSeconds`, or more than `Queue:MaxDepth` requests are already
  waiting, the request goes on to queue in an engine as it always did. A slot wait is never a `503`.
- **One freed slot lets one request go.** Waiters for a model leave one at a time, in arrival order, and the next one is
  let go only once the previous one is counted against its node, so three waiters cannot all land on the one slot that
  freed.
- **"Full" is what the router already used:** a node declared a slot count for the model (the engine's own number since
  v3.73, else `Node:ModelSlots` / `OLLAMA_NUM_PARALLEL`) and runs that many of the hub's jobs for it. A node that
  declared nothing is always free, so nobody waits on its account. A node at its `MaxConcurrency` is still the
  [bounded queue](#clients-quotas--usage-v27)'s business, and a full slot never bursts to a cloud provider.
- `GET /api/status` shows `queue.slotWait` (`depth`, `waited`, `admitted`, `sentAnyway`) once the key is set, and
  `/metrics` the `inferhub_queue_slot_*` series.


## A node with no language engine still offers its tools (v3.117)

**Until v3.117 a networked node whose language engine could not be asked for its models offered nothing.** A `:tools` or
`:diffusion` node with no Ollama beside it registered and showed in `/api/status` with `capabilities: []`. Its speech,
transcription and pictures never reached the fleet. Solo mode was not affected.

There were two reasons. The node skipped its model report when the engine did not answer, and the report is also what
carries the tools. The hub, in turn, refused every request to a node whose language engine was unhealthy, tools
included.

Since v3.117:

- **The node reports anyway.** It repeats the list it last sent on this connection, or none, with its tools as they are
  now. "Could not ask" is still not "has none" (v3.36): a node whose Ollama goes down keeps its models in the hub's
  inventory, and chat for them is the `503` that names the backend.
- **The engine's health gates the engine's models only.** A tool runs its own worker, so `speak`, `transcribe` or
  `image` on that node is served while Ollama is down.

Measured on the published images: a coordinator and a `-tools` node, with `Ollama__Endpoint` pointing at a closed port.

| | the hub sees | `POST /v1/audio/speech` |
|---|---|---|
| v3.116 | `capabilities: []` | `404` |
| v3.117 | `rerank, speak, transcribe` | `200`, a WAV, with the backend `unreachable` |

- **Nothing to configure.** A node whose engine answers behaves exactly as before.
- **Not shown:** a `:diffusion` node on a GPU drawing through the hub with no Ollama. The path is the same one, and the
  check used the speech worker.

## A burst waits its turn (v3.116)

**Until v3.116 the slot wait held a request only if it found every slot taken when it arrived.** Requests that arrived
together all looked before the first one was counted, so all of them saw a free slot and all of them went. Four chats at
once to a node with two slots: the hub held none, and two waited inside the engine behind the other two. v3.112 measured
exactly that through a split model.

Since v3.116 a request that finds a free slot takes the same line as one that finds none. It looks, it is sent, and the
next one looks only after this one is counted against its node. Nothing to configure: it applies wherever
`Queue:SlotWaitSeconds` is set and a node holding the model declared a slot count.

Measured with a coordinator and a node from source, `Node:ModelSlots=2`, and a stand-in engine that answers in 3 s and
counts how many requests it is running:

| Chats sent together | v3.115: running at once | v3.116: running at once | v3.116 `queue.slotWait` |
|---|---|---|---|
| 4 | 4 | 2 | `waited 2`, `admitted 2`, `sentAnyway 0` |
| 8 | — | 2 | `waited 6`, `admitted 6`, `sentAnyway 0` |

- **A deployment that never set `Queue:SlotWaitSeconds` is unchanged.** So is a model whose nodes declared no slots: it
  never waits and never takes the line.
- **`waited` counts the requests the hub held**, not the ones that passed the line behind another's dispatch, which takes
  microseconds.
- **Essential work still skips the wait** ([priority classes](#priority-classes-v386)).
- **Not shown:** a real engine (the stand-in only counts), several nodes, a cluster.

## colibri and Strata told their limits; colibri 2.0 and Strata 0.2.2 (v3.75)

**v3.67 holds every runtime to its limits from outside** — a Job Object or a cgroup, affinity, a VRAM watchdog. Two
runtimes size themselves from what they see, and neither sees any of that. Measured on this project's box, colibri 2.0
with no limit planned **147.5 GB** of expert cache ("88% of what the OS still offers") on a runtime limited to 8 GB; Strata
filled the card down to its reserve and used **14.9–21.9 GB of a 12 GB limit**, so the watchdog stopped it, its supervisor
started it, and it was stopped again.

Since v3.75 the node **tells** them their limits when it starts them, in each engine's own words, and keeps holding
them exactly as before:

| Limit | colibri is told | Strata is told |
|---|---|---|
| `MemoryMiB` | `--ram` (90%, whole GB; the launcher maps it per family — GLM-5.3 Flash's expert cache gets `GLM53_EXPERT_GB`) | a model with a RAM budget: `--resident-budget-gib` lowered to the limit − 8 |
| `Cores` / `CpuPercent` | `OMP_NUM_THREADS` | `"pool_cores": "1,…,N−1"` |
| `VramMiB` | `COLI_VK_DEVICE_CAP_MB` (every Vulkan budget reads it), `CUDA_EXPERT_GB` | a `--vram-reserve-mib` raised by (card − limit), the card's size read from NVML |
| `Gpus` | `COLI_VK_DEV`; none → `COLI_CUDA=0`, `COLI_VULKAN=0` | none → not started, with the sentence (its engine needs a card) |

- **Strata starts on a copy of its config** (`.inferhub-limits-<file>` beside the original), because its engine reads
  options from the config's `args` and `user_args`, not from the server's command line. The original is never written;
  with nothing to tell, the original starts.
- **A limit that changes what a runtime was told restarts it**, as a GPU-list change always has. The runtime limits
  report (`/api/status`, the console's *Runtime limits* panel, the node's `/api/admin/engine-limits`) shows `told` — the
  lines each runtime was given — beside how each limit is held.
- **On Windows, a core limit on Strata is each process's affinity**, re-applied every poll, not the Job Object's: Strata
  0.2 gives its token an owner-only default DACL, and such a process cannot start a child inside a job with an affinity
  limit. Every other runtime keeps the job's affinity.

With the limits on this box (8 GB / 8 cores for colibri, 12000 MiB / 8 cores for Strata): colibri planned **7.0 GB**
(`RAM_GB`) and used 7.3 GB; narrowed from the hub to 4 GB it restarted told `--ram 3` and used 3.5 GB; Strata answered
with **11.7 GB** of GPU memory and no stop.

**GLM-5.3-Flash (321B) through a hub, on one box.** Converted once with colibri's `convert_glm53.py` (194.7 GB, int4
experts) onto a hard disk, served by a node with `colibri: {memoryMiB: 98304, cores: 32}` — told `--ram 86`, which the
launcher turns into GLM-5.3's expert cache: the engine stayed at **57.6 GB of its 96 GiB**, no stop. The first answer
("Paris") took 6 min 16 s while 195 GB came off the disk; a warm one ("Red, blue, yellow") 25 s streamed, with the
model's own low-effort reasoning inside that. A model this size on a disk needs a longer rope than the 300 s defaults:
raise the node's `Upstream:TimeoutSeconds` and the hub's `Dispatcher:Deadlines:chat` (a stream is not cut, a
non-streamed answer is).

### colibri 2.0 and `/v1/systemone`

The `:colibri` image carries **colibri 2.0.0** (from 1.12.1). Its engines are Vulkan builds; the image has no Vulkan
loader, so they run on the CPU there exactly as before — a GPU colibri is a host install. Every text engine now takes up to
16 `Colibri:KvSlots`.

**colibri 2.0 removed `/v1/brio`.** Its one decision API is System One — typed questions about one state, a probability
per allowed answer — and v3.75 serves it on the fleet and on a solo colibri node:

```http
POST /v1/systemone
{"model": "olmoe",
 "state": "I have been trying to connect my Stripe account for 3 days and it keeps failing. I am losing sales.",
 "questions": {
   "urgency":    {"type": "noul",   "instructions": "Does this message express urgency?"},
   "department": {"type": "choice", "criteria": {"billing": "payments", "technical": "bugs, integration errors", "sales": "pricing"}}}}
```

```jsonc
// OLMoE on colibri 2.0, through a hub and a node
{"answers": {"urgency": {"type": "noul", "noul": 0.946618},
             "department": {"type": "choice", "choice": "technical",
                            "probabilities": {"billing": 0.000082, "technical": 0.999901, "sales": 0.000017}, "confidence": 0.999852}},
 "usage": {"input_tokens": 84, "output_tokens": 5, "cost": 0}}
```

It routes by `model`, which is therefore required here (colibri itself takes any name). A colibri node declares a new
capability, `decide`, so a hub never sends a System One question to an older node. Billed as tokens read, kind `decide`.
`/v1/brio` still works against a colibri 1.12 engine; against 2.0 it answers a 404 that says to use `/v1/systemone`.

### Strata 0.2

Strata moved to 0.2 (the app, the Terminal, engine packages from a signed feed); the node drives it the same way
(`serve/server.py --config`, `setup.py --setup --yes --no-start`). The sizes the hub can install grew from 9 to 21: Swift
IQ3_S, Unsloth UD-Q5_K_XL / UD-Q6_K_XL / Q8_0, Gyro-S and Gyro-M, three NVFP4 packs, and **Qwen3.6-35B-A3B** (UD-Q4_K_XL,
UD-Q6_K_XL, Q8_0) — Strata's first model that is not Qwen3.8-Flash-Next.

## Inference backends

A node runs one inference backend behind the `IInferenceBackend` seam — or, since v3.60, [several](#several-engines-on-one-node--ollama-llamacpp-and-colibri-v360). The coordinator does
not know or care which — it hands the node an Ollama-shaped job and gets an Ollama-shaped
response back, whatever ran it.

| `Backend:Type` | Drives | Notes |
|---|---|---|
| `ollama` (default) | Ollama | One machine, one model at a time, minimal ceremony. |
| `openai` | **vLLM**, **llama.cpp server**, **LM Studio**, **TGI**, hosted providers | Anything speaking the OpenAI wire format. |
| `openrouter` (v3.35) | **OpenRouter** | The OpenAI dialect with its own base URL and optional attribution headers. |
| `anthropic` (v3.35) | **Anthropic** `/v1/messages` | The vendor's own dialect. Declares `chat` and **not** `embed`. |
| `gemini` (v3.35) | **Gemini** `:generateContent` | The vendor's own dialect. The model is a path segment. |
| `llamacpp` (v3.60) | **llama.cpp** `llama-server` | The OpenAI dialect at `127.0.0.1:8080/v1`. Under `Backend:Engines` the node can launch it — since v3.61 as a [router](#all-of-llamacpp--a-router-models-from-hugging-face-its-own-routes-v361) whose models the hub manages. |
| `colibri` (v3.58) | **[colibri](#colibri--a-model-bigger-than-your-ram-v358)** `coli serve` | The OpenAI dialect, `chat` + (v3.59) [`score`](#brio--a-closed-question-answered-with-a-distribution-v359), `/health` watched, KV slots. The node can launch it. |
| `strata` (v3.64) | **[Strata](#strata--a-125b-model-on-one-gaming-gpu-its-sizes-picked-and-installed-from-the-hub-v364)** `serve/server.py` | The OpenAI dialect, `chat` only. With `Strata:Root` the node serves every installed size as a catalogue and installs more from Hugging Face. |

`openai` is one implementation covering all the self-hosted servers, because they all converged
on the same dialect. For anyone serving more than a couple of users off one GPU, vLLM's
continuous batching is the reason this exists.

**v3.35 gave a node the same three cloud dialects the coordinator got in v3.30–v3.32** — the
same code in `InferHub.Shared`, composed on the node instead of behind the hub's `Providers:`
map. A GPU-less box becomes a private, authenticated, RAG-capable front end to a vendor, meshed
or in solo mode. **One node is one upstream**: a deployment that wants two vendors configures
them on the hub, where the router lives, or runs two nodes. The node never grows a router.

```jsonc
// src/InferHub.Node/appsettings.json
{
  "Backend": { "Type": "openai" },
  "Upstream": {
    "BaseUrl": "http://localhost:8000/v1",     // required for `openai`; the node refuses to start without it
    "TimeoutSeconds": 300,
    "Models": {
      "Include": [ "meta-llama/Llama-3.1-8B-Instruct" ]
    }
  }
}
```

```jsonc
// a node backed by Claude — no BaseUrl needed, and the allowlist is required
{
  "Backend": { "Type": "anthropic" },
  "Upstream": {
    "MaxTokens": 4096,
    "Models": { "Include": [ "claude-sonnet-5" ] }
  }
}
```

Set `Upstream:ApiKey` through the environment (`Upstream__ApiKey`) or user-secrets — never in
`appsettings.json`.

> **The section was called `OpenAi:` before v3.35 and still binds.** It is projected onto
> `Upstream:` at startup, so a node configured against any earlier release is unchanged. Writing
> the **same key in both sections with different values fails startup naming both** — which
> upstream receives a prompt is not decided by which section a binder applied last.

> **For the three vendor types `Models:Include` is required and enforced at startup.** OpenRouter
> lists 419 model ids and Gemini around fifty, embed-only and image ones among them; a node that
> reported the catalogue would be telling the coordinator it can chat with an image model.
> `Node:Models:Include` satisfies it too. `openai` is deliberately not held to this.

> **An Anthropic-backed node declares `chat` and not `embed`**, because Anthropic publishes no
> embeddings API. An embedding request against such a fleet is a `503` naming the capability at
> the coordinator — before the hop — and a `501` naming the reason on a solo node's `/api/embed`.

> **Against a hosted provider, `Models:Include` is effectively mandatory.** A hosted catalogue
> is hundreds of models the node cannot actually serve; report them all and the coordinator
> will happily route anything to it. vLLM and llama.cpp report only what they are serving, so
> there the allowlist is optional.

`Digest` and `SizeBytes` come back `null` — an OpenAI-compatible server reports a model name
and nothing else, and inventing values would be worse than admitting it. `/api/tags` and the
console render nulls as `—`.

### Cloud burst (v2.4+)

When the router finds no node for a model, the coordinator can forward the request to a
configured OpenAI-compatible upstream instead of returning `404`. A GPU box that is switched
off becomes degradation rather than an outage.

```jsonc
// src/InferHub.Coordinator/appsettings.json
{
  "Fallback": {
    "Enabled": true,
    "BaseUrl": "https://api.openai.com/v1",
    "Trigger": "no-node",                      // or "no-node-or-saturated"
    "ModelMap": { "llama3": "gpt-4o-mini" },   // ← the map is the consent
    "AllowedModels": []                        // empty = every mapped model
  }
}
```

> **⚠️ This feature can send a user's prompt to a third party.** Doing that by surprise, because
> someone's desktop was asleep, is a betrayal rather than a feature — so it is fenced in on
> purpose:
>
> - **Off by default.** `Fallback:Enabled` is `false`; an upgrade changes nothing.
> - **Mapped models only.** A model absent from `ModelMap` is never sent upstream, ever. There
>   is no wildcard.
> - **Always tagged.** Every fallback response carries `X-InferHub-Served-By: fallback`;
>   node-served responses carry `node`. Check the header, not your assumptions.
> - **Always counted.** `/api/status` and the status page report cloud burst *and its counter*
>   whether it is on or off, so "is this thing sending my prompts anywhere?" is answerable
>   without reading a config file.
> - **Never stored.** The coordinator forwards in flight and streams straight through. It
>   retains neither the prompt nor the answer — the same rule that has governed conversations
>   since 0.7.

Set `Fallback:ApiKey` via `Fallback__ApiKey` or user-secrets. With fallback disabled, a request
for a model no node holds returns exactly the `404` it always has.

### Named providers (v3.29+)

One upstream with no name works until you have two. `Providers:` is the same feature with an id on
each one — its own credential, its own models, its own trigger:

```jsonc
{
  "Providers": {
    "openai":     { "BaseUrl": "https://api.openai.com/v1",
                    "ModelMap": { "llama3": "gpt-4o-mini" } },
    "openrouter": { "Type": "openrouter",
                    "Trigger": "no-node-or-saturated",
                    "ModelMap": { "big-code": "qwen/qwen3-coder" } }
  }
}
```

Keys go in the environment: `Providers__openrouter__ApiKey`. Everything the warning above promises
still holds, and two rules are new:

- **One model, one provider.** Two enabled providers mapping the same model **fails startup**,
  naming the model and both providers. Picking the first is what most gateways do; it would make the
  most consequential choice here — whose servers see a prompt — depend on the order your JSON keys
  happened to bind in.
- **`Type` must be one this release knows** — `openai-compatible` (OpenAI, vLLM, LM Studio, TGI),
  `openrouter`, `anthropic` or `gemini`. A typo fails startup rather than silently disabling a
  provider.

#### OpenRouter (v3.30+)

`Type: "openrouter"` is the **same dialect** — OpenRouter speaks OpenAI's wire format, which is
exactly why it was the first provider added after the seam. What the type buys is the part that is
*not* the dialect:

- **You need not type the base URL.** `https://openrouter.ai/api/v1` is the default; set `BaseUrl`
  anyway if you reach it through a proxy of your own.
- **The model map is checked at startup** against OpenRouter's id shape — `vendor/model`, optionally
  `~`-prefixed for a floating alias (`~openai/gpt-mini-latest`) and `:variant`-suffixed (`:free`,
  `:batch`). `gpt-4o-mini` is a real OpenAI id and has never been an OpenRouter one; catching that
  at boot beats catching it as a `400` on the one request your fleet could not serve.
- **Attribution is yours to give.** `Referer` and `Title` become `HTTP-Referer` and
  `X-OpenRouter-Title`, which list an app on OpenRouter's **public** rankings. They are sent only if
  you set them — InferHub does not put your deployment on somebody's public page for you.

```jsonc
"openrouter": {
  "Type": "openrouter",
  "Referer": "https://mesh.example.com",   // optional, and absent by default
  "Title": "Example mesh",
  "ModelMap": { "big-code": "qwen/qwen3-coder" }
}
```

Token counts come back from OpenRouter's own `usage` block and land in the ledger like any other.
Its `cost` field is deliberately **not** read: a number InferHub did not measure does not belong in
the same column as ones it did. `openrouter/auto` works, and the hub cannot tell you which model
actually answered — it reports the name you asked for.

#### Anthropic (v3.31+)

`Type: "anthropic"` is the first **second dialect** rather than a second base URL. Anthropic publishes
an OpenAI-compatible endpoint and you could always point `openai-compatible` at it; what you got was
that layer's idea of your usage and your errors. This speaks `POST /v1/messages` directly — `x-api-key`
rather than a Bearer token, `anthropic-version` on every call, typed SSE events — so the token counts,
the stop reasons and the error bodies are the vendor's own.

```jsonc
"claude": {
  "Type": "anthropic",          // BaseUrl and anthropic-version defaulted; both overridable
  "MaxTokens": 4096,            // the ceiling used when a caller sends no options.num_predict
  "ModelMap": { "big": "claude-opus-5", "cheap": "claude-haiku-4-5" }
}
```

`Providers__claude__ApiKey` in the environment. Four things are worth knowing before you map a model:

- **`max_tokens` is required by that API and Ollama has no equivalent**, so `MaxTokens` supplies it
  (default 4096) and a caller's `options.num_predict` always wins. It is a ceiling, not a target — the
  model stops at `end_turn` long before it, and when it does not you get `done_reason: "length"`.
  Raise it if long answers arrive truncated.
- **The token counts are taken, not summed.** Anthropic reports usage cumulatively across the stream
  and reports cache reads and cache writes as two more numbers beside the input count. InferHub records
  `input_tokens` and `output_tokens` as they stood at the end, and deliberately does **not** fold the
  cache pair into the prompt count — a total this hub composed would match no line on your invoice.
- **`seed`, `presence_penalty` and `frequency_penalty` are dropped.** Anthropic has no counterpart and
  rejects unknown parameters, so forwarding them would 400 every request that carried one.
  `temperature`, `top_p`, `top_k`, `stop` and `num_predict` all translate.
- **There are no embeddings there.** An Anthropic provider serves chat; map an embedding model to a
  node or to another provider.

A `system` message anywhere in your `messages` array is lifted into Anthropic's top-level `system`
field, in order, because that API has exactly two message roles. Model ids are **not** shape-checked:
the same model is `claude-opus-5` on the first-party API, `anthropic.claude-opus-5` on Bedrock and
`claude-…@2025…` on Vertex, and `BaseUrl` is how you reach the latter two. Tool calls, thinking blocks
and prompt caching are not translated yet.

#### Gemini (v3.32+)

`Type: "gemini"` speaks Google's own `POST /v1beta/models/{model}:generateContent` — `x-goog-api-key`,
`contents`/`parts`, `usageMetadata` — rather than their OpenAI-compatibility endpoint, for the reason
the Anthropic section gives: the counts, the finish reasons and the error bodies should be the
vendor's own.

```jsonc
"gemini": {
  "Type": "gemini",             // BaseUrl defaulted to https://generativelanguage.googleapis.com/v1beta
  "ThinkingBudget": 0,          // optional; leave it out to keep the model's own dynamic default
  "ModelMap": { "big": "gemini-3-pro", "embed": "models/gemini-embedding-001" }
}
```

`Providers__gemini__ApiKey` in the environment. Five things are worth knowing before you map a model:

- **Thinking is on by default and you pay for it, but it is not in `eval_count`.** Gemini reports the
  answer's tokens (`candidatesTokenCount`) and its thinking tokens (`thoughtsTokenCount`) as two
  numbers, and bills both as output. InferHub puts the **answer's** count in `eval_count`, because
  that is what a client reading the field means, so your invoice's output figure is the larger of the
  two. Set `ThinkingBudget: 0` to turn thinking off on the models that allow it and make them agree.
- **Cached tokens are already inside `prompt_eval_count`, and are left there.** Google counts cached
  content *within* `promptTokenCount` and reports `cachedContentTokenCount` as a breakdown of it —
  the opposite of Anthropic, where the cache numbers sit beside the input count. Neither is adjusted:
  each dialect reports what its vendor calls the prompt.
- **The model id goes in the URL, and all three forms work.** `gemini-3-pro`, the
  `models/gemini-3-pro` that `GET /v1beta/models` hands back, and a Vertex-style
  `publishers/google/models/…` behind a `BaseUrl` override. Nothing is shape-checked; a bare id gets
  the `models/` prefix and anything containing a `/` is used as written.
- **Every sampling option survives**, including the three Anthropic drops: `seed`, `presence_penalty`
  and `frequency_penalty` all have counterparts in Gemini's `generationConfig`, alongside
  `temperature`, `top_p`, `top_k` and `stop`. There is **no `MaxTokens`** here — that API does not
  require a ceiling, so none is imposed unless you send `options.num_predict`.
- **Embeddings are implemented but not yet reachable from the hub.** Unlike Anthropic, Gemini has an
  embeddings API and the dialect speaks it (`:batchEmbedContents`, no `taskType` sent — the better
  value depends on whether you are ingesting or searching, and nothing in an embed request says
  which). **But `/api/embed` still routes to the fleet, never to a provider**, so mapping an
  embedding model to a Gemini provider today gets you the same 404 as an unknown model. Provider
  embeddings arrive in v3.35 with the node-side providers.

A prompt the safety filters refuse comes back from Google as a **200 with no candidates**; InferHub
turns that into an error naming the `blockReason` rather than handing you an empty answer that looks
finished. Tools, `responseSchema`, thought summaries and context caching are not translated yet.

> This targets `:generateContent`, which Google now labels **legacy** — fully supported, with no
> removal date, and the surface Vertex AI and every gateway in between also speak. Their newer
> Interactions API is a stateful, agentic surface whose value is exactly the tool-calling and
> server-side conversation state InferHub deliberately does not do; if that changes it will arrive as
> its own provider type rather than as a change here.

Responses served by a named provider carry `X-InferHub-Served-By: provider:<id>`; a deployment
configured through `Fallback:` still gets `fallback`, unchanged. `/api/status` grows a `providers`
array — reported whether or not anything has been dispatched, with `credential` reading
`configured` or `absent` and never a character of the key itself — and `/metrics` grows
`inferhub_provider_dispatched_total{provider}` beside the existing total, which still counts every
request the fleet did not serve.

### A provider as a routing target (v3.33+)

Up to v3.32 a provider was only ever consulted **after** routing failed, so "serve `smart` from
Anthropic while my own boxes stay busy with local models" was not a sentence the config could say.
`Policy` is that sentence. It is the same field `Trigger` was, with two more values:

| `Policy` | When the provider is asked |
|---|---|
| `no-node` | Default, and what every earlier release did: only when no node holds the model. |
| `no-node-or-saturated` | Also when every node holding it is at its declared `MaxConcurrency`. |
| `prefer` | **First.** The fleet is the backstop if the call fails. |
| `only` | **Always**, and a node holding that name never serves it. |

```jsonc
{
  "Providers": {
    "claude": {
      "Type": "anthropic",
      "Policy": "prefer",                        // the vendor first, the fleet as backstop
      "ModelPolicy": { "cheap": "no-node" },     // …except for this one
      "ModelMap": { "smart": "claude-opus-5", "cheap": "claude-haiku-4-5" }
    }
  }
}
```

`Trigger` still binds and still means what it meant, so no existing configuration changes behaviour.
Writing **both** and making them disagree fails startup naming both — precedence is not how this hub
decides whose servers see a prompt. A `ModelPolicy` naming a model the `ModelMap` does not carry
fails startup too: a policy without a mapping is a route that does not exist.

**One request can steer itself**, with `X-InferHub-Provider`:

```bash
curl -H 'X-InferHub-Provider: claude' -d '{"model":"smart", ...}' localhost:5080/api/chat
curl -H 'X-InferHub-Provider: node'   -d '{"model":"smart", ...}' localhost:5080/api/chat
```

A provider id serves from that provider **if it already claims the model** — otherwise it is a `400`
and nothing leaves the hub, because a header can never create a route your configuration does not
already contain. `node` refuses every provider for that one request, including an `only` one: it is
how somebody keeps a single prompt off a vendor's servers without anybody editing config. A wrong
steer gets the same sentence whether the id is unknown, parked or simply mapping something else, so a
client holding a key cannot enumerate your vendors by probing.

Neither policy nor steer weakens the consent model: **a model that is not in a `ModelMap` is still
never sent anywhere.**

#### One discovery surface

A model any enabled provider maps now appears in `/api/tags` and `/v1/models` — with **no** `digest`
and **no** `size`, because those are facts about a file on a node, and with `chat` as its only
capability, because that is what a provider-served request actually is. Before v3.33 a mapped model
no node held was a model a client could not discover and *could* call.

The listing never says which vendor serves what: `owned_by` stays `inferhub`, and
`X-InferHub-Served-By` still answers "who served *this*" after the fact. Models mapped by the legacy
`Fallback:` section are deliberately **not** listed — a hub carrying only that section keeps the
exact surface it had.

### Seeing it: the console panel and the series (v3.34+)

Up to v3.33 the whole feature was legible only from an admin-gated JSON payload, and only *after*
traffic had already left. The console now has a **Cloud providers** panel — one row per place a
prompt can go, with the policy, whether a credential is set, the models that provider claims, how
many requests it has served, how many failed and **the vendor's own sentence about the most recent
failure**. A wrong key stops being a 502 in front of a user and a log line on a host nobody is
tailing; it is a row that says *Incorrect API key provided.*

It is the one panel that stays on the page when it is empty: a hub with no provider renders
**"No cloud provider is configured — nothing leaves your machines."** That is the answer to the
question the panel exists for, and a panel that disappeared when the answer was reassuring would
teach you to read absence as "I could not tell". A deployment still using the old `Fallback:` section
gets a row too, marked `legacy` — the status payload deliberately does not list it as a provider, so
the console draws it from the `fallback` block instead.

Three states also reach the **Needs attention** strip above the fold: a provider that is enabled and
mapping models with **no credential** (never a startup failure — an OpenAI-compatible endpoint on
your own network legitimately has none), a provider whose last dispatch **failed**, and a failing
`only` provider, which is called out separately because its models have no fleet backstop by design.

| Series | Labels | Present |
|---|---|---|
| `inferhub_provider_info` | `provider`, `type`, `policy`, `credential` | per configured provider — **before any traffic** |
| `inferhub_provider_dispatched_total` | `provider` | once that provider has served something |
| `inferhub_provider_failed_total` | `provider` | once that provider has failed something |
| `inferhub_provider_last_model` | `provider`, `model` | ditto |
| `inferhub_provider_refused_total` | — | always, at zero |

`inferhub_provider_info` is the one to build a dashboard on: it is configuration rather than traffic,
so "no vendor is configured" and "a vendor is configured and has served nothing" stop being the same
silence. `inferhub_provider_refused_total` counts requests that named a provider in
`X-InferHub-Provider` and were refused before anything left the hub — it carries **no label**, because
the id a caller asks for is text they chose and a label would let anybody with a key mint unbounded
series. No API key, no base URL and no model name appears in any of these labels, and the vendor's
error text never leaves the admin-gated `/api/status`.

## Authentication & configuration

InferHub keeps secrets out of source. Configure them at runtime via environment variables
or .NET user-secrets — `appsettings.json` only ships empty placeholders.

**Three independent token sets**

| Token set | Used by | Coordinator config key |
|---|---|---|
| Client API keys | Inference callers (`/api/generate`, `/api/chat`, `/api/tags`) | `Auth:ApiKeys` |
| Admin API keys | The management console & `/api/admin/*` (cordon/drain/deregister) | `Auth:AdminApiKeys` |
| Node enrollment secret | Worker nodes joining the SignalR hub | `Auth:NodeEnrollmentSecret` |

Client and admin scopes are checked separately — an admin key cannot run inference
unless it is also listed in `Auth:ApiKeys`, and vice versa.

### Clients, quotas & usage (v2.7+)

A flat key list is fine until a second party is behind one of the keys. `Auth:Clients` gives
a key an identity and, optionally, limits:

```jsonc
{
  "Auth": {
    "Clients": [
      {
        "Id": "acme-marketing",
        // Key via env: Auth__Clients__0__Key=sk-... — never in a config file.
        "Limits": {
          "MaxConcurrent": 4,
          "RequestsPerMinute": 60,
          "TokensPerMinute": 100000,
          "TokensPerDay": 2000000,
          // v3.10. Audio has no token count, so these are separate budgets — otherwise a client
          // whose only limit is TokensPerDay could transcribe a library for free.
          "AudioSecondsPerDay": 3600,
          "CharactersPerDay": 200000,
          // v3.14 and v3.27. Pictures and clips are metered on the same card, so a clip spends
          // MegapixelStepsPerDay too — and a clip is ~970 of them per five seconds, which is why
          // it also has a budget in the unit a human sizes.
          "MegapixelStepsPerDay": 200000,
          "VideoSecondsPerDay": 600,
          "AllowedModels": ["llama3", "nomic-embed-text"]
        }
      }
    ]
  }
}
```

Every limit is nullable; `null` means unlimited. The flat `Auth:ApiKeys` list keeps working —
its entries are anonymous clients with no limits, so **an existing config runs unchanged**.

What happens at the boundary, per status code:

| Situation | Response |
|---|---|
| Over `MaxConcurrent`, `RequestsPerMinute` or `TokensPerMinute` | `429` with a window-accurate `Retry-After` |
| Over `TokensPerDay`, `AudioSecondsPerDay`, `CharactersPerDay`, `MegapixelStepsPerDay` or `VideoSecondsPerDay` | `402 Payment Required`, `Retry-After` pointing at UTC midnight. Each unit has its own budget and consumes only its own. A video is metered in two units and **both** are checked (v3.27); the 402 names the one that ran out. |
| Model outside `AllowedModels` | `404`, byte-identical to a model that does not exist |
| Every capable node at its declared cap, longer than `Queue:MaxWaitSeconds` | `503` with `Retry-After` |

On `/v1` the rejections use the OpenAI error envelope (`rate_limit_error` /
`insufficient_quota`), so SDK retry logic does the right thing out of the box.

**Embeddings take the same door (v3.128+).** `/api/embed`, `/api/embeddings`, `/v1/embeddings`, an embeddings line of a
[batch](#a-file-of-requests-in-a-file-of-answers-out-v3122) and the MCP `embed` tool are checked against the same
limits, with the same four answers. Before v3.128 they were checked against none: a client limited to `["llama3"]` could
embed with any model on the fleet, and a spent `TokensPerDay` refused nothing. **If a client embeds directly, its
`AllowedModels` must name the embedding model** — as the example above does. Three more things an embed now gets:

- It waits for a full fleet (`Queue:MaxWaitSeconds`) instead of going to a node past its declared cap.
- When its node leaves, it is sent once more to another node that holds the model.
- A model whose only holders cannot answer now (a dead backend, a paused node) is a `503` naming why, not a `404`.

The embeddings the hub makes for you inside another request are not admitted a second time: the query of a chat with
[inline retrieval](#retrieval-augmented-inference) belongs to that chat.

**A model named for retrieval answers to the list too (v3.135+).** Until v3.135 a client limited to `["llama3"]` could
still make the fleet run any embedding model by naming it where a collection is read or written. Now the model is checked
against `AllowedModels` wherever it is named:

| Where the model is named | Outside `AllowedModels` |
|---|---|
| `model` of `/api/vector/{collection}/upsert`, `/query`, `/retrieve` (with `text`) | the route's answer for a model nobody holds |
| `model` of a document ingest (`/api/collections/{collection}/documents`) | the same |
| `embeddingModel` of `/api/collections/{collection}/search` and `/api/retrieve/federated` | the same, per collection |
| `X-InferHub-Retrieve-Model` on a chat with inline retrieval | the same as for a model nobody holds (`Retrieval:OnMissing`) |
| `model` of a search with `rerank: true` (the model that reranks) | dropped: the order is kept, as when nobody holds it |

The answer is byte-for-byte the one for a model the fleet does not have, so a key never learns what is on the fleet
beyond its list. **The operator's own choices answer every key:** `VectorStore:DefaultEmbeddingModel` and
`Ingestion:EmbeddingModel` are used for any client, named or not — a key limited to its chat models still searches and
fills the collections it was given. A collection a node owns embeds on that node; the hub asks the list before sending it
anything. Clients with no `AllowedModels` see no change.

**Ingestion, the vector routes and search take the limits too (v3.144+).** Until v3.144 the embeddings these routes make
were counted against a client's `TokensPerDay` and refused nothing: a client whose budget was spent could go on filling a
collection. Now each request below is checked against `MaxConcurrent`, `RequestsPerMinute`, `TokensPerMinute` and
`TokensPerDay` once, before anything is embedded, with the same `429` / `402` and `Retry-After` as a chat:

| Route | Checked |
|---|---|
| `POST /api/collections/{collection}/documents` (a document ingest, hub- or node-owned) | always |
| `POST /api/vector/{collection}/upsert`, `/query`, `/retrieve` | when the body carries `text`; a `vector` you computed yourself is a store operation and is not checked |
| `POST /api/collections/{collection}/search`, `POST /api/retrieve/federated` | always |

The body is `{"error": "...", "retryAfterSeconds": n}`, the shape these routes give every other refusal. Reading a
collection (`GET` of its documents, chunks, records) is not checked. `AllowedModels` is not asked here a second time:
the model is checked where it is embedded (above), and the operator's defaults still answer every key. The query a chat
with inline retrieval embeds is still part of that chat, admitted once. Clients with no limits see no change.

**A query of the wrong length is a `400` (v3.145+).** A collection holds vectors of one length — the length of the model
that filled it. Asking it with a model of another length (most often `VectorStore:DefaultEmbeddingModel` and
`Ingestion:EmbeddingModel` naming different models) used to answer `500` on a search, a federated retrieval and a chat with
`X-InferHub-Retrieve`. Now it is a `400` that names the model, both lengths and the collection, on the hub and a solo node:

| Where | Answer |
|---|---|
| `POST /api/collections/{collection}/search` | `400` `{"error": "...", "code": "embedding_dimension_mismatch"}` |
| `POST /api/retrieve/federated` | `200`; that collection's source is `"status": "refused"` with an `"error"`, the others answer |
| a chat or generate with `X-InferHub-Retrieve`, in every dialect | `400` in the dialect's envelope (`invalid_request_error`, `code: embedding_dimension_mismatch` on OpenAI's); the chat is not sent |

`Retrieval:OnMissing=passthrough` does not change it: that setting is for retrieval that cannot happen now (no embedding
node, no collection), not for one that never can with this model. Fix it by asking with the model the collection was
filled with — `embeddingModel` on a search, `X-InferHub-Retrieve-Model` on a chat — or by making the two settings agree.

**`name` and `name:latest` are one model (v3.146+).** Ollama lists `nomic-embed-text:latest` and answers to
`nomic-embed-text`; the coordinator used to match names exactly and answered the short one with a `404`. Now a name nobody
holds as written is looked for in its other spelling:

- **The name a node lists always wins.** The other spelling is used only when no node (or [cluster](#active-active-every-coordinator-serves-v392)
  member) holds the one asked for, so a request that worked before goes where it went. `llama3:8b` is still another model.
- The answer carries the name you asked for, and `X-InferHub-Model` the one the node lists.
- It covers chat and completions in every dialect, embeddings, text jobs, batches, ingestion, search, `/api/vector`, inline
  retrieval, `GET /v1/models/{id}` and `POST /api/admin/models/{model}/ensure`. **With an Ollama node that has
  `nomic-embed-text`, the default `VectorStore:DefaultEmbeddingModel` now works as shipped.**
- `AllowedModels` may name a model either way. A cloud provider's `ModelMap` is still exact, and so are organisation grants
  and community rates. An [alias](#model-aliases-v3132) written for that very name still answers it.

**Usage accounting.** Every completed request is metered per client and per model — requests,
prompt tokens, completion tokens, and whether it was served by [cloud burst](#cloud-burst-v24)
(the one that costs actual money). Embeddings and [document ingestion](#document-ingestion-v25)
count too: a client that ingests a 500-page manual has consumed the fleet. A usage record is
a client id, a model, a kind, some counts, a unit name, a flag and a timestamp. **It never contains
the prompt, the completion, the audio, the transcript, a hash of any of them, or a "sample" — and
there is no flag to change that.** Streaming counts come from the terminal chunk; a stream that
never delivers it (a mid-stream disconnect) records nothing rather than guessing.

Since v3.10 the unit is named, because audio has none of the old ones: `tokens`, `audio_seconds` or
`characters`. The token columns are untouched, so a row written by v3.9 still means what it meant,
and the aggregate reports each unit in its own column rather than summing seconds into tokens.

```bash
# Aggregates you could put on an invoice (admin scope):
curl -H "Authorization: Bearer $ADMIN_KEY" \
  "http://localhost:5080/api/admin/usage?from=2026-07-01T00:00:00Z&clientId=acme-marketing"

# Configured clients with live window consumption:
curl -H "Authorization: Bearer $ADMIN_KEY" http://localhost:5080/api/admin/clients
```

The console has a matching **Clients & usage** panel with a date range and CSV export.

By default the counters are in-memory and a restart resets them — honest, and useless for
billing. Set `Usage:Persistence=postgres` (with its own `Usage:Postgres:ConnectionString`,
deliberately independent of the vector store's) to write each record to an append-only table.

**Queueing.** When every node holding a model is at its declared `MaxConcurrency`, a request
waits in a bounded queue instead of failing instantly: up to `Queue:MaxWaitSeconds` (default
30), at most `Queue:MaxDepth` waiting (default 64), then `503`. Nodes that declared no cap
never queue. If cloud burst is enabled with `Trigger=no-node-or-saturated`, saturation
overflows to the upstream *instead of* queueing. Queue depth and median wait are on
`/api/status` and the status page.

### Multi-tenant collections (v2.13+)

A key with an identity and a budget still had the run of every RAG collection in the mesh.
For one owner that is fine; for an agency serving several end-clients out of one InferHub it
is a data-isolation gap. `Auth:Clients[].Collections` closes it:

```jsonc
{
  "Auth": {
    "Clients": [
      { "Id": "acme",     "Collections": ["acme-*", "shared-glossary"] },
      { "Id": "globex",   "Collections": ["globex-docs"] },
      { "Id": "internal" }                       // no list = every collection, as before
    ]
  }
}
```

Each entry is an exact collection name or a single trailing-`*` prefix — enough for
provisioning a tenant a namespace, and small enough that nobody has to reason about a glob
dialect on an isolation boundary. **A client with no `Collections` list may touch everything,
which is what every key could do before v2.13, so an existing config is unchanged.**

The scope is enforced on *every* path that names a collection — document ingest, list, get,
chunks, delete, `POST /api/collections/{c}/search`, the raw `/api/vector/{c}/*` data plane,
and the `X-InferHub-Retrieve` inline-RAG header on both `/api` and `/v1`.

**A collection outside your scope returns `404`, not `403`** — byte-identical to a collection
that does not exist, and the check runs before the store is consulted, so a name outside your
scope reads the same whether or not it exists. A tenant never learns another tenant's
collections are there.

**Provisioning is just ingesting.** A scoped client posting a document to a collection inside
its scope that doesn't exist yet creates it — dimension measured from the first embedded
batch, distance from `VectorStore:Distance`. There is no separate create ceremony and no
admin round trip per tenant. Unscoped clients keep the old behaviour: collections are an
admin's to create.

Admin keys stay fleet-wide, as they always have been. `GET /api/admin/vector/collections`
gains a `scopes` block naming which clients can reach each collection — the view that makes a
tenancy misconfiguration visible before a tenant finds it.

```bash
# acme's key, acme's corpus:
curl -H "Authorization: Bearer $ACME_KEY" \
  -F file=@handbook.pdf http://localhost:5080/api/collections/acme-hr/documents

# acme's key, globex's corpus — indistinguishable from a collection that isn't there:
curl -H "Authorization: Bearer $ACME_KEY" \
  http://localhost:5080/api/collections/globex-docs/documents
# 404 {"error":"collection 'globex-docs' does not exist"}
```

One vector store, one source of truth: this is an authorization filter over the single store,
not a store per tenant.

**Coordinator — client, admin & enrollment secrets**

```bash
# Linux / macOS
export Auth__ApiKeys__0="sk-client-token-1"
export Auth__ApiKeys__1="sk-client-token-2"
export Auth__AdminApiKeys__0="sk-admin-token"
export Auth__NodeEnrollmentSecret="shared-node-secret"

# Windows PowerShell
$env:Auth__ApiKeys__0 = "sk-client-token-1"
$env:Auth__AdminApiKeys__0 = "sk-admin-token"
$env:Auth__NodeEnrollmentSecret = "shared-node-secret"
```

Or with user-secrets (development):

```bash
dotnet user-secrets --project src/InferHub.Coordinator set "Auth:ApiKeys:0" "sk-client-token-1"
dotnet user-secrets --project src/InferHub.Coordinator set "Auth:AdminApiKeys:0" "sk-admin-token"
dotnet user-secrets --project src/InferHub.Coordinator set "Auth:NodeEnrollmentSecret" "shared-node-secret"
```

**Node — enrollment secret**

```bash
export Coordinator__EnrollmentSecret="shared-node-secret"
# or
dotnet user-secrets --project src/InferHub.Node set "Coordinator:EnrollmentSecret" "shared-node-secret"
```

**Loopback policy.** By default, requests originating from `127.0.0.1` / `::1` skip the
Bearer-token check — handy for local testing. Set `Auth__RequireAuthForLoopback=true` to
require a token even for loopback. The same switch applies to both inference and admin
routes. **Remote (non-loopback) requests always require a valid token**, regardless of
this setting.

**Open endpoints.** `/health` is unauthenticated so monitoring systems can poll it.

**Production.** Always run the coordinator behind HTTPS (a reverse proxy like Caddy /
nginx, or Kestrel TLS). Bearer tokens are sensitive — don't send them over plain HTTP.

### All configuration keys

Every coordinator setting lives in `appsettings.json` (or overridden via env vars / user
secrets). Defaults are listed below — sensible for a single-host deployment.

| Key | Default | Purpose |
|---|---|---|
| `Urls` | `http://localhost:5080` | Address the coordinator listens on. |
| `NodeRegistry:TimeoutSeconds` | `30` | Heartbeat-miss window before a node is evicted and its in-flight jobs are failed. |
| `NodeRegistry:ReaperIntervalSeconds` | `5` | How often the reaper sweeps for stale nodes. |
| `Dispatcher:TimeoutSeconds` | `300` | Per-job wall-clock timeout (streaming, blocking **and tool jobs, which means video**) for every capability `Dispatcher:Deadlines` does not name. |
| `Dispatcher:Deadlines` | `{}` | **v3.54.** One deadline in seconds per capability the job was routed on — `chat` (covers `generate`), `embed`, `transcribe`, `speak`, `image`, `image-edit`, `video`, `rerank`, or a custom tool's own name. Empty = `TimeoutSeconds` for everything, as before. A five-second `wan-t2v-1.3b` clip measured ~143 s of cold load + ~330 s of generation on a 3090 Ti, so **set `"video": 3600` if you generate video** — chat keeps its 300. A value below 1 fails startup. See [Dispatch deadlines](#dispatch-deadlines-v354). |
| `Router:AffinitySlidingMinutes` | `10` | Sticky-conversation idle expiry. |
| `Router:AffinityLoadBreakThreshold` | `2` | Extra in-flight jobs the sticky node may have before affinity is broken in favour of a less-busy node. |
| `Router:Strategy` | `least-busy` | How capable nodes are ranked (v2.8): `least-busy` (default, unchanged) or `throughput` (measured tokens/sec, EWMA, load-adjusted). Affinity still wins. See [Fleet operations](#fleet-operations-v28). |
| `Affinity:Persistence` | `none` | Sticky-conversation persistence (v2.12): `none` (in-memory, reset on restart) or `file` (survives a coordinator restart). Affinity keys on the stable node id either way, so a node reconnecting keeps its warm conversations. |
| `Affinity:DataDirectory` | `./data/affinity` | Where the `file` store writes (append-log + periodic snapshot). Container image overrides to `/data/affinity`. |
| `Affinity:SnapshotEveryOps` | `256` | Ops appended before the log is compacted to a snapshot. |
| `Fleet:Profiles:Persistence` | `none` | Node-profile persistence (v3.11): `none` (profiles live as long as this coordinator), `file`, or `postgres` (what an HA pair wants — both hubs read one fleet configuration). A lost profile reverts every node to its own config. See [Configure the fleet](#configure-the-fleet-not-the-boxes-v311). |
| `Fleet:Groups:Persistence` | `none` | **v3.105+** — node groups: `none` (they live as long as this coordinator) or `file` (one `groups.json` under `Fleet:Groups:DataDirectory`, `/data/groups` in the image). See [The fleet page](#the-fleet-page-groups-traffic-and-what-needs-a-hand-v3105). |
| `Fleet:Traffic:SampleSeconds` / `Minutes` | `10` / `60` | **v3.105+** — how often the fleet page's traffic history samples the hub's counters, and how long it keeps them (in memory). |
| `Fleet:Profiles:DataDirectory` | `./data/profiles` | Where the `file` store writes. Container image overrides to `/data/profiles`. |
| `Fleet:Profiles:Postgres:ConnectionString` | — | Required when `Persistence=postgres`. Set via env or user-secrets, never `appsettings.json`. Its own connection string, deliberately not coupled to the vector store's. |
| `Auth:ApiKeys` | `[]` | Accepted client Bearer tokens (constant-time compared). Anonymous, unlimited. |
| `Auth:Clients` | `[]` | Named clients: `{Id, Key, Limits, Collections}`. See [Clients, quotas & usage](#clients-quotas--usage-v27). |
| `Auth:Clients[].Collections` | `null` | Collections this client may touch; exact names or a `prefix*`. `null` = all. See [Multi-tenant collections](#multi-tenant-collections-v213). |
| `Auth:AdminApiKeys` | `[]` | Accepted admin Bearer tokens guarding `/api/admin/*`. Separate from `ApiKeys`. |
| `Auth:RequireAuthForLoopback` | `false` | Force loopback callers to present a token too (applies to client and admin scopes). |
| `Auth:NodeEnrollmentSecret` | _(empty)_ | Shared secret nodes present when joining the hub. Empty disables enrollment. |
| `Fallback:Enabled` | `false` | Cloud burst. See the warning in [Cloud burst](#cloud-burst-v24) before turning this on. |
| `Fallback:BaseUrl` | _(empty)_ | OpenAI-compatible upstream to burst to. |
| `Fallback:ApiKey` | _(empty)_ | Bearer token for the upstream. Env / user-secrets only. |
| `Fallback:Trigger` | `no-node` | `no-node`, or `no-node-or-saturated` to also burst when every capable node is at its declared `MaxConcurrency`. |
| `Fallback:ModelMap` | `{}` | Local model name → upstream model name. **Only mapped models are ever sent upstream.** |
| `Fallback:AllowedModels` | `[]` | Narrower allowlist within the map. Empty = every mapped model. |
| `Fallback:TimeoutSeconds` | `300` | Per-request timeout against the upstream. |
| `Providers:<id>:Enabled` | `true` | Named cloud providers (v3.29). Set `false` to park one without deleting its map. |
| `Providers:<id>:Type` | `openai-compatible` | Or `openrouter` (v3.30), `anthropic` (v3.31) or `gemini` (v3.32). An unknown one fails startup, naming the ones that exist. |
| `Providers:<id>:BaseUrl` | _(empty)_ | Required and absolute when the provider is enabled — except under `openrouter`, `anthropic` and `gemini`, which supply their own and still accept an override. |
| `Providers:<id>:Referer` | _(empty)_ | `openrouter` only (v3.30). Sent as `HTTP-Referer`. It lists you on OpenRouter's public rankings, so it is never defaulted. |
| `Providers:<id>:Title` | _(empty)_ | `openrouter` only (v3.30). Sent as `X-OpenRouter-Title`. Same reasoning as `Referer`. |
| `Providers:<id>:ApiKey` | _(empty)_ | Env (`Providers__<id>__ApiKey`) / user-secrets only. |
| `Providers:<id>:Trigger` | `no-node` | Per provider, not per hub. Same two values as `Fallback:Trigger`. Superseded by `Policy` in v3.33; it still binds, and setting both to different things fails startup. |
| `Providers:<id>:Policy` | _(unset → `Trigger`)_ | v3.33. `no-node`, `no-node-or-saturated`, `prefer` (asked first, fleet as backstop) or `only` (asked always; a node holding that name never serves it). |
| `Providers:<id>:ModelPolicy` | `{}` | v3.33. Local model → its own policy, overriding `Policy`. A key the `ModelMap` does not carry fails startup. |
| `Providers:<id>:ModelMap` | `{}` | Local → upstream model name. **One model may be mapped by exactly one enabled provider; a second mapping fails startup.** |
| `Providers:<id>:AllowedModels` | `[]` | Narrower allowlist within that provider's map. |
| `Providers:<id>:TimeoutSeconds` | `300` | Per-request timeout against that provider. |
| `Providers:<id>:MaxTokens` | `4096` | `anthropic` only (v3.31). That API requires `max_tokens` on every request; a caller's `options.num_predict` overrides this. |
| `Providers:<id>:AnthropicVersion` | `2023-06-01` | `anthropic` only (v3.31). The `anthropic-version` header. Pin it if you need to. |
| `Providers:<id>:ThinkingBudget` | _(unset)_ | `gemini` only (v3.32). Unset keeps the model's own dynamic thinking; `0` turns thinking off where the model allows it. Thinking tokens are billed as output and are **not** in `eval_count`. |
| `Metrics:OpenScrape` | `false` | Whether `GET /metrics` is reachable without an admin key. See [Prometheus `/metrics`](#prometheus-metrics-v210). |
| `Cluster:Enabled` | `false` | Warm-standby HA (v3.0). Off = byte-identical to v2.13. Requires `VectorStore:Provider=postgres`. See [High availability](#high-availability-v30). |
| `Cluster:InstanceId` | _(machine name)_ | Names this hub in the lease row, the logs, `/api/status` and `/metrics`. |
| `Cluster:ConnectionString` | _(empty)_ | Required when `Enabled`. Env / user-secrets only. Its own key, independent of the vector store's and the ledger's. |
| `Cluster:LeaseName` | `default` | Separates two unrelated meshes sharing one database. |
| `Cluster:LeaseTtlSeconds` | `15` | Worst-case failover delay, and the window inside which a partitioned old primary fences itself. |
| `Cluster:RenewIntervalSeconds` | `5` | Renew cadence. Must be ≤ a third of the TTL; startup fails otherwise. |
| `Cluster:Mode` | `standby` | **v3.92+** — `active-active`: every member serves and passes on what its nodes cannot. See [active-active](#active-active-every-coordinator-serves-v392). |
| `Cluster:AdvertiseUrl` | _(empty)_ | **v3.92+** — required with `active-active`: where the other members reach this one. |
| `Cluster:PreferredInstance` | _(empty)_ | **v3.91+** — the hub that should lead whenever healthy; another hands the lease back after `Cluster:FailbackAfterSeconds` (`60`, at least the TTL). See [failback](#one-identity-across-the-cluster-and-failback-v391). |
| `Queue:MaxWaitSeconds` | `30` | How long a request may wait for a saturated fleet before `503`. |
| `Queue:MaxDepth` | `64` | How many requests may wait at once. Past it, an immediate `503`. |
| `Queue:SlotWaitSeconds` | `0` | **v3.74+** — how long a request may wait at the hub while every node holding its model is running all it has [slots](#waiting-for-a-free-slot-v374) for. `0` = off. Past it the request is sent on anyway, never a `503`. |
| `Relay:Enabled` | `false` | **v3.82+** — fetch for this hub's [sealed nodes](#a-sealed-node-v382): `/node/relay/{hf\|ollama-registry\|ollama-library}/…`, behind the node enrollment secret. `Relay:HuggingFace`, `Relay:OllamaRegistry`, `Relay:OllamaLibrary` point at the upstreams (or your mirrors). |
| `Relay:Cache:Enabled` | `false` | **v3.83+** — keep each blob the relay passed on, by its sha256, under `Relay:Cache:DataDirectory` (`./data/relay`; `/data/relay` in the image), within `Relay:Cache:MaxGiB` (200) and `Relay:Cache:KeepFreeGiB` (20). See [The hub keeps what it relayed](#the-hub-keeps-what-it-relayed-v383). |
| `Relay:Supply:Enabled` | `false` | **v3.84+** — answer this hub's sealed nodes from models an admin fetched (`POST /api/admin/supply`) or imported from under `Relay:Supply:ImportDirectory` (`./data/import`; `/import` in the image), kept under `Relay:Supply:DataDirectory` (`./data/supply`; `/data/supply` in the image), without asking the upstream. `Relay:Supply:Only` refuses everything else; `Relay:Supply:HuggingFaceToken` is the hub's own; `Relay:Supply:KeepFreeGiB` (20). See [Models supplied through the coordinator](#models-supplied-through-the-coordinator-v384). |
| `Relay:Releases` | GitHub's release list | **v3.104+** — where `POST /api/admin/supply {"release": "latest"}` fetches a node release from (GitHub's API shape, or a mirror). A node is answered only from the supply, never from here. See [A sealed node updates through its coordinator](#a-sealed-node-updates-through-its-coordinator-v3104). |
| `Audit:Enabled` | `false` | **v3.85+** — append one JSON line per audited request and node event to `Audit:DataDirectory` (`./data/audit`; `/data/audit` in the image), one file per UTC day, kept `Audit:RetentionDays` (90). Never a body, a query string or a key. Read with `GET /api/admin/audit`. See [An audit trail](#an-audit-trail-v385). |
| `Priority:Enabled` | `false` | **v3.86+** — read `Auth:Clients[].Priority` (`essential`, `normal`, `background`). Background work never takes a model's last `Priority:ReserveSlots` (1) free places and waits up to `Priority:BackgroundMaxWaitSeconds` (600). See [Priority classes](#priority-classes-v386). |
| `Priority:MediaMaxOvertakenSeconds` | `1800` | **v3.147+** — how long a queued picture or clip may be overtaken by higher classes; past it, it goes first. Only while `Priority:Enabled`. |
| `Identity:Enabled` | `false` | **v3.87+** — the coordinator issues node certificates (CA under `Identity:DataDirectory`, `./data/identity`; `/data/identity` in the image). `Identity:Require` refuses a node without one; `Identity:CertificateDays` (90), `Identity:TokenMinutes` (60), `Identity:ClockSkewSeconds` (300). On the node: `Coordinator:EnrollmentToken`. See [A certificate per node](#a-certificate-per-node-v387). |
| `Organisations:Enabled` | `false` | **v3.90+** — nodes and clients belong to organisations (`Auth:Clients[].Organisation`, the token's organisation or `Node:Organisation`; unset: `Organisations:Home`, `home`), and `Organisations:Grants` (`{Owner, To, Models, Capabilities}`) say which organisation's clients may use whose nodes. See [Organisations and the grants between them](#organisations-and-the-grants-between-them-v390). |
| `Community:Enabled` | `false` | **v3.136+** — keep [points](#machines-that-work-for-others-and-earn-points-v3136) for the community nodes that answer. `Persistence` `file` (default) or `none`; `DataDirectory` `./data/community` (`/data/community` in the image); `EntrySeconds` `60`; `Rates:PromptPer1K` `0.2`, `Rates:GeneratedPer1K` `1`, `Rates:Models` `[{Model, Multiplier}]` (exact or ending in `*`). Not with `Cluster:Enabled`. |
| `Node:Egress:Probes` | `1.1.1.1:443`, `8.8.8.8:443`, `9.9.9.9:443` | **v3.88+**, node, sealed only — addresses (IP:port) a sealed node tries with a bare TCP connect to check that its machine reaches nothing outside; empty turns the check off. `Node:Egress:CheckMinutes` (15; 0 = only at start), `Node:Egress:TimeoutSeconds` (3). See [Firewall rules for a sealed node](#firewall-rules-for-a-sealed-node-v388). |
| `Images:MaxBatch` | `4` | v3.14. The absolute ceiling on `n`, whatever the size. A batch runs on **one** node. Bound by both hosts from the same section, so a request refused on a hub is refused identically on a solo node. |
| `Images:MaxResponseBytes` | `26214400` | v3.14. An upper-bound estimate (`w × h × 4 × n`) checked *before a step runs*, with the refusal naming the largest `n` that fits. **Clamped by `Tools:MaxAttachmentBytes`** at use, because that cap sizes the mesh's SignalR message limit and exceeding a SignalR limit tears a node's connection down rather than failing a message. Raising one without the other gets you no change, deliberately. **v3.25: it bounds a video too** — there is no `Videos:` section, because two keys for one wire ceiling are two numbers you could raise independently. A clip's size cannot be estimated from its geometry (that is an encoder's output), so what the edge checks instead is that the recipe offers the `(size, seconds)` pair you asked for. |
| `Images:SyncMaxWaitSeconds` | `120` | v3.15. How long `/v1/images/generations` waits for its own job before a `503` naming the async route. **The job keeps running** and the message carries its id — discarding a minute of GPU because an HTTP client got bored is your call, not the hub's. See [A job that takes two minutes](#a-job-that-takes-two-minutes-v315). |
| `Images:Jobs:RetentionSeconds` | `300` | v3.15. How long a finished job's record and image bytes survive, read or not. With `Images:Jobs:Persistence=none` (the default) nothing persists across a restart and **nothing touches disk**. |
| `Images:Jobs:Persistence` | `none` | v3.24. `none` (byte-identical to v3.23) or `file`. Design rule 4's **fourth** recorded exception, and the one that stores user content — so it is off until you turn it on. With `file`, a finished job survives a restart for the rest of its retention window and not one second longer (the window is applied *on load*); a job that was in flight comes back `failed` with reason `hub_restarted` and is **never resumed**, because nothing durable holds a prompt. No `postgres`: image bytes are not row data. An unrecognised value fails startup rather than falling back to `none`, which would silently drop every job on the next restart. |
| `Images:Jobs:DataDirectory` | `./data/images` | v3.24. Where `file` writes: one `{id}.json` record and one `{id}.{n}.bin` per image, unlinked the moment the API says the picture is gone. The images set `/data/images` under their existing `/data` volume. Per instance under `Cluster:Enabled` — a promoted standby does not hold the old primary's pictures. |
| `Images:Jobs:MaxRetainedBytes` | `536870912` | v3.15. Global ceiling on retained results, LRU-evicting **completed** ones and never an in-flight one. Enforced **on insert**, not on a timer — a timer means the ceiling is a suggestion for one sweep interval. An evicted job reads as `expired` with a reason, so arriving late is a `410` that says what happened rather than a `404` that looks like a bug. |
| `Images:Jobs:KeepAfterRead` | `false` | v3.15. Off: a delivered image is dropped immediately. On is the setting that makes this hub briefly an image cache, in those words. |
| `Images:MaxRequestBytes` | `26214400` | v3.18. What one **edit** may send in — the picture and the mask together — refused with a `413` at the edge before anything is buffered onward. A separate key from `MaxResponseBytes` because the two directions are separate risks: outbound is `n` renders of a size you declared, inbound is one upload somebody else chose the size of. Each part is *also* capped by `Tools:MaxAttachmentBytes`. |
| `Images:Jobs:MaxQueueDepth` | `32` | v3.15. How many pictures and clips may wait; with `Priority:Enabled` (v3.147+), how many of the same class or higher. In order of arrival, deliberately: shortest-job-first would let a stream of 4-step requests starve a 50-step one invisibly. Full is `503` + `Retry-After`, the same shape as every other limit here. |
| `Usage:Persistence` | `none` | `none` (in-memory, reset on restart) or `postgres` (append-only table). |
| `Usage:Postgres:ConnectionString` | _(empty)_ | Required when `Persistence=postgres`. Env / user-secrets only. Independent of the vector store's. |
| `Usage:Postgres:Schema` / `:Table` | `inferhub` / `usage_records` | Where the ledger lives. Created on first use. |

### Node configuration

Every node setting lives in `src/InferHub.Node/appsettings.json` and is validated at startup
— a bad value (non-URL coordinator, negative interval, `MaxConcurrency < 1`) stops the
process with a message naming the offending key. Env-var / user-secrets overrides work as
usual (`Coordinator__EnrollmentSecret`, `Node__Name`, etc.).

| Key | Default | Purpose |
|---|---|---|
| `Coordinator:Enabled` | `true` | v3.5. `false` runs the node with no mesh at all — no connection, no heartbeat, and **no required URL**. Off together with `LocalApi:Enabled` fails startup. See [Solo mode](#solo-mode--just-the-node-v35). |
| `Coordinator:Url` | `http://localhost:5080/` | Coordinator base URL (must be absolute http/https). Not required when `Coordinator:Enabled=false`. |
| `Coordinator:Endpoints` | `[]` | HA coordinator list (v3.0). Empty = just `Url`. The node walks the list on each failed connect; a standby refuses the handshake, so rotation is how it finds the leader. See [High availability](#high-availability-v30). |
| `Coordinator:EnrollmentSecret` | _(empty)_ | Shared secret matching the coordinator's `Auth:NodeEnrollmentSecret`. |
| `Coordinator:HeartbeatInterval` | `00:00:10` | How often the node pings the coordinator. |
| `Coordinator:ModelRefreshInterval` | `00:01:00` | How often the node re-reports its model list. |
| `Coordinator:RetryDelay` | `00:00:05` | Wait between reconnect attempts. |
| `Node:Name` | _(machine name)_ | Friendly node name shown in the status page. |
| `Node:DataDirectory` | `null` | Directory for writable node state (the `.inferhub-node-id` file). `null` = next to the executable (content root). Set to e.g. `C:\ProgramData\InferHub\Node` when running as a Windows service under a least-privilege account. |
| `Node:MaxConcurrency` | `null` | Advisory in-flight cap reported to the coordinator (null = unbounded). |
| `Node:Labels` | `{}` | Free-form key/value pairs surfaced on `GET /api/nodes`. |
| `Node:Sealed` | `false` | **v3.82+** — reach nothing outside this network but the coordinator: refuses to start with a door open, and downloads through the hub's `Relay`. See [A sealed node](#a-sealed-node-v382). |
| `Node:Community:Enabled` | `false` | **v3.136+** — answer requests of people you do not know, and [earn points](#machines-that-work-for-others-and-earn-points-v3136). Only requests whose sender accepted it. Never with `Node:Sealed`. |
| `Node:Community:Account` | `null` | **v3.136+** — the `ih1…` account of another machine of yours. `null` = one made here, its key in `<Node:DataDirectory>/community/account.pem`. |
| `Update:Source` | GitHub's release list | **v3.66+** — the release list a node checks. **v3.104+:** `coordinator` = the releases the connected hub supplied, at `/node/relay/releases` (a sealed node only). See [A sealed node updates through its coordinator](#a-sealed-node-updates-through-its-coordinator-v3104). |
| `Node:Models:Include` | `[]` | Whitelist of model names to advertise (empty = all). |
| `Node:Models:Exclude` | `[]` | Names dropped before reporting. |
| `Node:Capabilities:Disabled` | `[]` | v3.8. What this node is **not** routed for — `["chat"]` makes it an embeddings-only box. Subtractive only; disabling both `chat` and `embed` fails startup. See [What a node is for](#what-a-node-is-for-v38). |
| `Node:Vram:BudgetMiB` | `0` | v3.16. Total VRAM to plan around, in MiB. **0 = no gate**, which is v3.15's behaviour exactly. **Declared, not detected**: under WSL2 there are no `/dev/nvidia*` nodes and the host's `nvidia-smi` cannot see the VM's VRAM, so a node that guessed would guess wrong on the most common GPU-with-Docker setup there is. A recipe that cannot fit `Budget − Reserve` is not declared; one that would fit but does not right now waits and then gets a `503` + `Retry-After`. |
| `Node:Vram:ReserveMiB` | `2048` | v3.16. Held back for the inference backend and the display — really about the **second** thing on the card, an `:ollama` container beside the `:diffusion` one. A reserve at or above the budget fails startup: that is not strict, it is a configuration that can never admit anything. |
| `Node:OnDemand:Enabled` | `false` | v3.50. **One GPU service at a time**, for a card that is also your desktop GPU. Ollama and each tool take the card in turn; the holder is released (models unloaded, worker processes stopped) before the next one starts. See [A card that is also your desktop GPU](#a-card-that-is-also-your-desktop-gpu-v350). |
| `Node:OnDemand:ReleaseAfterSeconds` | `30` | v3.50. How long a service keeps the card after its last request. `0` releases the moment it ends. |
| `Node:OnDemand:SwitchWaitSeconds` | `300` | v3.50. How long a request waits for another service to finish with the card before a `503` + `Retry-After`. |
| `Node:OnDemand:BudgetMiB` | `0` | **v3.148+**. The card's size in MiB, as you state it. `0` is one service at a time; above it, services stay side by side while their figures fit. See [Several services on one card](#several-services-on-one-card-freed-by-need-v3148). |
| `Node:OnDemand:Backend:VramMiB` / `:Class` | `0` / `normal` | v3.148+. What the local Ollama takes with this node's models, and how much you want it kept (`interactive` · `normal` · `background`). `0` is the whole card. |
| `Node:OnDemand:Tools:<manifest id>:VramMiB` / `:Class` | — | v3.148+. The same per tool, e.g. `Node__OnDemand__Tools__whisper__VramMiB=2500`. |
| `Backend:Type` | `ollama` | Inference backend selector: `ollama` or `openai`, and since v3.35 `openrouter`, `anthropic` or `gemini`. See [Inference backends](#inference-backends). |
| `Ollama:Endpoint` | `http://localhost:11434/` | Local Ollama URL (absolute http/https). Used when `Backend:Type=ollama`. |
| `Ollama:RequestTimeout` | `00:05:00` | Timeout for a single Ollama call. Matches the coordinator's `Dispatcher:TimeoutSeconds`; raise it for very large models whose cold load is slow. |
| `Ollama:Supervisor:*` | _(off)_ | Keeps the local Ollama alive (v3.4). See [Keeping the local Ollama alive](#keeping-the-local-ollama-alive-v34) for the full table. |
| `LocalApi:Enabled` | `false` | v3.5. Serve the hub's client-facing API from this node. See [Solo mode](#solo-mode--just-the-node-v35). |
| `LocalApi:Urls` | `http://localhost:5081` | Where the local API listens. Not 5080, so a hub and a node can share a laptop. |
| `LocalApi:ApiKeys` | `[]` | Bearer tokens for the local API. **Required** on a non-loopback address unless `AllowAnonymous`. |
| `LocalApi:AllowAnonymous` | `false` | Explicit consent to serve a non-loopback address with no keys. Warns on every boot. |
| `LocalApi:RequireAuthForLoopback` | `false` | Same meaning as the coordinator's key of that name. |
| `LocalApi:MaxWaitSeconds` | `30` | How long a request waits for a concurrency slot before `503`. Only bites when `Node:MaxConcurrency` is set. |
| `LocalApi:Retrieval:Enabled` | `false` | v3.6. RAG configured **on this node, by this node**. **Requires `Coordinator:Enabled=false`; both on fails startup** — that refusal is unchanged in v3.12, which grants a meshed node a corpus only through a profile the hub recorded. See [Retrieval on a standalone node](#retrieval-on-a-standalone-node-v36) and [A corpus on every node](#a-corpus-on-every-node-v312). |
| `LocalApi:Retrieval:DataDirectory` | `./data/retrieval` | Where the corpus lives, for the `local` provider. `/data/retrieval` in the image — mount a volume or it is ephemeral. **No profile can set this**: where bytes land on a box is the operator's. |
| `LocalApi:Retrieval:Provider` | `local` | v3.12. `local` (this box's disk), `qdrant`, or (v3.38+) `postgres`. |
| `LocalApi:Retrieval:Url` | _(empty)_ | v3.12. Where the external engine is, for `qdrant`. Required unless a profile supplies one. Meaningless for `postgres` — see `Postgres:ConnectionString` below. |
| `LocalApi:Retrieval:CredentialRef` | _(empty)_ | v3.12. Which entry of `Credentials` to authenticate the `qdrant` engine with. **No such path for `postgres`** — a connection string already carries its own password; setting this alongside `Provider=postgres` is a startup refusal. |
| `LocalApi:Retrieval:Credentials:{name}` | — | v3.12. Credential name → secret, on **this** box (env: `LocalApi__Retrieval__Credentials__sofia-qdrant`). A coordinator profile can *name* one of these; it can never add one, and a name this node does not have is a refusal rather than an unauthenticated connection. `qdrant` only. |
| `LocalApi:Retrieval:Qdrant:*` | — | v3.12. The hub's `VectorStore:Qdrant:*` keys (`CollectionPrefix`, `TimeoutSeconds`, `HnswM`, `HnswEfConstruct`, `Quantization`, `OnDisk`, `PayloadIndexKeys`, …), same names and meanings — the node runs the same connector, moved into the shared library rather than rewritten. |
| `LocalApi:Retrieval:Postgres:ConnectionString` | _(empty)_ | v3.38. **Required** when `Provider=postgres`. Set via env or user-secrets, never `appsettings.json`. Independent of the coordinator's `VectorStore:Postgres:ConnectionString`. |
| `LocalApi:Retrieval:Postgres:*` | — | v3.38. The hub's `VectorStore:Postgres:*` keys (`Schema`, `TablePrefix`, `AutoCreateExtension`, `AutoCreateSchema`, `Index`, `HnswM`, `HnswEfConstruction`, `EfSearch`, `CommandTimeoutSeconds`), same names and meanings — the node runs the same store, shared via `InferHub.Shared.Postgres` rather than rewritten. |
| `LocalApi:Retrieval:Distance` | `cosine` | `cosine`, `dot` or `l2`, for collections this node creates. |
| `LocalApi:Retrieval:DefaultEmbeddingModel` | `nomic-embed-text` | Resolved against this node's own backend. |
| `LocalApi:Retrieval:Retrieval:*` | — | The phase-24 retrieval keys (`DefaultK`, `MaxRecords`, `OnMissing`, `Mode`, `CandidatesPerBranch`, `Rerank`, `RerankModel`, `RerankCandidates`, `RerankTimeoutSeconds`, `Template`), same names, meanings and defaults as the hub's `VectorStore:Retrieval:*`. |
| `LocalApi:Retrieval:Ingestion:*` | — | The phase-23 ingestion keys (`MaxChars`, `OverlapChars`, `MaxDocumentBytes`, `EmbeddingBatchSize`, `EmbeddingModel`, `MaxRetriesPerBatch`), same as the hub's `Ingestion:*`. |
| `Upstream:BaseUrl` | _(empty)_ | v3.35, was `OpenAi:BaseUrl`. The upstream, e.g. `http://localhost:8000/v1`. **Required when `Backend:Type=openai`** — the node refuses to start without it rather than booting and 500ing on every job. Optional for the three vendor types, which each have a published one; still overridable, for a proxy in front of a vendor. |
| `Upstream:ApiKey` | _(empty)_ | Credential for the upstream, sent the way that vendor's dialect requires (`Authorization: Bearer`, `x-api-key`, `x-goog-api-key`). Env (`Upstream__ApiKey`) or user-secrets only. |
| `Upstream:TimeoutSeconds` | `300` | Timeout for a single upstream call. Same reasoning as `Ollama:RequestTimeout`. |
| `Upstream:Models:Include` | `[]` | Allowlist of upstream models to advertise. **Required** for `openrouter`, `anthropic` and `gemini` (`Node:Models:Include` also satisfies it); optional for `openai`. |
| `Upstream:Models:Exclude` | `[]` | Names dropped before reporting. |
| `Upstream:MaxTokens` | `4096` | v3.35. Anthropic's required `max_tokens` when the caller named none. A ceiling, not a target — a caller's `options.num_predict` always wins. `anthropic` only. |
| `Upstream:AnthropicVersion` | `2023-06-01` | v3.35. Pins the `anthropic-version` header. `anthropic` only. |
| `Upstream:ThinkingBudget` | _(unset)_ | v3.35. `generationConfig.thinkingConfig.thinkingBudget`, sent only when set; `0` disables thinking on the models that allow it. Thinking tokens are billed as output and are **not** in `eval_count`. `gemini` only. |
| `Upstream:Referer` / `Upstream:Title` | _(empty)_ | v3.35. `HTTP-Referer` / `X-OpenRouter-Title`. **Absent unless set** — they list a deployment on OpenRouter's *public* rankings. `openrouter` only. |
| `OpenAi:*` | — | The pre-v3.35 spelling of `Upstream:*`. Still binds and is projected onto it; the same key in both sections with **different** values fails startup naming both. |
| `Tools:Enabled` | `false` | v3.9. Consents to the tool runtime existing. See [Tools on a node](#tools-on-a-node-v39). |
| `Tools:Allowed` | `[]` | v3.9. Manifest ids that may actually run — the second consent, and the ceiling a coordinator can never raise. A manifest not named here is loaded, logged and never started. Naming tools while `Tools:Enabled` is false **fails startup**. |
| `Tools:ManifestDirectory` | `tools` | Where `*.json` manifests are read from. A manifest that fails to load is logged and skipped, never fatal. |
| `Tools:ScratchDirectory` | `data/tools/scratch` | Per-request working directories, deleted in a `finally` — after success and after failure. `/data/tools/scratch` in the images. |
| `Tools:MaxAttachmentBytes` | `26214400` | 25 MB, matching the OpenAI audio API. Over it is a `413` at the edge naming the limit. Also read by the **coordinator** for its own edge. This is the *buffered* ceiling — the bytes arrive on the job. |
| `Tools:MaxStreamedBytes` | `0` (off) | v3.21. The ceiling for an upload that **streams through** the hub instead of being buffered in it. Must be `0` or at least `MaxAttachmentBytes`. Setting it on a node is what makes that node declare `SupportsStreamedAttachments`, which is what the hub filters on before sending it a streamed job. See [Uploads larger than 25 MB](#uploads-larger-than-25-mb-v321) for the trade — no failover, and fields before the file. |
| `Tools:StreamChunkBytes` | `65536` | v3.21. Coordinator-side. How much of a streamed attachment travels in one frame. |
| `Tools:QueueMaxWaitSeconds` | `30` | How long a request waits for a free worker before `503` + `Retry-After`. |
| `Tools:CancelGraceSeconds` | `20` | v3.15. How long a worker gets to honour a `cancel` frame before it is terminated and restarted. Killing it immediately would be simpler and is wrong: a diffusion worker holds weights that took tens of seconds to load, so killing it to abandon **one** job punishes the **next** caller, and it gets worse with every model your catalogue gains. See [A job that takes two minutes](#a-job-that-takes-two-minutes-v315). |
| `Tools:Speech:Voices` | `[]` | v3.55. Voice ids from the catalogue (`python/voices/`) to fetch when missing, e.g. `bg_BG-dimitar-medium`. Nothing is fetched unless named. Each file is checked against its pinned sha256 before it is installed, and the voice is offered when it lands, without a restart. Needs `Tools:AllowModelDownload`. An id that is not letters, digits, `_` and `-` fails startup. |
| `Tools:AllowModelDownload` | `false` | v3.10. May a worker fetch weights it does not have? The **third** consent — `Enabled` is the feature, `Allowed` is these tools, this is reaching the internet from a box you may have air-gapped. `true` in the `:tools` image. With it off, a worker that needs missing weights fails the **job** naming this key and the pre-fetch command. On a sealed node (v3.124+) it fetches through the coordinator's relay, and without a coordinator it is refused at boot. |
| `Tools:MaxStartAttempts` | `3` | Start attempts per `RestartWindow` before a tool's pool gives up, withdraws its capabilities and drops to probing. |
| `Tools:RestartWindow` | `00:10:00` | The budget's window. |
| `Tools:RestartBackoff` | `00:00:10` | Wait before the second and later attempts; doubles each time. |
| `Tools:RecoveryProbeInterval` | `00:01:00` | How often a pool that gave up tries one worker anyway. A success restores its capabilities without a restart. |
| `Tools:MaintenanceInterval` | `00:00:30` | How often idle workers are retired, given-up pools are probed and idle workers are hinted to free what they hold. |
| `Tools:Image:RequireGpu` | `true` | v3.14. The image worker refuses to start with no reachable CUDA device, and names the key to unset. A tool that loads happily on a CPU and then serves four-minute requests is a node the fleet keeps routing to. |
| `Tools:Image:AllowSlowCpu` | `false` | v3.14. Offer the CPU-hostile recipes on a CPU-only box anyway. Your hardware, your call — loud when on. |
| `Tools:Image:RecipeDirectory` | _(worker default)_ | v3.14. Where `python/recipes/*.json` live; `/opt/inferhub/recipes` in the `:diffusion` image. Since v3.16 the **node** reads it too, for three fields only — id, licence, VRAM — because the profile clamp must refuse an oversized or unlicensed recipe with no worker running. |
| `Tools:Image:AcceptedLicenses` | `[]` | v3.16. Licence ids you have read and accepted. A recipe whose `license.permissive` is not `true` is loaded, logged by name and **not started** until its id is here — `sd35-medium` needs `stabilityai-ai-community`, `sdxl-turbo` needs `sai-nc-community`. The **fourth** consent, and a list rather than a boolean so accepting one licence never enables another. A blank entry is ignored, which is how you clear one that came from an image. Not legal advice — a refusal to make that call for you, silently. |
| `Tools:Image:SeamWarnThreshold` | `0.08` | v3.17. Above this, an equirectangular result carries a `seam` warning — the mean absolute difference between its first and last columns, 0–1. A warning and never a failure. `0` silences the warning, not the measurement. It decides whether to *warn* and nothing else: it never triggers a repair. |
| `Tools:Image:SeamRepair` | `off` | v3.23. Which seam repairs a caller may **ask** for here: `off`, `blend`, `diffuse`, `any`. The ceiling `X-InferHub-Image-Seam-Repair` chooses within — nothing repairs by default. `blend` is numpy and costs no steps; `diffuse` is an inpainting pass and costs `int(steps × 0.4)` of them. `diffuse` does not imply `blend`; `any` is both. |
| `Tools:Image:ResidentRecipes` | `1` | v3.16. How many models may be on the card at once. Switching recipes swaps weights inside the **warm** process; more than one resident stops a box that alternates from thrashing. The default is 1 because the expensive default is the one nobody realises they chose. |

### Keeping the local Ollama alive (v3.4+)

Ollama is a young server moving quickly, and sometimes it wedges: the process is alive, the
port still accepts connections, and nothing ever comes back. Until v3.4 that took the whole
node out of the fleet and left it there — connected, heartbeating, reporting no models,
waiting for somebody to notice. The node now notices instead.

```jsonc
"Ollama": {
  "Endpoint": "http://localhost:11434/",
  "Supervisor": {
    "Enabled": true,
    "AutoInstall": false
  }
}
```

It probes `GET /api/version` every `ProbeInterval`, and after `UnhealthyThreshold`
**consecutive** failures it acts. One slow answer is not a fault; a machine that reacts to a
single missed probe spends its life reacting.

| State | How it looks | What it means | What the node does |
|---|---|---|---|
| healthy | answered inside `ProbeTimeout` | fine | nothing |
| unreachable | the socket never opened | not running | **start** it |
| wedged | the socket opened, nothing came back (or a 5xx) | running but stuck | **stop**, then start |

Collapsing the last two is the bug this distinction exists to avoid: `start` on a wedged
process fails on a port that is already bound, and the log then confidently reports a restart
that never happened.

**Restarts are budgeted.** `MaxRestartAttempts` (3) inside `RestartWindow` (10 min), with
`RestartBackoff` (10s, doubling) between them, and a wait of up to `ReadyTimeout` (2 min) for
the restarted server to answer — a service that starts by loading a model is slow, not broken.
Past the budget the node **stops restarting**, logs it once at Error, and **keeps probing**, so
a recovery (a human fixing the driver, the machine finishing whatever it was choking on) is
still noticed and the node re-reports its models on its own. A supervisor that restarts a
server every fifteen seconds never lets a model finish loading, which replaces a fixable outage
with an unfixable one.

**Loopback only.** If `Ollama:Endpoint` is not loopback, or `Backend:Type=openai`, the
supervisor logs one line at startup naming why and never probes again. A shared Ollama serving
four nodes, restarted because *one* node's network hiccuped past `ProbeTimeout`, is a four-node
outage caused by the node with the worst link — and an OpenAI-compatible upstream (vLLM, a
hosted provider) is not ours to bounce at all. The same rule covers containers for free: a node
image cannot restart an Ollama on its host, and its endpoint is by definition not loopback.

**Auto-install is a second, separate opt-in.** `Enabled` consents to restarting a process; it
does not consent to downloading and running an installer. `AutoInstall` fires only when
discovery finds neither a service nor a binary — "not installed", never "not answering" —
**once per process lifetime**, with the exact command written to the log before it runs.
`InstallUrl` points an air-gapped or policy-managed fleet at its own mirror instead of us
reaching the internet from their GPU box.

> **A restart kills whatever was streaming through that node**, and there is no way around it.
> Waiting for the work to drain first would be worse: a single stuck request would pin the node
> in a broken state indefinitely, which is the exact failure this feature exists to end. By the
> time a restart happens, Ollama has not answered a trivial version check in three quarters of
> a minute — that stream was not going to finish. The log line says how many requests were in
> flight, so the cost is recorded rather than hidden.

While the backend is broken the node keeps reporting **zero** models. That is what stops the
coordinator routing inference at it, and it is deliberate: preserving the last known good list
would turn a node-local fault into client-visible timeouts. The report now says *why* it is
empty, so "no models" no longer reads the same as "this box has nothing installed".

> **Since v3.36 the coordinator is told directly, and the difference is what a client hears.**
> An empty model report unroutes a broken node, but at the hub it is indistinguishable from a box
> with nothing installed — so a request for a model whose only node had a dead Ollama came back
> `404 model 'llama3' not found`, which sends you to pull weights that are already on the disk.
> Now the node declares `healthy` / `unreachable` / `wedged` on its heartbeat: the model stays
> listed in `/api/tags`, the request is refused with **`503` naming the backend**, `/api/status`
> and the console show which of the two states it is, and the fix is un-flagged by the next
> heartbeat. Watching is on by default and restarting is not — see `Ollama:Supervisor:Watch`.

| Key | Default | Purpose |
|---|---|---|
| `Ollama:Supervisor:Watch` | `true` | **v3.36+** — probe the backend and report its health to the coordinator. Separate from `Enabled` because *asking* a server whether it is alive is what the next request does anyway, while restarting one needs consent and needs to be local. `Backend:Type=ollama` only, loopback or not; a vendor-typed upstream is never probed (a poll every `ProbeInterval` against a cloud vendor is a billed request). Set `false` for a box that deliberately has no inference server, or to get v3.35 behaviour exactly. |
| `Ollama:Supervisor:Enabled` | `false` | Consents to **restarting** a local Ollama. Loopback + `Backend:Type=ollama` only. |
| `Ollama:Supervisor:ProbeInterval` | `00:00:15` | How often to probe. |
| `Ollama:Supervisor:ProbeTimeout` | `00:00:05` | The probe's own deadline. Deliberately **not** `Ollama:RequestTimeout` — that one waits five minutes for a cold 70B load, and probing over it would take a quarter of an hour to notice a wedge. |
| `Ollama:Supervisor:UnhealthyThreshold` | `3` | Consecutive failures before acting. Any success resets the count. |
| `Ollama:Supervisor:ReadyTimeout` | `00:02:00` | How long a restarted Ollama gets to answer. |
| `Ollama:Supervisor:MaxRestartAttempts` | `3` | Restarts allowed per window. |
| `Ollama:Supervisor:RestartWindow` | `00:10:00` | The window the budget applies over. |
| `Ollama:Supervisor:RestartBackoff` | `00:00:10` | Wait before the second and later attempts; doubles each time. |
| `Ollama:Supervisor:AutoInstall` | `false` | Install Ollama when it is genuinely absent. A separate consent. |
| `Ollama:Supervisor:InstallUrl` | _(official)_ | Mirror to install from. |
| `Ollama:Supervisor:ServiceName` | _(discover)_ | Override the discovered service (`Ollama` / `ollama.service`). |
| `Ollama:Supervisor:ExecutablePath` | _(discover)_ | Override the `ollama` binary found on `PATH`. |

A service manager always wins over spawning: if the `Ollama` Windows service or an
`ollama.service` systemd unit exists, the node restarts it through `sc.exe` / `systemctl`
rather than running `ollama serve` itself — two servers fighting over `:11434` is a worse
outage than the one being fixed. A node running under a **restricted account cannot control a
machine-wide service**; that is reported as one line naming the privilege rather than a stack
trace. See [deploy/windows/README.md](deploy/windows/README.md).

### Running a node as a Windows service

**Since v3.66 the simplest way is the setup** — see [A Windows node from one setup, kept
current](#a-windows-node-from-one-setup-kept-current-v366). What follows is the by-hand path from your own
build; a node installed this way reports new releases but cannot apply them itself.

For an always-on GPU box, run the node as a native Windows service — auto-start on boot,
restart-on-failure recovery, and logging to the Windows Event Log. The service host
(`src/InferHub.Node.WindowsService`) is a thin wrapper that composes the exact same node
services through the shared `AddInferHubNode` root, so it behaves identically to
`dotnet run --project src/InferHub.Node`; only the packaging differs. Dev/console and
Linux node paths are unchanged.

```powershell
# 1. Publish a self-contained single-file host (no .NET runtime needed on the box)
dotnet publish src/InferHub.Node.WindowsService -c Release -r win-x64

# 2. Copy the publish output to C:\Program Files\InferHub\Node, then set the coordinator
#    URL in appsettings.json and the enrollment secret as a machine env var
[Environment]::SetEnvironmentVariable('Coordinator__EnrollmentSecret','shared-node-secret','Machine')

# 3. Install + start the service (run elevated)
./deploy/windows/install-service.ps1 `
  -BinaryPath "C:\Program Files\InferHub\Node\InferHub.Node.Service.exe" -DelayedStart
```

The install script configures automatic (or delayed-auto) start, restart-on-failure
recovery, and a writable data directory (`Node:DataDirectory`, default
`C:\ProgramData\InferHub\Node`) so the node identity file survives under a least-privilege
account. Full runbook — including update/uninstall and virtual-account setup — is in
[deploy/windows/README.md](deploy/windows/README.md).

> The Linux equivalent is the same host pattern with `builder.Services.AddSystemd()` and a
> `.service` unit file — same composition root, different lifetime integration.

## Docker

```bash
cp deploy/docker/.env.example deploy/docker/.env    # set three keys
docker compose -f deploy/docker/docker-compose.yml up -d
```

Published images, built for `linux/amd64` and `linux/arm64` on every `v*` tag, running as a
non-root `app` user:

```
ghcr.io/dev-art-solutions/inferhub-coordinator:2.3.0   (also :2.3, :latest)
ghcr.io/dev-art-solutions/inferhub-node:2.3.0
```

> **⚠ In Docker there is no loopback exemption.** InferHub skips authentication for loopback
> callers, which is why the from-source quickstart lets you `curl localhost` with no key.
> Inside Docker your requests are *not* loopback — they arrive over the bridge network from
> outside the container — so the compose stack **requires real API keys**. That is the safer
> default and we left it alone, but it surprises people coming from bare metal.

The GPU nodes usually want to stay off Docker: they live next to a local Ollama and the node
process is happier native there (that's what the Windows-service host is for). A
containerized coordinator with native nodes dialing out to it is the shape most deployments
end up in. A Postgres overlay (`deploy/docker/compose.postgres.yml`) swaps the vector store
to pgvector. Full runbook: [deploy/docker/README.md](deploy/docker/README.md).

## Vector store

InferHub's vector store is **provider-backed** and off by default — flip
`VectorStore:Enabled` to turn it on, and pick a backend with `VectorStore:Provider`:

- **`local`** (default) — embedded and file-backed in the coordinator, replicated to the GPU
  fleet and self-healing. Zero external services; plain-file backups.
- **`postgres`** (v2.2+) — an external **PostgreSQL + pgvector** database: HNSW-indexed ANN
  search, real transactions, ordinary database backups, and shared access from other apps.
  See [PostgreSQL + pgvector](#postgresql--pgvector-v22) below.
- **`qdrant`** (v3.1+) — an external **Qdrant** database, over its REST API. HNSW search, payload
  filtering, and Qdrant's own snapshots/backups. See [Qdrant](#qdrant-v31) below.

Every endpoint, header, and client call is identical across providers. Embeddings and inline
retrieval always run on the fleet — only the storage engine changes.

### Local provider

The local store is embedded and file-backed. Two layers:

- **Raw store** — an append-only op log (upserts + tombstones) plus periodic compacted
  snapshots, one directory per collection under `VectorStore:DataDirectory`. Plain files
  an operator can copy. This is the **source of truth**.
- **Index** — a queryable structure built from the raw store. In-memory on the hub;
  replicated to node holders (see below). Rebuildable at any time from the raw store.

**Replication & self-healing.** When more than one node is online, each collection is
replicated across `VectorStore:ReplicationFactor` holders (capped at the connected node
count). The coordinator pushes the initial snapshot and forwards subsequent ops over the
existing SignalR link. If a holder drops, the healing loop re-pushes from the raw store to
restore the factor; if the **last** holder drops, the hub-local index keeps answering
reads and the next eligible node is seeded from raw. Node replicas are derived and
disposable — the hub's raw store is the durability anchor.

**Where work happens.** Coordinator orchestrates (owns the raw store, places replicas,
routes queries, heals); nodes compute (embedding + generation on the GPU). Vector search
runs hub-local by default, or on a node replica when one exists.

**Data-plane endpoints** (client scope, `Auth:ApiKeys`):

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/api/vector/{collection}/upsert` | Upsert a record. Accepts a raw `vector` or a `text` field (embedded on a node). |
| `POST` | `/api/vector/{collection}/query` | Top-k search. Same body shape as upsert — raw `vector` or `text`. |
| `POST` | `/api/vector/{collection}/retrieve` | Convenience RAG read (text → embed → search → matches). |
| `GET`  | `/api/vector/{collection}/{id}` | Fetch a single record. |
| `DELETE` | `/api/vector/{collection}/{id}` | Tombstone a record. |
| `POST` | `/api/community/scatter` | A long document [split between machines of different owners](#scattered-work-v3140) (v3.140+). |
| `POST` | `/api/community/names` | What a machine of another owner [would be sent](#names-stay-home-v3141) for a text, with placeholders (v3.141+). |
| `POST` | `/api/embed` (+ `/api/embeddings`) | Drop-in Ollama-shaped embeddings endpoint (independent of the store). |

**Admin-plane endpoints** (admin scope, `Auth:AdminApiKeys`, audited):

| Method | Path | Purpose |
|---|---|---|
| `GET`  | `/api/admin/vector/collections` | List collections + placement (holders per collection). |
| `GET`  | `/api/admin/vector/collections/{collection}` | Detail: collection info, placement, under-replicated flag, per-collection query stats. |
| `POST` | `/api/admin/vector/collections` | Create a collection (`{ "name", "dimension", "distance"? }`). |
| `DELETE` | `/api/admin/vector/collections/{collection}` | Drop a collection. |
| `POST` | `/api/admin/vector/collections/{collection}/rebuild` | Force a heal pass — re-push from the raw store to restore the factor. Returns `409` under the postgres provider (nothing to re-push). |

**Live events.** `GET /api/admin/stream` (the same SSE stream used by the console) now
carries vector lifecycle events alongside node snapshots: `vector.collection.created`,
`vector.collection.dropped`, `vector.replica.assigned`, `vector.replica.lost`,
`vector.heal.started`, `vector.heal.completed`. Each event carries a monotonic
`sequence` and a `data` blob (holder connection id, node id, reason, before/after counts,
etc.). The management console renders these in the "Vector activity" feed.

**Status JSON.** `GET /api/status` grows a `vector` block when the store is enabled — a
`provider` tag (`local` \| `postgres`) plus per-collection record count, dimension, distance,
target vs live replicas, holder node ids, and an `underReplicated` flag. Metrics gains
`vectorReplicasHealed` / `vectorRebuildsFromRaw` / `vectorUnderReplicated` counters plus
`perCollection` query stats (`queries`, `queryLatencyAvgMs`). Under postgres the replica
fields are zeroed and the three heal/replica counters stay flat — there are no node replicas
to count.

### PostgreSQL + pgvector (v2.2+)

Set `VectorStore:Provider` to `postgres` and point the coordinator at a PostgreSQL that has
the [pgvector](https://github.com/pgvector/pgvector) extension. **Pick it when** you already
run Postgres, you want ANN search + transactions + ordinary backups + other apps reading the
same table, or the dataset has outgrown flat-exact search. **Stay local when** you want zero
external services, plain-file backups, and search replicas living on the GPU fleet.

**Schema.** One registry table (`{schema}.collections`) plus one table per collection,
`{schema}.{prefix}{collection}`, with `id text`, `embedding vector(N)`, `payload jsonb`,
`metadata jsonb`, `seq_no bigint`, `updated_at`. A pgvector ANN index (HNSW by default) is
built per the collection's distance metric, and a GIN index backs metadata filters. Score
sign-conventions match the local provider exactly (`cosine`/`dot` higher-is-better,
`l2` lower-is-better), so clients see identical rankings and numbers.

**Honest trade-offs.** Postgres owns durability, so under this provider:

- **no node replication, no self-healing, no node-served vector reads** — search runs in
  Postgres, and the coordinator holds no vector state on disk;
- the **rebuild** admin endpoint returns `409` (nothing to re-push);
- the `vectorReplicasHealed` / `vectorRebuildsFromRaw` / `vectorUnderReplicated` metrics stay
  at zero, and the status `vector` block zeroes the replica fields;
- pgvector's ANN index tops out at **2000 dimensions** — above that, the collection still
  works but falls back to exact scan (logged at creation).

The mesh is intact: **embeddings and inline retrieval still run on the GPU nodes** — only the
storage engine changed.

**Moving an existing deployment here** — see [Migrating between vector
providers](#migrating-between-vector-providers-v33): `inferhub-migrate` copies a populated `local`
or `qdrant` store into Postgres without re-ingesting the original documents.

**Walk-through** (compose stack in [`deploy/postgres/`](deploy/postgres/docker-compose.yml)):

```bash
# 1. A Postgres with pgvector
docker compose -f deploy/postgres/docker-compose.yml up -d

# 2. Point the coordinator at it (env, not appsettings.json) and enable postgres
export VectorStore__Enabled=true
export VectorStore__Provider=postgres
export VectorStore__Postgres__ConnectionString="Host=localhost;Database=inferhub;Username=inferhub;Password=inferhub"
dotnet run --project src/InferHub.Coordinator

# 3. Same API as ever — create, upsert, query
curl -X POST http://localhost:5080/api/admin/vector/collections \
  -d '{"name":"docs","dimension":3,"distance":"cosine"}'
curl -X POST http://localhost:5080/api/vector/docs/upsert \
  -d '{"id":"a","vector":[1,0,0],"metadata":{"lang":"en"}}'
curl -X POST http://localhost:5080/api/vector/docs/query \
  -d '{"vector":[1,0,0],"k":3}'
```

### Qdrant (v3.1+)

Set `VectorStore:Provider` to `qdrant` and point the coordinator at a [Qdrant](https://qdrant.tech).
**Pick it when** you already run Qdrant or want its payload model, filtering and quantization
roadmap. The connector speaks Qdrant's **REST API by hand** — no client package, no gRPC — so, unlike
the pgvector provider, Qdrant adds **zero new dependencies** to InferHub.

**How records map.** Qdrant accepts only an integer or a UUID as a point id, and InferHub ids are
neither (a chunk id is a SHA-256, a document id might be a filename). So each id becomes a
deterministic `UUIDv5` point id, and the real id — with the payload and metadata — is stored in the
point payload. Because the UUID is deterministic, re-ingesting a document still **replaces** its
chunks rather than duplicating them. Nothing you send or read back ever exposes the UUID. Score
sign-conventions match the local provider exactly, proven by a parity test that runs one dataset
through all three engines.

**Honest trade-offs.** Qdrant owns durability, so like Postgres:

- **no node replication, no self-healing, no node-served vector reads** — search runs in Qdrant;
- the **rebuild** admin endpoint returns `409`; the replica metrics stay at zero and the status
  `vector` block reports `"provider":"qdrant"` with zeroed replica fields.

The mesh is intact: **embeddings and inline retrieval still run on the GPU nodes.**

**Hybrid search runs inside Qdrant (v3.2+).** A collection created on 3.2 or later carries a named
dense vector **and** a sparse (lexical) vector, so a `hybrid` retrieval is one Query API round trip
that Qdrant fuses by reciprocal rank fusion — a dense embedding and an exact-term branch ranked at
once, in the engine, instead of the hub stitching two searches together. The sparse vector is
computed on the coordinator from the same tokenizer the local BM25 index uses (so `local` and
`qdrant` agree on the lexical view of a chunk) and is IDF-weighted by Qdrant server-side, so it still
adds **no dependency**. `keyword` mode is now a real sparse-vector search too, not the coarse
phase-33 filter. Default retrieval is still `vector`, so a deployment that sends no headers is
unchanged. A collection created on **3.1 stays dense-only** — it keeps answering vector queries after
you upgrade, and its keyword search stays coarse until it is re-created or re-populated through
`inferhub-migrate` (v3.3), which creates the target collection in the current shape.

**Production knobs (v3.3+).** A Qdrant that is more than a demo wants three things a default
collection does not have, and they are all `VectorStore:Qdrant:` settings applied when a collection
is created:

- **Quantization** — `scalar` stores vectors as int8 (roughly 4× less vector memory), `binary` as one
  bit per dimension (roughly 32×, and materially lossy). This is a **memory-for-recall trade, not a
  free win**: quantized vectors rank approximately. Measure the loss on your own corpus with the
  [eval harness](tools/InferHub.Eval) before deciding it is acceptable — that is what it is for.
- **On-disk vectors** — `OnDisk=true` keeps dense vectors on disk instead of in RAM. For a collection
  larger than the memory you will give it, this is the difference between running and not; the cost
  is disk reads on the search path. Pairs naturally with quantization, whose small vectors stay
  resident.
- **Payload indexing** — `PayloadIndexKeys` (default `["documentId"]`) builds a Qdrant payload index
  per metadata key at collection creation. Ingestion's document scans and filtered deletes are all
  payload filters, and an unindexed payload filter is a full scan: cheap on a demo collection, the
  difference between a second and a minute on a real one.

Existing collections are untouched by any of these — they apply at creation, so re-create or migrate
a collection to adopt them.

**Remote Qdrant needs a key, and InferHub says so.** Qdrant ships unauthenticated, which is fine on
localhost and a data leak anywhere else: anything that can reach the port can read and delete your
vectors *and the chunk text stored with them*. Point the coordinator at a non-loopback `Url` with no
`ApiKey` and it **warns at startup** with that sentence. It is a warning and not a refusal on
purpose — a private network with its own controls is a legitimate deployment, and refusing to boot
would be us overruling an operator about their own network. TLS is just an `https://` `Url`.

**Walk-through** (compose stack in [`deploy/qdrant/`](deploy/qdrant/docker-compose.yml)):

```bash
# 1. A Qdrant
docker compose -f deploy/qdrant/docker-compose.yml up -d

# 2. Point the coordinator at it (ApiKey via env, never appsettings.json)
export VectorStore__Enabled=true
export VectorStore__Provider=qdrant
export VectorStore__Qdrant__Url="http://localhost:6333"
dotnet run --project src/InferHub.Coordinator

# 3. Same API as ever — create, upsert, query
curl -X POST http://localhost:5080/api/admin/vector/collections \
  -d '{"name":"docs","dimension":3,"distance":"cosine"}'
curl -X POST http://localhost:5080/api/vector/docs/upsert \
  -d '{"id":"a","vector":[1,0,0],"metadata":{"lang":"en"}}'
curl -X POST http://localhost:5080/api/vector/docs/query \
  -d '{"vector":[1,0,0],"k":3}'
```

### Migrating between vector providers (v3.3+)

Every release since the store became pluggable carried the same caveat: switching providers on a
populated deployment meant re-ingesting from the original documents — awkward advice from a system
that deliberately **does not keep** your original documents. [`inferhub-migrate`](tools/InferHub.Migrate)
deletes that caveat. It reads every chunk *and vector* out of one provider and writes them into
another: `local` ↔ `postgres` ↔ `qdrant`, any pair, either direction.

```bash
# Dry run first: what would be copied, and where.
dotnet run --project tools/InferHub.Migrate -- \
  --from local:./data/vectors --to qdrant:http://localhost:6333 --dry-run

# Then for real.
dotnet run --project tools/InferHub.Migrate -- \
  --from local:./data/vectors --to qdrant:http://localhost:6333
```

Each side is either a **provider shorthand** (`local:./data/vectors`, `qdrant:http://localhost:6333`,
`postgres:Host=…`) or the **path to a JSON config file** holding a `VectorStore` section — a
coordinator's own `appsettings.json` will do, which is the honest way to migrate with the exact
settings the hub uses. A secret on a command line ends up in shell history, so prefer the file form
when a connection string or an API key is involved (`--from-key` / `--to-key` exist for the Qdrant
key when you'd rather not).

| Flag | Purpose |
|---|---|
| `--from` / `--to` | Provider shorthand or JSON config path. **Required.** |
| `--collection <name>` | Copy just this one collection (default: all of them). |
| `--dry-run` | Report the plan and write nothing. |
| `--batch-size <n>` | Records read per page (default 256). |
| `--parallel <n>` | Concurrent upserts into the target (default 4). |
| `--from-key` / `--to-key` | Qdrant API key for that side. |

**What it does and does not do.**

- It creates each collection on the target with the **same dimension and distance**, then streams
  records across in pages. A target collection that already exists with a *different* shape is
  **skipped with a reason**, not half-filled.
- **Re-running is safe.** Chunk ids are deterministic (v2.5), so a second run overwrites rather than
  duplicating, and an interrupted run is resumed by simply running it again.
- **It never deletes.** A record in the target that is not in the source is left alone: a migration
  tool that removes data nobody asked it to remove is a worse failure than one that leaves a stale
  record behind.
- It reports the target's own record count per collection at the end, and **exits non-zero** if any
  collection was skipped or came up short. "The upserts returned" is not the same claim as "the data
  is there."
- It is a **separate console tool and is not in the images** — moving data between stores is an
  operator's deliberate action, never something a running coordinator should do to itself.
- Migrating *into* Qdrant creates collections in the current (v3.2+) hybrid shape, so this is also
  how a dense-only collection created on v3.1 gains server-side hybrid search.

**One surprise worth naming:** Qdrant stores the **unit-normalised** vector in a `cosine` collection
(under `dot` and `l2` it stores exactly what you sent). So a cosine collection migrated *out of*
Qdrant carries normalised vectors — same direction, length 1. That is safe, because cosine is
scale-invariant and the target returns the same ids in the same order with the same scores; it is
called out here only so that nobody diffing raw floats across a migration concludes the copy broke.

### Document ingestion (v2.5+)

The vector store has existed since v1.5 and inline retrieval since v2.0, but until v2.5 you had to
*fill* the store yourself — with pre-computed vectors, or text pasted in by hand. Ingestion closes
the loop: upload a document and the coordinator extracts its text, chunks it, embeds the chunks **on
the GPU fleet** (the same dispatcher that serves `/api/embed` — the coordinator has no embedding path
of its own), and writes them to whichever vector store you configured.

```bash
# The collection must exist first — its dimension has to match your embedding model.
curl -X POST http://your-coordinator:5080/api/admin/vector/collections \
  -H "Authorization: Bearer YOUR_ADMIN_KEY" \
  -d '{"name":"handbook","dimension":768,"distance":"cosine"}'

# Then upload. Text, Markdown, HTML, JSON, PDF.
curl -X POST http://your-coordinator:5080/api/collections/handbook/documents \
  -H "Authorization: Bearer YOUR_API_KEY" \
  -F file=@employee-handbook.pdf
```

```json
{ "documentId": "employee-handbook.pdf", "collection": "handbook", "status": "ingested",
  "chunks": 214, "chunksEmbedded": 214, "bytes": 1048576, "contentHash": "48096003…" }
```

| Endpoint | Purpose |
|---|---|
| `POST /api/collections/{c}/documents` | Upload. `multipart/form-data` (`file`, optional `id`, `metadata`, `model`) **or** JSON (`{ id?, text, metadata? }`). |
| `GET /api/collections/{c}/documents` | List: id, chunk count, bytes, content hash, ingested-at, status. |
| `GET /api/collections/{c}/documents/{id}/chunks` | The chunks themselves, in order, with page numbers. |
| `DELETE /api/collections/{c}/documents/{id}` | Removes every chunk of that document. |

These are guarded by the **client** key (`Auth:ApiKeys`), not the admin key. Ingesting is a client
action, and forcing an admin key on it would push people toward using one key for everything.

**Four decisions worth knowing about, because they are the ones that would have been easy to get
wrong:**

- **⚠ There is no OCR, and there never will be.** A PDF whose text layer is empty or near-empty is
  **rejected** with an error saying it looks like a scan. It would have been easy to bolt on an OCR
  pass that *usually* works — but a bad extraction does not fail. It succeeds, quietly, and fills
  your corpus with near-gibberish that retrieves plausible nonsense, surfacing months later as a
  model that is subtly and unaccountably wrong. If a document genuinely needs OCR, that is a
  decision its owner should make deliberately, with a tool they chose, before it reaches InferHub.
- **Your file is not kept.** Chunk text, a content hash and metadata. Not the document. A retrieval
  system that also quietly becomes a document store has two sources of truth and a data-retention
  question its owner never agreed to answer. If you need the original, you already have it.
- **Re-ingesting is idempotent.** Chunk ids derive from the document id and the chunk index, so
  uploading a revision *replaces* its chunks rather than layering a second copy underneath the
  first — including sweeping the tail chunks when the revision is shorter. Upload the identical
  bytes twice and the second call does no work and returns `"status": "unchanged"`.
- **A partial ingest is a failure and says so.** If the fleet goes away mid-document, the response is
  **HTTP 500** with `"status": "partial"` and the chunk counts. The chunks that landed are real and
  visible, the document lists as `partial`, and re-posting the same bytes *resumes* rather than
  no-ops. A half-ingested document that claims success is worse than a failure.

Ingestion is provider-agnostic: it works identically under the file-backed local store (where the new
chunks replicate to your nodes through the usual path) and under PostgreSQL + pgvector. The admin
console gained a **Documents** panel — pick a collection, drop a file, watch the chunk count climb,
preview chunks, delete a document.

**Configuration** (`Ingestion` section; all optional):

| Key | Default | Purpose |
|---|---|---|
| `MaxChars` | `1200` | Target chunk size in characters. |
| `OverlapChars` | `150` | Tail context repeated at the head of the next chunk. |
| `MaxDocumentBytes` | `26214400` | Upload ceiling (25 MB). Above ~30 MB you must also raise Kestrel's `MaxRequestBodySize`. |
| `EmbeddingBatchSize` | `16` | Chunks embedded per batch — and the cap on chunks in flight, so a 300-page PDF cannot starve interactive chat. |
| `EmbeddingModel` | *(empty)* | Falls back to `VectorStore:DefaultEmbeddingModel`. |
| `MaxRetriesPerBatch` | `3` | Attempts per batch before the document is marked `partial`. |

### Retrieval-augmented inference

`/api/chat` and `/api/generate` accept optional headers that opt a normal request
into retrieval. Without a header the request is byte-for-byte unchanged — same body,
same routing, same streaming contract.

| Header | Purpose |
|---|---|
| `X-InferHub-Retrieve` | Collection name to retrieve from. Presence enables RAG. |
| `X-InferHub-Retrieve-K` | Top-k override (clamped to `VectorStore:Retrieval:MaxRecords`). |
| `X-InferHub-Retrieve-Model` | Embedding model override (defaults to `VectorStore:DefaultEmbeddingModel`). |
| `X-InferHub-Retrieve-Mode` | `vector` (default) \| `keyword` \| `hybrid`. Unknown value → `400`. **(v2.6+)** |
| `X-InferHub-Rerank` | `true` to run an opt-in LLM rerank pass over the candidates. **(v2.6+)** |

The coordinator extracts the query text (last user message for chat; `prompt` for
generate), dispatches an embed job to a node, searches the collection (node replica
if available, hub-local otherwise), assembles an augmented prompt via
`VectorStore:Retrieval:Template` (the literal `{context}` placeholder is replaced by
the retrieved records rendered as `[id] text` — text is drawn from `payload.text`,
then `payload.content`, then the raw payload), and dispatches the generation to a
node. The response is Ollama-shaped and unaltered; the retrieved sources come back
as a JSON array in `X-InferHub-Sources`.

**⚠ `X-InferHub-Sources` changed shape in v2.5.0.** It used to carry bare chunk ids
(`["a1b2…", "c3d4…"]`); it now carries objects that name where each chunk came from:

```
X-InferHub-Sources: [{"id":"5d981c…","documentId":"employee-handbook.pdf","page":1},
                     {"id":"0b72c7…","documentId":"policy.md"}]
```

A chunk id on its own identifies the row we retrieved but tells the reader nothing
about *where the answer came from*, and a citation that cannot name a document and a
page is not a citation. `documentId` and `page` are omitted — not null — for records
written straight through `/api/vector`, which never had a document.

**Where work happens.** Only orchestration and hub-local search live on the
coordinator. Embedding and generation are both dispatched to nodes — the mesh does
the heavy compute, exactly as with a bare `/api/chat` call. Rule #7 stays intact:
the augmented request body is assembled in-flight and forgotten.

**Failover.** Pre-stream failover still covers the generation job. A failed embed
or search surfaces via `VectorStore:Retrieval:OnMissing`: `error` returns
`424 Failed Dependency` with a message; `passthrough` runs the original request
unchanged and omits the sources header.

Example — a chat call grounded in the `docs` collection:

```bash
curl http://your-coordinator:5080/api/chat \
  -H "Authorization: Bearer YOUR_API_KEY" \
  -H "X-InferHub-Retrieve: docs" \
  -H "X-InferHub-Retrieve-K: 4" \
  -d '{"model":"llama3","messages":[{"role":"user","content":"What is InferHub?"}],"stream":false}'
```

### Hybrid search & reranking (v2.6+)

Pure vector search is excellent at "what is this about" and poor at "find the exact
thing I named" — ask for an error code, a SKU, or a surname and cosine similarity
returns the general topic, not the line you wanted. v2.6 adds two answers, both
per-request and both off by default:

- **Retrieval modes** via `X-InferHub-Retrieve-Mode`: `keyword` is classic BM25 over
  the same chunks; `hybrid` runs vector **and** keyword and fuses the two result lists
  by **Reciprocal Rank Fusion** (by rank, not by blending scores that live on different
  scales). Hybrid is the one you usually want — it recovers the exact-match case without
  giving up the semantic one. Keyword search is provider-native (Postgres full-text under
  `postgres`, an in-memory BM25 index under `local`, an IDF-weighted sparse vector under
  `qdrant`) and added **zero dependencies**. Under `qdrant` (v3.2+) the fusion itself runs
  **server-side** — one Query API round trip instead of two branches fused on the hub.
- **Reranking** via `X-InferHub-Rerank: true`: an opt-in pass that hands the top candidates to a
  reranker and reorders them. It costs a round trip, so it is off unless asked, hard-capped by
  `Retrieval:RerankCandidates` and `Retrieval:RerankTimeoutSeconds` — past the timeout the
  un-reranked order is kept. Nothing is retained (rule #7). Two implementations, chosen by
  `Retrieval:Rerank`: `llm` (v2.6+) prompts a chat model already on your fleet with a scoring
  prompt; `cross-encoder` (v3.45+) routes to a dedicated reranker [tool worker](#tools-on-a-node-v39)
  instead — see below.

```bash
curl http://your-coordinator:5080/v1/chat/completions \
  -H "Authorization: Bearer YOUR_API_KEY" \
  -H "X-InferHub-Retrieve: handbook" \
  -H "X-InferHub-Retrieve-Mode: hybrid" \
  -d '{"model":"llama3","messages":[{"role":"user","content":"What does error E-4021 mean?"}]}'
```

Defaults stay `vector` with no rerank, so a deployment that sends no headers and changes
no config behaves **byte-identically to v2.5**. And "hybrid improves retrieval" is an
empirical claim, so v2.6 ships an evaluation harness in the same release —
[`tools/InferHub.Eval`](tools/InferHub.Eval) runs a golden set against a live coordinator in
every mode and reports Recall@k, MRR, nDCG@k and latency. Run it on your own corpus; that is
the only number that is about you.

There is also a query playground in the admin console (and `POST /api/collections/{c}/search`
behind it) that shows what each mode retrieves for a query, side by side — the most useful
thing to look at when a corpus is retrieving badly.

### A dedicated cross-encoder reranker (v3.45+)

The LLM reranker above works, but it prompts a model that was never trained to score passages and
costs a full chat round trip to do it. `Retrieval:Rerank=cross-encoder` routes reranking to a real
cross-encoder instead — `sentence-transformers`' `CrossEncoder`, which loads BAAI's `bge-reranker`
family directly — running as a [tool worker](#tools-on-a-node-v39) on the fleet, same shape as
Whisper and Piper:

```jsonc
"Retrieval": {
  "Rerank": "cross-encoder",
  "RerankModel": "bge-reranker-v2-m3"   // required — no chat-model fallback under this mode
},
"Tools": { "Enabled": true, "Allowed": ["rerank"] }
```

Four models ship in the `rerank` manifest: `ms-marco-minilm-l6` (small, English, a reasonable CPU
default), `bge-reranker-base`, `bge-reranker-large` and `bge-reranker-v2-m3` (multilingual). It lives
in the existing `:tools` image alongside Whisper and Piper — no new image — but is the first
dependency in that image to pull in `torch`, and it is the largest single addition `requirements-tools.txt`
has taken since the image existed; skip it if you never turn `Rerank=cross-encoder` on.

Nothing about the LLM reranker changed: `Retrieval:Rerank` unset, `none`, or `llm` behaves exactly as
it did before this section existed. `RerankModel` under `cross-encoder` must name a model the tool
actually serves — a chat model there simply never routes, which the reranker treats like "no node
holds it": logged, original order kept, nothing thrown.

### Vector configuration

Coordinator keys (all under `VectorStore:`):

| Key | Default | Purpose |
|---|---|---|
| `VectorStore:Enabled` | `false` | Master switch. Off = no persisted state, old contract. |
| `VectorStore:Provider` | `local` | Backend: `local` (file-backed, replicated) \| `postgres` (external pgvector, **v2.2+**) \| `qdrant` (external, **v3.1+**). |
| `VectorStore:DataDirectory` | `./data/vectors` | Raw store + snapshots on the coordinator. Local provider only. |
| `VectorStore:Distance` | `cosine` | Default similarity metric (`cosine` \| `dot` \| `l2`). |
| `VectorStore:ReplicationFactor` | `2` | Target node replicas per collection (capped at connected node count). Local provider only. |
| `VectorStore:DefaultEmbeddingModel` | `nomic-embed-text` | Model used when a text upsert/query omits one. |
| `VectorStore:SnapshotEveryOps` | `5000` | Ops appended before a compacted snapshot is written. |
| `VectorStore:Retrieval:DefaultK` | `4` | Top-k when a request opts into retrieval. |
| `VectorStore:Retrieval:MaxRecords` | `8` | Hard cap on injected records per request. |
| `VectorStore:Retrieval:OnMissing` | `error` | `error` \| `passthrough` when retrieval can't run. |
| `VectorStore:Retrieval:Template` | _(see below)_ | Prompt template applied to retrieved context; must contain `{context}`. |
| `VectorStore:Retrieval:Mode` | `vector` | Default mode: `vector` \| `keyword` \| `hybrid`. **(v2.6+)** |
| `VectorStore:Retrieval:CandidatesPerBranch` | `20` | Candidates each branch fetches before RRF fusion in hybrid mode. **(v2.6+)** |
| `VectorStore:Retrieval:Rerank` | `none` | Default reranker: `none` \| `llm` **(v2.6+)** \| `cross-encoder` **(v3.45+)**. |
| `VectorStore:Retrieval:RerankModel` | _(request model)_ | Chat model for `llm`; **required**, no fallback, for `cross-encoder` — must name a model the reranker tool serves. |
| `VectorStore:Retrieval:RerankCandidates` | `20` | Max candidates sent to the reranker in one round trip. **(v2.6+)** |
| `VectorStore:Retrieval:RerankTimeoutSeconds` | `20` | Reranker timeout; past it the un-reranked order is used. **(v2.6+)** |
| `VectorStore:Healing:DebounceMilliseconds` | `750` | Debounce for fleet-change-driven heal passes. |
| `VectorStore:Healing:IdleSweepSeconds` | `15` | Idle interval refreshing the under-replicated gauge. |

Postgres provider keys (all under `VectorStore:Postgres:`, used only when `Provider=postgres`) **(v2.2+)**:

| Key | Default | Purpose |
|---|---|---|
| `VectorStore:Postgres:ConnectionString` | _(empty)_ | Npgsql connection string. **Required.** Set via env (`VectorStore__Postgres__ConnectionString`) or user-secrets — never commit it. |
| `VectorStore:Postgres:Schema` | `inferhub` | Schema holding the registry and per-collection tables (`^[a-z_][a-z0-9_]*$`). |
| `VectorStore:Postgres:TablePrefix` | `vec_` | Prefix for per-collection tables (`^[a-z_][a-z0-9_]*$`). |
| `VectorStore:Postgres:AutoCreateExtension` | `true` | Run `CREATE EXTENSION IF NOT EXISTS vector` at startup. Set `false` if a DBA pre-installed it. |
| `VectorStore:Postgres:AutoCreateSchema` | `true` | Run `CREATE SCHEMA IF NOT EXISTS` at startup. |
| `VectorStore:Postgres:Index` | `hnsw` | ANN index: `hnsw` \| `ivfflat` \| `none` (exact scan). |
| `VectorStore:Postgres:HnswM` | `16` | HNSW `m` build parameter. |
| `VectorStore:Postgres:HnswEfConstruction` | `64` | HNSW `ef_construction` build parameter. |
| `VectorStore:Postgres:EfSearch` | `40` | Per-query `hnsw.ef_search` (higher = better recall, slower). |
| `VectorStore:Postgres:CommandTimeoutSeconds` | `30` | Npgsql command timeout. |
| `VectorStore:Postgres:MaxPoolSize` | `20` | Max pool size, applied if the connection string doesn't set one. |

Qdrant provider keys (all under `VectorStore:Qdrant:`, used only when `Provider=qdrant`) **(v3.1+)**:

| Key | Default | Purpose |
|---|---|---|
| `VectorStore:Qdrant:Url` | _(empty)_ | Qdrant REST base URL, e.g. `http://localhost:6333`. **Required.** `https://` for TLS. |
| `VectorStore:Qdrant:ApiKey` | _(empty)_ | Sent as the `api-key` header. Set via env (`VectorStore__Qdrant__ApiKey`) or user-secrets — never commit it. A non-loopback `Url` without one **warns at startup**. **(v3.3+)** |
| `VectorStore:Qdrant:TimeoutSeconds` | `30` | HTTP timeout. |
| `VectorStore:Qdrant:CollectionPrefix` | `inferhub_` | Prefix on the Qdrant collection name, so a shared Qdrant can host other apps' collections (`^[a-z_][a-z0-9_]*$`). |
| `VectorStore:Qdrant:UpsertBatchSize` | `128` | Points per upsert request. |
| `VectorStore:Qdrant:OverFetchMultiplier` | `4` | Filtered-ANN over-fetch multiple, trimmed back to `k`. |
| `VectorStore:Qdrant:HnswM` | `16` | HNSW `m` build parameter for new collections. |
| `VectorStore:Qdrant:HnswEfConstruct` | `64` | HNSW `ef_construct` build parameter for new collections. |
| `VectorStore:Qdrant:EfSearch` | _(Qdrant default)_ | Per-query HNSW `ef` (higher = better recall, slower). |
| `VectorStore:Qdrant:Quantization` | `none` | `none` \| `scalar` (int8, ~4× less vector memory) \| `binary` (~32×, lossy). A memory-for-recall trade — measure it. Applied at collection creation. **(v3.3+)** |
| `VectorStore:Qdrant:OnDisk` | `false` | Store dense vectors on disk instead of RAM. Applied at collection creation. **(v3.3+)** |
| `VectorStore:Qdrant:PayloadIndexKeys` | `["documentId"]` | Metadata keys to build a payload index on at collection creation. Empty list = index nothing. **(v3.3+)** |

Node keys (all under `Vector:`, only used when the node holds a replica — local provider):

| Key | Default | Purpose |
|---|---|---|
| `Vector:ReplicaDirectory` | `./data/vector-replicas` | Where a node persists assigned replicas so a restart doesn't require a full re-push. |

**Scaling note.** The local index is a flat (exact) cosine/dot/l2 search — small,
zero-dependency, correct. When a dataset outgrows flat exact, the `IVectorStore` seam is where
an approximate-nearest-neighbour strategy plugs in — and as of v2.2 that seam is **proven by a
second implementation**: the `postgres` provider serves HNSW-indexed ANN search from pgvector.
The dependency was a conscious, provider-scoped decision, not smuggled in.

**Multi-coordinator note.** Under the `postgres` provider the durable truth already lives
outside any one coordinator, which is what makes [high availability](#high-availability-v30)
possible from v3.0. Under `local` the raw store is per-hub: cross-hub raw-store replication is
still future work, so a `local` deployment stays single-coordinator.

## Status & observability

A read-only status page lives at `/` (and `/status`). It auto-refreshes and shows the
fleet — connected nodes, their reported models, live in-flight counts, eviction history,
and failover stats. For fleet operations (cordon, drain, deregister) use the
[management console](#management-console--admin-api) at `/console`.

`GET /api/status` returns the same data as JSON:

```json
{
  "coordinatorVersion": "1.0.0",
  "nowUtc": "2026-06-18T12:00:00+00:00",
  "uptimeSeconds": 4321.5,
  "nodes": [ { "nodeId": "...", "name": "...", "inFlight": 0, "localInFlight": 0, "modelCount": 4, "ageSeconds": 1.2 } ],
  "models": [ { "name": "llama3", "digest": "...", "size": 4661211808 } ],
  "metrics": {
    "requestsTotal": 142, "requestsInFlight": 1, "requestsCompleted": 138,
    "requestsFailed": 3, "failoversAttempted": 2, "failoversSucceeded": 2,
    "nodesEvicted": 1, "perNode": [ … ]
  }
}
```

`GET /health` stays unauthenticated for monitoring.

### Prometheus `/metrics` (v2.10+)

`GET /metrics` returns the Prometheus text exposition format. It **measures nothing new** —
every number was already on `/api/status` and the status page; this gives them a history, a
graph and an alert. `/api/status` is unchanged.

```bash
curl -H "Authorization: Bearer $INFERHUB_ADMIN_KEY" http://localhost:5080/metrics
```

```
# HELP inferhub_node_tokens_per_second Measured decayed tokens/second per node and model (EWMA).
# TYPE inferhub_node_tokens_per_second gauge
inferhub_node_tokens_per_second{node="gpu-1",model="llama3"} 42.5
```

What is exposed, all namespaced `inferhub_*`:

| Area | Series |
|---|---|
| Fleet | `requests_total`, `requests_in_flight`, `requests_completed_total`, `requests_failed_total`, `failovers_attempted_total`, `failovers_succeeded_total`, `nodes_evicted_total`, `openai_requests_total`, `uptime_seconds`, `build_info{version}` |
| Cloud burst | `fallback_dispatched_total`, `fallback_last_model{model}`, and since v3.29 `provider_dispatched_total{provider}`, `provider_last_model{provider,model}` — the same events, attributed |
| Per node (`node=`) | `node_up{node,name}`, `node_cordoned`, `node_models`, `node_local_in_flight`, `node_seconds_since_heartbeat`, `node_requests_total`, `node_requests_in_flight`, `node_requests_completed_total`, `node_requests_failed_total`, `node_tokens_per_second{node,model}` |
| Vector (`collection=`) | `vector_replicas_healed_total`, `vector_rebuilds_from_raw_total`, `vector_under_replicated`, `collection_queries_total`, `collection_query_latency_avg_ms`, `collection_documents_ingested_total`, `collection_chunks_embedded_total`, `collection_ingestion_failures_total` |
| Queue | `queue_depth`, `queue_queued_total`, `queue_admitted_total`, `queue_timed_out_total`, `queue_rejected_total`, `queue_wait_median_ms` |
| Named clients (`client=`) | `client_requests_in_flight`, `client_requests_last_minute`, `client_tokens_last_minute`, `client_tokens_today`, and `client_limit_*` for each configured limit |
| Cluster (`instance=`, v3.0+) | `cluster_active` (1 = holds the lease), `cluster_fence` (acquisition counter — a change means leadership moved). Absent entirely unless `Cluster:Enabled`. Alert on `sum(inferhub_cluster_active) != 1`. |
| Capabilities (`capability=`, v3.13+) | `capability_nodes`, `capability_models` |
| Tools (`node=`, `tool=`, v3.13+) | `tool_requests_total{outcome}`, `tool_workers{state}`, `tool_pool{state}` |
| Audio (`kind=`, `model=`, v3.13+) | `audio_seconds_total` (transcription), `audio_characters_total` (synthesis) |
| Profiles / node corpora (v3.13+) | `profile_state{profile,state}`, `node_corpus_records{node,collection}` |

**Auth: the admin key, not a client key.** `/metrics` is operational like `/health`, but
unlike `/health` it exposes node names, model names, client ids and the shape of your
traffic — so it sits behind `Auth:AdminApiKeys` by default and is deliberately *not* under
the bearer inference guard. A scraper is not a client, and giving a monitoring system a token
that can spend GPU time would be the wrong trade. On a trusted network, `Metrics:OpenScrape=true`
drops the guard on this one endpoint (it does not open `/api/admin/*`).

Counts only, never content: the client series come from the in-memory admission windows, the
same source `/api/admin/clients` reads. The usage ledger is append-only history and is never
read to drive anything.

Absence is meaningful. An unmeasured `(node, model)` has **no** `node_tokens_per_second`
series rather than a zero — the router treats an unmeasured node as *average*, and a 0 on a
dashboard would be a lie that invites an alert. Same for a client limit that is unset, for
the queue's median before anything has ever queued, and (v3.13+) for a capability nobody serves, a
tool nobody loaded, a profile nobody wrote and a corpus nobody assigned.

A ready-made Prometheus + Grafana overlay with a starter dashboard ships in
[`deploy/docker/compose.observability.yml`](deploy/docker/compose.observability.yml) — see the
[deploy runbook](deploy/docker/README.md#observability--prometheus--grafana).

Written by hand, like the NDJSON and SSE framing before it: the exposition format is
`# HELP` / `# TYPE` / `name{labels} value`, and `prometheus-net` would have been a permanent
dependency in exchange for code that fits on a screen. **Zero new dependencies.**

### OTLP push exporter (v3.46+)

No Prometheus server to scrape you? `/metrics`'s own numbers can instead be **pushed** to any
OTLP-compatible collector — Grafana Alloy, the reference `otelcol`, Honeycomb, Datadog's agent —
on an interval, opt-in and off by default:

```json
"Observability": {
  "Otlp": {
    "Enabled": true,
    "Endpoint": "http://otel-collector:4318",
    "IntervalSeconds": 30,
    "Headers": { "x-honeycomb-team": "your-ingest-key" }
  }
}
```

It is the **same** numbers `/metrics` serves, reformatted rather than remeasured: a background loop
reads `/metrics`'s own exposition text back out and `POST`s it as an OTLP/HTTP JSON payload to
`{Endpoint}/v1/metrics`. No OpenTelemetry SDK and no gRPC — the JSON encoding is a documented OTLP
wire format this hub already speaks by hand, the same call made for the Qdrant connector.
**Zero new dependencies.** `Enabled=false` (the default) means zero new HTTP calls and byte-for-byte
the same behaviour as every earlier release. A push that fails is logged and dropped — there is no
retry queue, since a stale number sent late is not "caught up," it is the past reported as now.
Histogram series (image/video job durations) are not sent yet.

## Management console & admin API

A browser console at `/console` (alias for `/console.html`) lets an operator drive the
fleet — not just watch it. It is built from the same dark-theme HTML/CSS/JS as the status
page (no build toolchain, no React) and uses the same admin endpoints any script can call.

**What you can do**

- **Cordon / Uncordon** — flip a node out of (or back into) the routing pool. A cordoned
  node finishes its in-flight jobs and refuses new ones; the router silently skips it
  when picking candidates.
- **Drain** — cordon, then wait for the node's local in-flight count to reach zero. The
  console implements this client-side as cordon + poll, so the request stays fast and the
  server never holds a long-lived connection.
- **Deregister** — force-disconnect a node and drop it from the registry. If the worker
  process is still running it will reconnect cleanly and re-register.
- **Live updates** — the console subscribes to `GET /api/admin/stream`
  (Server-Sent Events) and reflects node connect / disconnect / cordon changes in ~1s
  without a refresh. If the stream drops it transparently falls back to polling.
- **Last-action audit** — each row shows the most recent admin action (who, when), kept
  in memory by the coordinator.

**Admin endpoints (under `/api/admin`, scoped to `Auth:AdminApiKeys`)**

| Method | Path | Purpose |
|---|---|---|
| `GET`  | `/api/admin/nodes` | Richer node snapshot: cordon state, labels, max-concurrency, last action. |
| `GET`  | `/api/admin/stream` | SSE stream of fleet changes; keepalive every ~10s. |
| `POST` | `/api/admin/nodes/{nodeId}/cordon` | Stop routing new jobs to this node. |
| `POST` | `/api/admin/nodes/{nodeId}/uncordon` | Restore the node to the routing pool. |
| `POST` | `/api/admin/nodes/{nodeId}/deregister` | Force-disconnect and drop the node. |

Example — cordon a node from the CLI:

```bash
curl -X POST http://your-coordinator:5080/api/admin/nodes/<nodeId>/cordon \
  -H "Authorization: Bearer YOUR_ADMIN_KEY"
```

**Admin key handling in the browser.** The console prompts for the admin key once per
tab, keeps it in a JS variable for the session only — **never** in `localStorage` or
`sessionStorage` — and sends it as `Authorization: Bearer …` on admin calls. A 401
re-prompts; read-only stats keep rendering either way.

### The fleet page: groups, traffic and what needs a hand (v3.105+)

`/fleet.html` (linked from the console) is one page for the whole fleet:

- **Groups.** Name a set of nodes — by node id, by labels (`site=sofia`; every pair must match), or both — and the page sums
  them: how many take work, requests per minute, the failure rate, in flight against the declared caps. A group can be
  **cordoned or uncordoned as one**; each node still gets its own audit entry. A node may be in several groups. **A group
  changes no routing** — where requests go is still the router's, the labels' and the profiles' business.
- **Group by anything the nodes already say**: a label key, organisation, version, or the whole fleet.
- **Traffic over the last hour.** The coordinator samples its own per-node counters every 10 s and keeps an hour in memory,
  so the page draws requests/min, failed/min and in-flight per group without a Prometheus beside it. Time before the hub was
  sampling is drawn as a gap, not as zero.
- **Needs attention.** A sentence per node: no heartbeat, backend down, throttled, ≥ 20 % failed, conflicting profiles, a sealed
  node whose machine reaches the internet — and a group member named by id that is not connected.

```http
PUT  /api/admin/groups/office        {"description":"the office", "labels":{"site":"sofia"}, "nodes":["old-laptop"]}
POST /api/admin/groups/office/cordon → {"group":"office","nodes":["…","…"],"absent":["old-laptop"]}
GET  /api/admin/fleet?groupBy=label:site&minutes=15
GET  /api/admin/traffic?groupBy=group&minutes=60
```

Groups live as long as the coordinator unless `Fleet:Groups:Persistence=file` (one `groups.json`; the image keeps it under
`/data/groups`). The traffic history is in memory only, like every other counter.

## Users, roles and MCP (v3.107+)

Two switches, both off by default. Off, nothing below exists: no route, no file, and `Auth:Clients` / `Auth:AdminApiKeys`
work exactly as before.

### People with roles

```jsonc
"Users": { "Enabled": true, "Persistence": "file", "DataDirectory": "./data/users",
           "Roles": { "auditor": ["models", "admin.read"] } }
```

People are made at runtime — on `/users.html` or through the admin API — each with a role and their own keys:

```bash
curl -X POST https://hub/api/admin/users -H "Authorization: Bearer $ADMIN" \
     -d '{"id":"alice","displayName":"Alice","role":"user","organisation":"lab-a"}'
# → 201 {"user":{…},"key":"ihu_…","keyId":"…"}   the key is in this answer once; the hub keeps its SHA-256
```

| Role | Permissions | Can |
|---|---|---|
| `viewer` | `models` | list models (`/api/tags`, `/v1/models`, `/api/status`) |
| `user` | + `inference` | run any model the hub serves, on both dialects, jobs and media |
| `operator` | + `admin.read` | read the admin API and `/metrics` |
| `admin` | + `admin.write`, `users` | everything, including people |

Roles of your own go in `Users:Roles`; the four built-in ones cannot be redefined. A user's key works on `/api`, `/v1` and
`/api/admin` as far as the role goes and answers **403** beyond it. It runs with the user's `limits`, `collections`, `priority` and
`organisation`, exactly like an `Auth:Clients` entry, and the audit line says `user:alice`. More: `POST /api/admin/users/{id}/keys`
(another key), `DELETE …/keys/{keyId}`, `PATCH /api/admin/users/{id}` (`role`, `disabled`, `limits`, …), `DELETE …/sessions`
(signs the user out of every MCP connector), `GET /api/admin/roles`. An admin *user* may run models; an admin *key* still may not.

### The coordinator as an MCP server

```jsonc
"Mcp": { "Enabled": true, "PublicUrl": "https://hub.example.com", "AllowedOrigins": [],
         "OAuth": { "Enabled": true, "AccessTokenMinutes": 60, "RefreshTokenDays": 30 } }
```

`/mcp` speaks the Model Context Protocol (Streamable HTTP, protocol 2025-11-25, 2025-06-18 and 2025-03-26). Tools, each shown only
to a caller whose role holds its permission:

| Tool | Permission | Does |
|---|---|---|
| `list_models` | `models` | every model the caller may use — on the nodes, node groups that split a model, other coordinators of the cluster, and connected cloud providers — with capabilities and where it runs |
| `chat` | `inference` | a conversation (`messages` or `prompt`, `system`, `temperature`, `max_tokens`) through the same dispatch as `/api/chat`: limits, organisation, failover, providers, usage, audit |
| `embed` | `inference` | vectors from an embedding model |
| `fleet_status` | `admin.read` | the nodes: health, models, work in flight, cordons, owners' pauses |
| `generate_image` | `inference` | a picture (v3.126+), returned as an MCP image block — the same picture `/v1/images/generations` draws |
| `speak`, `transcribe` | `inference` | speech as an audio block; a recording (base64) to text — `/v1/audio/speech` and `/v1/audio/transcriptions` |
| `create_video`, `get_video` | `inference` | start a clip and follow it; a finished one up to `Mcp:MaxInlineBytes` (16 MiB) comes back inline, a larger one as its route |
| `list_collections`, `search_collection`, `rerank` | `inference` | retrieval for RAG: the corpora the caller's scope reaches, ranked chunks (vector, keyword or hybrid), a reranker |
| `run_tool` | `inference` | any other tool a node runs, by capability (`/api/tools/{capability}`) |

The service tools (v3.126+) run **on the route that serves each over HTTP**, with the caller's own limits, collection scope,
organisation and audit line, so a refusal through MCP is the route's refusal, as a tool error the model can read.

Attach it:

```bash
# Claude Code
claude mcp add --transport http inferhub https://hub.example.com/mcp --header "Authorization: Bearer ihu_…"
```

```jsonc
// Claude API (anthropic-beta: mcp-client-2025-11-20)
{ "model": "claude-opus-5-5", "max_tokens": 4096,
  "mcp_servers": [{ "type": "url", "url": "https://hub.example.com/mcp", "name": "inferhub", "authorization_token": "ihu_…" }],
  "tools": [{ "type": "mcp_toolset", "mcp_server_name": "inferhub" }],
  "messages": [{ "role": "user", "content": "Which models can I use on InferHub?" }] }

// OpenAI Responses API
{ "tools": [{ "type": "mcp", "server_label": "inferhub", "server_url": "https://hub.example.com/mcp",
              "authorization": "ihu_…", "require_approval": "never" }], "input": "…" }
```

**claude.ai and ChatGPT connectors** sign in with OAuth, which the hub runs itself when `Users:Enabled` and `Mcp:OAuth:Enabled`:
add a custom connector with the URL `https://hub.example.com/mcp`, no client id or secret; the app registers itself, opens the hub's
sign-in page, and the person pastes **their own** `ihu_…` key. Discovery at `/.well-known/oauth-protected-resource/mcp` and
`/.well-known/oauth-authorization-server`, registration at `/oauth/register`, PKCE S256 only, refresh tokens rotated. The hub must
be reachable from the internet over https, and `Mcp:PublicUrl` set to that address — behind a TLS proxy the request says `http`, and
both vendors refuse an issuer that does. An OAuth token is good for `/mcp` only.

### Progress and cancel (v3.127+)

A `tools/call` that carries `_meta.progressToken` (and accepts `text/event-stream`) is answered as an SSE stream:
`notifications/progress` while the tool runs, then the result as the last event. A call without a token gets one JSON body, as
before.

```
data: {"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":"p1","progress":0,"message":"queued, position 1"}}
data: {"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":"p1","progress":12,"total":30,"message":"step 12 of 30"}}
data: {"jsonrpc":"2.0","id":7,"result":{ … }}
```

- `generate_image` reports the worker's own steps. Asked with a token it runs as an image job, so it is not bound by
  `Images:SyncMaxWaitSeconds`.
- A tool that measures nothing (`chat`, `speak`, …) is told every `Mcp:ProgressSeconds` (10; `0` = off) that the call is still
  running, as whole seconds elapsed.
- `notifications/cancelled` with the call's `requestId` stops it: the route under the tool is cancelled as if its client had
  left, and a picture's job ends `cancelled`. The call is answered with error `-32800`. Only the caller who made a call can
  cancel it.
- `mcp-stdio` passes each event on as it arrives and, on a cancel, ends the request it names.

The same holds on a node (`LocalApi:Mcp:ProgressSeconds`).

### A node as an MCP server, and Claude Desktop (v3.126+)

A solo node (`LocalApi:Enabled=true`) serves `/mcp` too, with its own services as the tools — `list_models`, `chat`, `embed` and every
service tool above — behind the same `LocalApi:ApiKeys` as its other routes (`LocalApi:Mcp:Enabled`, on by default). It has no OAuth
sign-in: it is for an assistant on the same machine or the LAN with a key; for claude.ai and ChatGPT, use a hub.

```bash
claude mcp add --transport http inferhub-node http://127.0.0.1:5081/mcp --header "Authorization: Bearer <key>"
```

For a client that can only start a command, both node executables have an `mcp-stdio` verb that bridges stdio to any `/mcp` URL — a
node's or a hub's. The key comes from `INFERHUB_API_KEY` (`--key-env` names another variable), never from an argument:

```jsonc
// claude_desktop_config.json
{ "mcpServers": { "inferhub": {
    "command": "C:\Program Files\InferHub Node\InferHub.Node.Service.exe",
    "args": ["mcp-stdio", "--url", "http://127.0.0.1:5081/mcp"],
    "env": { "INFERHUB_API_KEY": "<key>" } } } }
```

Any key the hub already accepts works on `/mcp` too: an `Auth:Clients` key lists and runs models; an admin key sees
`list_models` and `fleet_status` and never runs a model. A browser page on another origin is refused unless listed in
`Mcp:AllowedOrigins`. A standby coordinator refuses `/mcp` like the other work paths.

## Resilience & failover

InferHub is built to keep running while nodes come and go.

- **Heartbeat eviction.** Nodes that miss heartbeats past `NodeRegistry:TimeoutSeconds`
  are dropped from the registry; their in-flight jobs fail with a clear error and their
  sticky-conversation mappings are cleared.
- **Pre-stream failover.** If the chosen node drops *before* the first chunk is
  produced, the coordinator transparently retries the request on another capable node
  (when one exists). This applies to both blocking and streaming calls.
- **No silent retry mid-stream.** Once chunks have started flowing, the coordinator does
  **not** retry — the client already has partial output. Instead the stream ends with a
  final error chunk so callers don't hang.
- **Job timeout.** `Dispatcher:TimeoutSeconds` caps how long any one job can hold a
  request open; `Dispatcher:Deadlines` sets it per capability (v3.54,
  [Dispatch deadlines](#dispatch-deadlines-v354)).

### Dispatch deadlines (v3.54)

The hub gives up on a job it dispatched after a deadline, and until v3.54 that was one number for
everything: a wedged chat request and a six-minute video render waited the same `300` seconds, so a
hub that generated video had to give chat the longer rope too. `Dispatcher:Deadlines` sets it per
capability — the one the job was routed on:

```json
"Dispatcher": {
  "TimeoutSeconds": 300,
  "Deadlines": { "video": 3600, "image": 900 }
}
```

Chat and embeddings keep `300`; a clip gets an hour; a cold `qwen-360` gets fifteen minutes. Keys are
capability names (`chat` also covers `/api/generate`) and are case-insensitive; a custom tool's own
capability is a valid key. Nothing is set by default, so a hub that upgrades without touching config
times every job exactly as before. A value below 1 stops the hub at startup, naming the key.

A job that runs out says which clock ran out — the capability, the seconds and the key that set them:

```json
{ "error": "the hub's dispatch deadline for echo (1 s, Dispatcher:Deadlines:echo) expired before the node answered" }
```

That text is what a failed video job's `error.message` carries, and since v3.54 `/api/tools/*` and
`/v1/audio/*` answer it with a **504** (`deadline_exceeded` in OpenAI's envelope) instead of the
bodyless 500 they gave before. **The node's own clocks are separate and still apply**:
`Ollama:RequestTimeout`, `Upstream:TimeoutSeconds` and a tool manifest's `requestTimeoutSeconds`. A
hub deadline longer than the node's gains nothing, because the node gives up first.

### High availability (v3.0+)

Everything above keeps the mesh running while *nodes* come and go. The **coordinator** was the
remaining single point of failure. From v3.0 you can run a second one as a warm standby.

**What it does.** Two (or more) coordinators share one Postgres. A lease row elects exactly one
**active** hub; the rest run **standby** — they answer `/health`, `/api/status`, `/metrics` and
`/api/admin/*`, and return `503` + `Retry-After` on every inference route. Nodes connect through a
list of hubs and land on whoever holds the lease. When the active hub dies, the standby takes the
lease within the TTL and the mesh serves again: no manual promotion, no data migration, no
gossip — the durable state was already shared.

**What it does not do,** stated plainly: in this mode one hub serves at a time (since v3.92,
[active-active](#active-active-every-coordinator-serves-v392) is a second mode), and there is no clustering of the
`local` vector provider.

```jsonc
// Both coordinators, differing only in InstanceId. Requires VectorStore:Provider=postgres.
"Cluster": {
  "Enabled": true,
  "InstanceId": "hub-a",
  "ConnectionString": "",   // env Cluster__ConnectionString — the SAME database on both
  "LeaseTtlSeconds": 15,
  "RenewIntervalSeconds": 5
}
```

| Config key | Default | What it does |
|---|---|---|
| `Cluster:Enabled` | `false` | Off = byte-identical to v2.13: no lease, no connection, no role. |
| `Cluster:InstanceId` | machine name | Names this hub in the lease row, the logs, and `/metrics`. |
| `Cluster:ConnectionString` | *(required when enabled)* | Its own key, like the usage ledger's — HA without a Postgres vector store, or the reverse, are both reasonable. |
| `Cluster:LeaseName` | `default` | Separates two unrelated meshes sharing one database. |
| `Cluster:LeaseTtlSeconds` | `15` | Worst-case failover delay **and** the fencing window — the same number, on purpose. |
| `Cluster:RenewIntervalSeconds` | `5` | Must be ≤ a third of the TTL, or one slow round-trip demotes a healthy leader. Startup fails if it is not. |
| `Cluster:PreferredInstance` | *(empty)* | v3.91+: the hub that leads whenever it is healthy. Empty = none, as before. |
| `Cluster:FailbackAfterSeconds` | `60` | How long the preferred hub must be alive, without a break, before another hands the lease back. At least the TTL. |
| `Cluster:Mode` | `standby` | v3.92+: `active-active` makes every member serve at once. |
| `Cluster:AdvertiseUrl` | *(empty)* | v3.92+: required with `active-active`; where the other members reach this one. |

**What a client sees.** Every response from a clustered hub carries `X-InferHub-Role:
active|standby`, `GET /health` gains a `role` field, and inference against a standby is a `503`
with `Retry-After` in the caller's own dialect (the OpenAI error envelope on `/v1`). Put a load
balancer or DNS failover in front — **the hub does not become one** — and drain on the role, not
on `/health`: a standby is *healthy*, it is just not leading, and an orchestrator told otherwise
will restart-loop the instance that is supposed to be waiting quietly.

**Split-brain.** A coordinator that has not *proved* it holds the lease within the TTL demotes
itself, measured on its own clock, whether or not it can reach anything to ask. So a partition
that cuts a primary off from Postgres stops it serving rather than letting two hubs both answer.
The trade is deliberate: an unreachable database takes the mesh down, and an inference request the
mesh cannot attribute to a single leader is worse than a `503` the front routes elsewhere. Watch
`inferhub_cluster_active` — summed across hubs it should be exactly `1`.

The node side is one key:

```jsonc
"Coordinator": {
  "Endpoints": [ "http://hub-a:8080/", "http://hub-b:8080/" ]
}
```

Leave it empty and the node uses `Coordinator:Url` exactly as before. A standby refuses the
SignalR handshake with a `503`, so rotating the list is how a node finds the current leader.

#### One identity across the cluster, and failback (v3.91+)

Before 3.91 the [node CA](#a-certificate-per-node-v387) and its record (certificates issued, pending tokens, revocations,
each node's [organisation](#organisations-and-the-grants-between-them-v390)) lived in `Identity:DataDirectory` on the hub that wrote them. Under
`Identity:Require`, a failover locked every certified node out of the coordinator meant to take over. Now, whenever
`Cluster:Enabled`, that record lives in the cluster's Postgres (table `node_identity` in `Cluster:Schema`): the hub that
takes over verifies every certificate the old one issued and sees every revocation. A standby serves the record's reads
and answers `503` to its writes (tokens, revocations, enrollment, renewal). Writes are versioned, so two hubs never
overwrite each other, and two hubs booting on an empty database make one CA. On upgrade, the first hub to boot moves its
own CA and record from `Identity:DataDirectory` into Postgres, so the nodes it certified stay certified; a second hub's
files are left alone and its nodes enroll again. Without a cluster nothing moves.

A sealed node now downloads through the coordinator it is **connected** to, not the first one in `Coordinator:Endpoints`,
so after a failover the relay follows it.

**Failback** is opt-in. Name the hub that should lead whenever it is healthy:

```jsonc
"Cluster": {
  "PreferredInstance": "hub-a",   // the same on every member
  "FailbackAfterSeconds": 60      // at least LeaseTtlSeconds; startup fails otherwise
}
```

Every member records that it is alive (by the database's clock). While `hub-a` is alive no other hub takes the lease.
When `hub-a` was down and `hub-b` took over, `hub-b` hands the lease back only after `hub-a` has been alive for
`FailbackAfterSeconds` without a break; a break restarts the count, so a flapping link moves leadership at most once.
Nodes follow as on any failover. Leave `PreferredInstance` empty and whoever holds the lease keeps it, as before.

#### Active-active: every coordinator serves (v3.92+)

With `Cluster:Mode=active-active` every member of the cluster serves at once, and each node connects to one of them.
Put a load balancer in front of all members; any of them answers any request.

```jsonc
"Cluster": {
  "Enabled": true,
  "Mode": "active-active",
  "InstanceId": "hub-a",
  "AdvertiseUrl": "http://hub-a:8080/"   // where the other members reach this one
}
```

- **A request finds its node on any member.** When none of this member's nodes can serve the model a request asks for,
  and another member's nodes can, the request is passed to that member once, with all its headers (so every member
  needs the same `Auth` section), and the answer streams back. The response carries `X-InferHub-Forwarded-To`. A model
  this member's nodes hold is always served here. `/v1/models` and `/api/tags` list what the other members serve too,
  within the caller's [organisation](#organisations-and-the-grants-between-them-v390).
- **Jobs.** A job id this member did not issue (`/api/images/jobs/{id}`, and since v3.121 `/api/jobs/{id}` and
  `/v1/jobs/{id}`) is looked for on the others, so a client behind a balancer can poll any member. Text jobs can also
  be kept in the cluster's Postgres ([v3.121](#text-jobs-across-a-coordinator-cluster-v3121)).
- **Certificates.** Every member issues tokens, enrolls and revokes; a node revoked on one member is dropped by the
  member it is connected to within a few seconds.
- **Failure.** A member that cannot write its heartbeat to the database within `LeaseTtlSeconds` stops serving and
  drops its nodes. A member that dies drops out of the others' view after the same time; until then a request passed
  to it is answered by the member it reached.
- **Visible.** `/api/status` shows `mode` and each peer (URL, last heartbeat, models, requests passed to it);
  `/metrics` adds `inferhub_cluster_peers` and `inferhub_cluster_forwarded_total{peer,outcome}`.

**Still per member** in this release: client limits and queues (a client behind a balancer can reach each member's
limits), job lists, the relay's cache and supply. Models a node serves as a tool (voices, image models) are not passed
on. `CorpusFailover:Enabled` is refused at startup with active-active.

A two-coordinator compose overlay and a failover runbook live in
[`deploy/docker/`](deploy/docker/README.md#high-availability--a-warm-standby-coordinator).

## Fleet operations (v2.8)

The coordinator can manage models across the fleet without an SSH session — over the same outbound
connection the nodes already hold open, so the node still needs no inbound port.

```bash
# pull a model onto one node (progress streams on the admin SSE feed)
curl -X POST http://your-coordinator:5080/api/admin/nodes/$NODE_ID/models/llama3.2/pull \
  -H "Authorization: Bearer $ADMIN_KEY"

# ensure a model is held by 3 suitable nodes (skips cordoned ones, tells you what it decided)
curl -X POST "http://your-coordinator:5080/api/admin/models/llama3.2/ensure?replicas=3" \
  -H "Authorization: Bearer $ADMIN_KEY"

# the fleet-wide model × node matrix
curl http://your-coordinator:5080/api/admin/models -H "Authorization: Bearer $ADMIN_KEY"
```

| Endpoint | What it does |
|---|---|
| `POST /api/admin/nodes/{id}/models/{model}/pull` | Pull a model onto a node; progress relayed as `model-progress` SSE events. |
| `DELETE /api/admin/nodes/{id}/models/{model}` | Delete a model from a node. |
| `POST /api/admin/nodes/{id}/models/{model}/warm` | Load a model into memory ahead of first use. |
| `POST /api/admin/models/{model}/ensure?replicas=N` | Pull onto the N most suitable capable nodes lacking it; reports its decision. |
| `GET /api/admin/models` | Fleet-wide model × node matrix, with sizes. |

Not every backend can manage models: an **OpenAI-compatible** node (vLLM, llama.cpp, a hosted
provider) has its model fixed at launch, so it advertises that it cannot, the endpoints refuse it
cleanly (never a 500), and the console greys out its controls. A duplicate command for the same
node+model coalesces onto the running one, and every command is audited. All of this is on the
**Model management** panel in the [console](#management-console--admin-api).

### Auto-scaling: enabling and disabling a model without an operator (v3.41+, v3.43+)

A node can hold a model on disk and still have it **disabled** (§ above — the per-node enable/disable
toggle, gated by a VRAM precheck). `AutoScaler` watches for the mismatch between what the fleet holds
and what it is currently willing to route, in both directions, and off by default in both:

- **Scale-out (v3.41).** When a model draws repeated "no node currently provides X" refusals, the
  scaler looks for a node that already holds it on disk, disabled, healthy and uncordoned, and enables
  it there — through the exact same `NodeModelToggle` path an admin's own toggle uses, so it can only
  ever do what a human would have been allowed to. It never pulls a model onto a node that never had
  it, and it never passes `force=true`.
- **Scale-in (v3.43).** The mirror: an enabled, routable `(node, model)` pair that has not actually
  been served in `AutoScaling:ScaleIn:IdleMinutes` gets disabled — unless it is the **only** node still
  routing that model fleet-wide, in which case it is left alone no matter how idle. A freshly restarted
  coordinator withholds scale-in for `MinUptimeMinutes` so silence right after boot is never read as
  idleness.

Both directions share one cooldown (`AutoScaling:CooldownMinutes`) so a `(node, model)` pair cannot be
toggled again in either direction inside the window, and both respect `AutoScaling:DryRun` (default
`true`) — the first thing to turn on is the log line, not the write.

```jsonc
"AutoScaling": {
  "Enabled": false,        // master switch for scale-out; must be true for either direction to tick
  "DryRun": true,          // log the decision, write nothing, until you have watched it once
  "PressureThreshold": 5,  // scale-out: refusals since the last tick before a model is "pressured"
  "CooldownMinutes": 15,   // shared: minimum gap before the same (node, model) pair moves again
  "ScaleIn": {
    "Enabled": false,        // independent third switch — upgrading never turns this on for you
    "IdleMinutes": 60,       // no request served for this pair before it is a scale-in candidate
    "MinUptimeMinutes": 30   // process must have run this long before scale-in evaluates anything
  }
}
```

No console panel and no new endpoint for either direction — the audit log (actor `auto-scaler`) and
`GET /api/admin/nodes` are how an operator sees what it decided.

### One more copy of a busy model's weights (v3.133)

The two directions above move a model that is already on a disk. `AutoScaling:Replicate` puts the weights of a busy
model on **one more node**, and takes them away again when nobody uses them:

```jsonc
"AutoScaling": {
  "Enabled": true, "DryRun": false, "PressureThreshold": 5,
  "Replicate": {
    "Enabled": true,
    "Models": [ "qwen2.5:*", "llama3.1:8b" ],  // only these are ever copied; empty copies nothing
    "MaxReplicas": 3,                         // copies on disk, plus pulls running
    "MaxConcurrentPulls": 1,                  // across the whole fleet
    "Engine": "ollama",
    "RemoveIdleCopies": true,                 // delete a copy it placed after ScaleIn:IdleMinutes unused
    "PullTimeoutMinutes": 120
  }
}
```

- **The signal** is a request that found every node serving its model busy — at its cap, or with no free slot. When
  `PressureThreshold` of them arrive within one tick, the model wants another copy.
- **A copy already on a disk comes first**: a node holding it disabled gets it enabled, as in scale-out.
- **Otherwise the node's owner decides.** The coordinator asks the least busy node without a copy the same question
  as the console's *Check fit → Install*, and sends the pull only if that node says yes. A node whose owner has not
  set `Node:Management:AllowFromHub`, or whose `MaxModelGiB` or `KeepFreeGiB` the model would break, or where the
  model does not fit, refuses and is left alone for `CooldownMinutes`. The next node is asked.
- **It removes only what it placed**, and never the last copy that still serves. Copies it placed are remembered
  until the coordinator restarts; after that they are ordinary copies and stay.

`GET /api/admin/autoscaling` shows the settings, the pulls running, the copies placed and the last 50 decisions,
each with its reason. The audit log has `model.replicate:<model>` and `model.remove-copy:<model>` by `auto-scaler`.

## Conversations & routing

InferHub stores **no conversation content**. Clients send the full message history on every
turn, exactly like Ollama — the coordinator only decides *which node* runs the work.

- **Least-busy by default.** When several nodes hold the requested model, the coordinator
  picks the one with the lowest in-flight job count and breaks ties round-robin.
- **Measured routing (v2.8, opt-in).** Set `Router:Strategy=throughput` and the coordinator
  ranks capable nodes by *expected completion time* — a decayed average (EWMA) of measured
  tokens/second per model, adjusted for in-flight load — instead of raw queue depth. A 4090 and a
  laptop both reporting one job in flight are no longer treated as equal. A node with **no**
  measurement is treated as *average*, never as slow, so a fresh node still earns traffic. The
  default is `least-busy` and is unchanged bit-for-bit; measured tokens/sec appears on `/api/status`
  per node. See [Fleet operations](#fleet-operations-v28).
- **Sticky conversations.** Successive turns of the same chat prefer the same node, which
  keeps that model's KV-cache warm. Affinity expires after ~10 idle minutes. Affinity wins over
  the throughput strategy — a warm model on a slower node usually beats a cold one on a faster node.
- **Affinity guard.** If the sticky node is far busier than the least-busy alternative,
  the coordinator breaks affinity to avoid piling up on one machine.
- **Graceful fallback.** If the sticky node disconnects, the next turn transparently
  routes to another capable node and the mapping is refreshed.

**Tagging a conversation.** By default the coordinator hashes the opening system/user
message to detect a continuing thread without any client cooperation. Clients that want
explicit control can attach a stable id to every turn:

```bash
curl http://your-coordinator:5080/api/chat \
  -H "Authorization: Bearer YOUR_API_KEY" \
  -H "X-InferHub-Conversation: my-chat-7f3a" \
  -d '{"model":"llama3","messages":[...],"stream":false}'
```

The header value is opaque — any stable string identifying the conversation works.

## Built with

- [.NET 10](https://dotnet.microsoft.com/) (C#)
- [ASP.NET Core](https://learn.microsoft.com/aspnet/core/) + [SignalR](https://learn.microsoft.com/aspnet/core/signalr/) for the coordinator and the node link
- A pluggable node backend (`IInferenceBackend`); the first one is **Ollama**, via
  [OllamaClient](https://github.com/Dev-Art-Solutions/OllamaClient)
- [Ollama](https://github.com/ollama/ollama) on each node (for the Ollama backend)

## License

MIT — see [LICENSE](LICENSE).

---

Made by [Dev Art Solutions](https://devart.solutions). We build production-ready AI and
agent systems. Say hello: hello@devart.solutions
