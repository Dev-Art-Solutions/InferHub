# deploy/ — agent context

**Scope: `deploy/`, and the Dockerfiles under `src/`.** What ships, what is inside each image,
and the one trap this repository has fallen into five separate times.

> **Read the root `CLAUDE.md` first.**

## The images

| Image | Size | Arch | Inside |
|---|---:|---|---|
| `inferhub-coordinator` | ~120 MB | amd64 + arm64 | the hub. No GPU, no engine |
| `inferhub-node` | ~340 MB | amd64 + arm64 | the node alone. Solo mode and vector-only boxes too |
| `inferhub-node:ollama` | ~4 GB | amd64 | + Ollama, supervised as the node's own child |
| `inferhub-node:tools` | ~6 GB | amd64 | + Python, `faster-whisper`, `piper` |
| `inferhub-node:diffusion` | ~12 GB | amd64 | + PyTorch, `diffusers`, `bitsandbytes`, seven recipes |
| `inferhub-node:tts-bg` | ~9 GB | amd64 | + PyTorch, `nemo_toolkit`, for `bg-tts-v5` (84). Stacks on nothing |
| `inferhub-node:all` | ~11 GB | amd64 | `:tools` + `:diffusion` in one node, `Node:OnDemand` on (87) |
| `inferhub-node:colibri` | see the release notes (v3.63 adds CPU torch) | amd64 | the plain node + python3, libgomp1 and colibri v2.0.0's engine (on the CPU: no Vulkan loader in the image, 111), launched by the node (93), and its converter venv (98) |

**`:diffusion` deliberately does not stack** — it is built from the *plain* node, with no Ollama, no
Whisper and no Piper in it (46 D9). Stacking reaches ~15 GB and every pull pays for it, and a card
running a diffusion pipeline has no room for a chat model beside it, so bundling one would ship a
combination the docs would then have to tell people not to use. **The mesh is the composition
mechanism**: run `:diffusion` on the card and `:ollama` beside it, and capability routing sends
`image` to one and `chat` to the other.

**Phase 87 amended that, and did not reverse it.** D9's second reason, "no room for a chat model
beside it", stopped holding at phase 85: with `Node:OnDemand` on, the services take turns on the card
and the node's `GpuArbiter` enforces the turns. Two containers on one card cannot do that, because
that means two arbiters, each sure it owns the card. So the box with **one card and no mesh** gets
`:all`, and for everyone else the mesh is still the answer. `:diffusion` and `:tools` are unchanged.

- **87 D1 — `:all` sets `ENV Node__OnDemand__Enabled=true`; nothing else does.** The node's default
  stays `false`. With on-demand off, `:all` *is* the combination D9 refused, so the image is not that
  by default. An operator whose card holds everything at once can turn it off. *Rejected:* refusing
  startup with it off. The node cannot tell which image it is in, and a 48 GB card is a real reason.
- **87 D2 — one venv, one `pip install -r tools -r diffusion`.** `requirements-tools.txt` pins no torch
  but `sentence-transformers` pulls one, so two venvs would ship PyTorch twice. Resolving them
  together makes the diffusion pins constraints on the tools side, and every shipped manifest already
  names `/opt/inferhub/venv/bin/python`. **Both parents' build-time import assertions run in `:all`**.
  *Rejected:* two venvs plus a second, rewritten copy of every manifest.
- **87 D3 — a hand-copy, pinned by `BundledNodeTests`.** `:all` cannot `FROM` the published `:tools`
  (the matrix builds in parallel, so it would get the *previous* release's). The tests pin the same
  Ollama version + sha, every import either parent asserts, and OnDemand on in `:all` and nowhere
  else.

**`:colibri` is the plain node plus a few hundred KB of C** (93 D6): the engine and its stdlib-only
gateway, pinned and sha-checked like Ollama (39 D9), no weights (39 D7) — the operator mounts a
converted model at `/models/colibri`. Both runtime packages are measured, not guessed: the aspnet
base is Ubuntu 24.04 and carries neither `python3` nor `libgomp1`, and without the latter every
engine binary fails to load. **The model directory must be readable and writable by uid 1654**:
colibri writes `.coli_usage`/`.coli_kv` beside the weights, and its own converter, run as root,
writes the shards `0600` — found by mounting one (`chown -R 1654:1654 <dir>` is the fix).
**Since v3.63 it also carries colibri's converter venv** (`/opt/colibri/mio_env`: CPU torch,
numpy, safetensors, huggingface_hub — pinned, built in the final stage, imports asserted) so the node
can `coli convert` a checkpoint the hub links (98 D3). That is the image's size change; nothing else
in it uses the venv.

## The permissions trap, five times found and seven paths headed off

**In a container, `/app` is not writable, and a fresh named volume inherits its mount point's
ownership from the image.** Every image runs `USER app`; a volume mounted at a path the image does
not contain is created **root-owned**, and the container cannot write it.

It has been found five times, always by pulling the published image and running it, never by a test:

| Found in | What was writing where |
|---|---|
| v2.5.1 | `LocalVectorStore` and the node's `ReplicaStore` → `/app/data` |
| v2.10.0 | `FileNodeIdentity` → `/app/.inferhub-node-id`, **broken since v2.3.0** |
| phase 30 | the file affinity store → `/app/data/affinity` |
| phase 38 | node retrieval → `/app/data/retrieval` |
| phase 41 | tool scratch → `/app/data/tools/scratch` |
| phase 43 | node profiles → `/app/data/profiles` |
| phase 56 | durable image jobs → `/app/data/images` |

The last two were **headed off rather than found**: the default stays relative so bare metal and
Windows work, and every image sets the absolute path. Phase 56's is the first of them that holds
**user content** — a finished picture, for `Images:Jobs:RetentionSeconds` — so a deployment that
turns it on wants the volume at `/data` for the retention window to mean anything across a
`docker run`.

The fix is always the same two lines, and **neither may be "simplified" away**:

```dockerfile
RUN mkdir -p /data && chown app:app /data      # makes the VOLUME case work
ENV VectorStore__DataDirectory=/data/vectors   # makes the BARE IMAGE case work
```

**When you fix a permissions bug, grep for every write path — not the one that reported it.** That
is the specific mistake v2.5.1 made, and it hid the other half for five releases.

## `ASPNETCORE_URLS` does not work here; set `Urls`

`appsettings.json` pins `"Urls"`, and that layer **overrides** the `ASPNETCORE_`-prefixed provider,
which loads into host config first. An image honouring `ASPNETCORE_URLS` binds loopback and answers
nobody. The images set `ENV Urls=http://+:8080`, which is layered after `appsettings.json` and
actually wins. Verified at runtime, not assumed. (21 D6.)

**And `http://+:8080` is a valid address that `Uri.TryCreate` rejects** — v3.5.0 shipped solo mode
dead on arrival in Docker over exactly that, against the image's own default. Listen addresses go
through `LocalApiOptions.TryParse`, which parses them the way Kestrel accepts them and reports "is
this a wildcard?" separately from "did this parse?".

## Bubblewrap (phase 83), and the two capabilities a sandboxed manifest needs

`:tools` and `:diffusion` both carry `bwrap` now — `apt-get install bubblewrap`, the same category of
dependency as `ffmpeg`/`curl` above, never a `PackageReference` (rule 5). It is **inert** by default:
none of the shipped manifests (`whisper.json`, `piper.json`, `rerank.json`, `diffusion.json`) name a
`sandbox` field, so a `docker run` that changes no manifest is byte-identical to before this phase.

An operator who adds `"sandbox": {"mode": "bubblewrap"}` to a manifest on the volume also has to grant
the **container** — not the process inside it — two capabilities Docker does not include by default,
because `bwrap` builds its own mount and network namespaces and that needs `CAP_SYS_ADMIN` and (for
`--unshare-net`'s loopback setup) `CAP_NET_ADMIN`:

```
docker run --cap-add SYS_ADMIN --cap-add NET_ADMIN ... ghcr.io/dev-art-solutions/inferhub-node:tools
```

Without them a sandboxed tool fails to start and the log names `bwrap`'s own "Operation not
permitted" — it does not fall back to running unsandboxed (`src/InferHub.Node/Tools/CLAUDE.md`,
phase-83 D2). This was found by pulling the published image and running a real sandboxed request
against it, the same discipline as the permissions trap above: a container's *default* capability
set is not the process's own privilege, and the two are easy to conflate until something inside the
sandbox fails for a reason `strace` on the host would never show.

## Pull the published image and run it

**This is a release step, not a suggestion.** Six releases were dead on arrival with a green suite
behind them — v2.5.1, v3.0.1, v3.5.1, v3.10.0, v3.14.0 and v3.16.0 — and every one was found this
way. The verification runs live in the phase files under `plan/`, with the observed numbers and the
exact host.

**Ask the image, not the dashboard.** GitHub Actions has reported a finished run as queued for
hours; the honest question is whether the manifest is on GHCR.

## The shard lab is not an image (phase 133)

`lab/shards/` builds `inferhub-lab-llama` locally — llama.cpp with `GGML_RPC=ON`, because the official images are built
without it — and runs a head and three workers in compose to measure a model split across machines. Nothing publishes it
and no workflow builds it; the measurements and the reasoning are in `src/InferHub.Node/Backends/Shards/CLAUDE.md`'s Phase 133 and
the lab's README. Its workers bind `0.0.0.0` on the lab network only: llama.cpp RPC has no authentication.
`lab/shards/node.Dockerfile` (phase 134) is the published node image with that llama.cpp copied to `/opt/llama`, so a
node's own shard worker (`Node:Shards`, which always binds loopback) has a `ggml-rpc-server` to run — also local only.
`lab/shards/tunnel-lab.sh` (phase 135) runs three such nodes enrolled against a source-built coordinator and splits a model
through their tunnels; it builds on images tagged `:dev` from this tree. `relay-lab.sh` (139) puts one node on a network only
the coordinator shares — no path either way, as behind a home router — and `verify-lab.sh <version>` (140) runs every lab on
the published images of one release and says PASS or FAIL per claim.

### Phase 141 (the shard engine, measured before anyone changes it — and it stays)

`lab/shards/compare-engines.sh` runs one GGUF and two prompts through the whole model, bare llama.cpp RPC, a group on the
**published** InferHub images and Prima.cpp (`candidates/prima.Dockerfile`, a pinned commit) at 0, 10 and 30 ms of round trip,
timed by one client (`compare/ask.mjs`), and `compare/report.mjs` turns the files into gates and a decision.

**D1 — the engine stays llama.cpp RPC; the decision is *defer*, not a change** (2026-11-15, `docs/research/`). On a local
network a ring (one hidden state per boundary per token) is 8–10 % ahead of a group, which is noise; at 30 ms it keeps 1.17–1.50×
the group's share of whole-model speed and sends 8× fewer bytes. That is real only across the internet and costs a patched
llama.cpp per model family plus 137's survival rules again. *Rejected:* adopting Prima.cpp (no Windows, no authentication on its
sockets, a 2024 fork), EXO (MLX weights, not GGUF), Nakshatra (not built; the design to read if a ring is ever wanted).

**D2 — an engine is read against its own whole-model run, never against another engine's tokens per second.** Two builds of
llama.cpp differ by a third in prefill before any network exists. The decision rule is in the script (1.25× on every prompt),
so two runs cannot be read two ways. A candidate that cannot run on the same weights is a `SKIP` with its reason.

**D3 — nothing from a candidate enters the product.** Prima.cpp is an image the lab builds, like `inferhub-lab-llama`.

## The Windows setup (phase 101)

`windows/installer/InferHubNode.iss` + `build-installer.ps1` (publish self-contained win-x64 → ISCC → a
`.sha256` beside it in `sha256sum`'s shape). `.github/workflows/windows-installer.yml` runs that script on
every `v*` tag on `windows-latest` (installing Inno Setup with choco when the image lacks it) and attaches
both files to the release — **creating a placeholder release if it gets there before the hand-cut one**, so
cut it with `gh release edit --notes-file` if `create` says it exists. The node's updater ignores a release
until both files are attached. Three traps, all found on a real box and headed off in the script: the
publish output carried `appsettings.Development.json` and a dev `data/` folder (excluded); a silent run with
no parameters must keep every setting, because that is how the node updates itself (`NeedConfigure`); and
anything still running the old exe blocks the file copy, so the setup stops the service, waits for the
process and kills leftovers. Why the answers live in `%ProgramData%` and who may apply an update:
`src/InferHub.Node/CLAUDE.md`'s phase-101 block.

## Related context

- What runs inside them: `src/InferHub.Coordinator/CLAUDE.md`, `src/InferHub.Node/CLAUDE.md`
- The workers in `:tools` and `:diffusion`: `python/CLAUDE.md`
- The bundled-image decisions in full: `src/InferHub.Node/CLAUDE.md` (phase 39, 42 D3, 46 D9); 87's are above
- What `:all` turns on: `src/InferHub.Node/Resources/CLAUDE.md`'s phase-85 block (`Node:OnDemand`)
