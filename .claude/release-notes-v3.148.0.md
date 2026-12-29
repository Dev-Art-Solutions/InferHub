# InferHub v3.148.0: several services on one card, freed by need

Phase 187, the second of the video track. `Node:OnDemand` gives a node's card to one service at a time: the local Ollama, Whisper,
Piper, the diffusion worker each take it in turn, and the one holding it is unloaded before the next starts. On a 24 GB card that
means a 2 GB transcription unloads a 9 GB chat model, and the next chat message loads it again. The video models coming in 188 make
it worse: their text encoder is larger than the model that draws, and it only helps if it can stay.

## What changed

- **`Node:OnDemand:BudgetMiB`: the card's size, as you state it.** With it set, services stay on the card side by side while the
  figures you gave them add up to no more than that.
- **A figure per service, never measured.** `Node:OnDemand:Backend` is the local Ollama with the models this node loads through it;
  `Node:OnDemand:Tools:<manifest id>` is one tool. A service with no figure takes the whole card, which is what every service did
  before. Each also has a `Class`: `interactive`, `normal` (default) or `background`, the service's own, not a request's.
- **When a newcomer does not fit, idle services are freed**: the lowest class first, then the one used longest ago, and only as many
  as it takes. If a large one has to go anyway, a small one taken before it is kept.
- **Nothing running is stopped.** A newcomer waits for busy services, up to `SwitchWaitSeconds` as before. While it waits, an idle
  service that could not make enough room on its own keeps its weights.
- **First come, first served still holds.** Once a service waits for room, a smaller one that would fit queues behind it. Otherwise a
  stream of small jobs would keep the card full and the large one would never start.
- **You can see it.** `/api/status` on a node and on the coordinator shows `onDemand.holders`, `budgetMiB` and `heldMiB`. `/metrics`
  has one `inferhub_node_gpu_holder` per service on a card, and `inferhub_node_gpu_budget_mib` and `inferhub_node_gpu_held_mib`. The
  coordinator treats a node as warm for anything any of its services serves.
- **A figure nothing would read fails startup:** a figure with `BudgetMiB` 0, a figure larger than `BudgetMiB`, `BudgetMiB` with
  on-demand off, a class word other than those three.

## Upgrading

Nothing changes until you set `BudgetMiB`. With it at 0 (the default) the card goes to one service at a time exactly as in v3.147,
and nodes send the coordinator exactly what they sent before; the new fields are not written. A v3.147 coordinator ignores the three
new fields and sees the most recently used service as the holder and all their kinds as warm; that is read from the code, not run.

## Tests

`GpuBudgetTests` (15): side by side, the lowest class first even when used more recently, the oldest first within a class, a busy
service never freed and an idle one not freed for nothing, a service with no figure, a small one queued behind a large one, the
refusal naming the room, the snapshot without a budget, binding from environment-style keys, five startup failures. The 20 tests of
phase 85's one-at-a-time arbiter pass unchanged against the new code. One case in `PrometheusMetricsTests`. Whole suite: 3706
passed, 83 skipped (gated), 0 failed.

## Checked live, from source

A node with no coordinator, three tools that are the test suite's echo worker run as real processes (speech 1000 MiB background,
picture 6000 MiB interactive, clip 8000 MiB normal), on a declared 12000 MiB card. Speech, then the picture beside it, then the clip:
the picture is freed and speech stays, because speech alone would not have made room. A 12-second clip running and a picture asked
for: it waits, speech keeps its weights, and when the clip ends the clip goes and the picture starts beside speech. The worker
processes left at the end are exactly speech and picture. 6/6. The same script against the published v3.147.0 node: 1/6, one
service at a time. Killing the node left no worker process behind.

## Checked on the published images

`inferhub-node:3.148.0` and `inferhub-coordinator:3.148.0` carry the commit of the tag (c94a9fe). The node's application files, run
as a process on Windows rather than in a container, passed the same script: 6/6, the same releases in the same order in its log,
speech and picture the only workers left, and none left after the node was killed. The coordinator's half (the holder set waking
the console, the per-service metric and the two figures) was checked by tests, not against the published coordinator.

## Not established

- No GPU was used. Every figure is declared, and the check is about which services are released and when, not what the card reads.
  A wrong figure on a real card means an out-of-memory error, which names itself; nothing here can notice it.
- The node was only killed, not stopped gracefully: Windows gives a process started this way no Ctrl+C.
- The coordinator does not yet prefer a node with room over one that would have to free something: a node with services on its card
  counts as "holding", not "free". Whether that matters on a real fleet is not known.
- The track's fifth principle, reading the card after a release and logging what did not come back, is not done. It belongs to 196,
  with the console.

## Context files

The node's `CLAUDE.md` was at its budget of 1100 lines. Phases 82 and 85–87, the card's blocks, moved verbatim to
`src/InferHub.Node/Resources/CLAUDE.md`, and 187's decisions are there.
