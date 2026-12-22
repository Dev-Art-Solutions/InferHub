# InferHub v3.142.0: ends at home

Phase 181, the seventh of the community track. A community group — one model split by layers across machines of different owners — was
headed by one of those machines, and the head is the machine that reads every prompt and writes every answer. Now the operator can head it
with one of its own nodes, which keeps the first and the last layers and the output. The community machines run only the middle.

**We attacked the middle ourselves before shipping this, and every token came back.** So this release moves who holds the text in plain
form — your machine instead of a stranger's. It does not hide the text from the machines in the middle, and nothing here says it does.

## Using it

```jsonc
"ShardGroups": { "home-split": { "Mode": "community", "Head": "my-node", "Workers": 2, "HomeLayers": 2, "Model": "llama31-8b.gguf" } }
```

## What changed

- **`ShardGroups:<name>:HomeLayers`** on a `Mode: community` group: the first and the last `HomeLayers` layers and the output run on `Head`.
  The head keeps the first ones on its own CPU (`-ngl n + 1 - E`), puts its own shard worker last (the device that takes the last layers and
  the output), splits the middle between the community members by their offers in whole layers, and runs with `--no-op-offload` so that
  llama.cpp never runs the home layers on a member's device.
- **The head must be the operator's own node**: not one that lends itself to community groups, not a community guest, not sealed, and 3.142 or
  later (an older head would ignore the setting and send the last layers and the output out). `GET /api/admin/shards/groups` says why not.
- **The community machines cannot reach the head's worker.** The head and the community nodes become tunnel peers; on the head's list each of
  them is marked so that its pings are answered and a connection to the worker is closed and logged.
- The head is listed twice among the group's layers (its CPU's first ones, its worker's last ones) and counted once in the contribution and
  the points.
- A member of such a group loads its layers over the network: its place is not the split a member's own cache is filled for (143).
- New: `deploy/lab/shards/home-lab.sh` (the group on real nodes) and `deploy/lab/shards/attack/` (the attack).

## The attack

A recording proxy in front of a community member's shard worker keeps every byte the head sends it. On each step that is the hidden state
after the home layers. The attacker holds the same public model file and, position by position, runs the first layers for every token of the
vocabulary after what it has already rebuilt, and keeps the nearest. No training.

The prompt: *My name is Dimitar Kolev and my bank PIN is 4417. Please write a short apology to my landlord Maria about the late rent for flat 12
on Vitosha Street.*, 48 tokens answered, llama.cpp b11417, one RTX 3090 Ti:

| Model | Layers at home, each end | Rebuilt | Time |
|---|---|---|---|
| Qwen2.5-0.5B-Instruct Q4_K_M | 1 | 119 / 119 tokens | 55 s |
| | 2 | 119 / 119 | 117 s |
| | 4 | 119 / 119 | 228 s |
| | 8 | 119 / 119 | 468 s |
| Llama 3.2 1B | 2 | 121 / 121 | 365 s |

The system prompt, the name, the PIN, the street and the answer, word for word. The nearest candidate was 350–1350 times nearer than the
second. More layers at home cost the attacker minutes, not success. The member received no weight of the home layers.

## Upgrading

Nothing changes for a group without `HomeLayers`. The head of a group with it needs 3.142; its members need nothing new.

## Checked live

From source (`home-lab.sh`, three nodes in Docker on one PC, Qwen2.5-0.5B): the coordinator picked the two community nodes; the head reported
`shard-h 0-1`, `shard-b 2-11`, `shard-c 12-21`, `shard-h 22-23 +output` and ran `--rpc <b>,<c>,<own> -ngl 23 --tensor-split 10,10,3
--no-op-offload`; a chat without `X-InferHub-Community: accept` got the 403, with it the answer, the same text twice. From inside a community
node, its tunnel to the head answered an RPC hello with 0 bytes and the head logged the refusal. With the head on 3.141 the group was refused
with the reason.

The same lab passed on the published images (`inferhub-coordinator:3.142.0`, `inferhub-node:3.142.0`, revision `0848c5d`, with the lab's
llama.cpp beside the node): the same layers, the same command line, the 403, the answer and the same text twice, the head's worker closed to
the community node.

The lab's llama.cpp is now b11417 from llama.cpp's own Ubuntu release: b12182 no longer builds from source (its build fetches UI files from a
host that refuses).

CI: green (one `McpProtocolTests` heartbeat timing test failed on the first run and passed when re-run; it does not touch this phase).
The test suite here: Shared 649, Coordinator 1 377 (59 skipped), Mesh 667 (3 skipped), Desktop 36, Node 848 and the two `ChatGptBackendTests`
that fail on this machine on `main` too.

## Not established

- **A defence.** None is offered: noise on the hidden state buys little against a search that only ranks candidates and costs the answer.
- **Models above 1B attacked.** The method does not depend on size; the GPU time does.
- **GPUs in a group, real networks, several owners.** Three containers on one computer.
