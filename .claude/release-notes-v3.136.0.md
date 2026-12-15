# InferHub v3.136.0: machines that work for others, and earn points

Phase 175, the first of a track: people run a node on their own computer, answer requests for others, and collect points.
Off by default on both sides.

**This release does not hide a request.** The machine that answers one sees its prompt and its answer, and the `403` that
asks for consent says so. Spreading the work so that no machine sees all of it comes later in the track.

## Turning it on

```jsonc
// on the machine that works for others
"Node": { "Community": { "Enabled": true } }
// on the coordinator, to keep points
"Community": { "Enabled": true }
```

A request reaches such a machine only with the header `X-InferHub-Community: accept`.

## What changed

- **No word means no.** A community node is never chosen for a request without the header, on any route. A model only
  community nodes hold answers `403` naming the risk and the header; `/v1/models` lists it as `owned_by: inferhub-community`.
  Text jobs and batches keep the word they were sent with. This does not depend on whether points are kept.
- **What is sent:** chats, generations, embeddings. Not pictures, speech or tools. The node is never told who asked.
- **None of the operator's data goes there.** No vector replica is placed on a community node, and a shard group the
  coordinator places itself does not choose one. A sealed node with `Node:Community:Enabled` does not start.
- **An account is a key.** The node makes it once, `<Node:DataDirectory>/community/account.pem`, and sends only the account
  (`ih1…`, 42 characters, the last ones a check). `Node:Community:Account` gives a second machine the same account; a
  mistyped one stops the node at startup.
- **Points:** `(prompt tokens × PromptPer1K + generated tokens × GeneratedPer1K) / 1000 × the model's multiplier`, from the
  coordinator's `Community:Rates` only. The node counts the tokens; the coordinator never pays for more tokens than the bytes
  it sent and received. A shard group's answer is shared between its community members by the layers each held.
- **The book:** `points.jsonl` under `Community:DataDirectory` (`/data/community` in the image). Append-only and
  double-entry, each entry's hash over the one before it, one entry per account, model, kind and window, counts only. The
  coordinator verifies all of it at startup, and a book that does not add up stops it.
- **To see it:** `GET /api/admin/community`, `GET /api/admin/community/ledger`, *Community points* in the console, and
  `community` in a node's `GET /api/control/status` for its owner.

**Keep a copy of `account.pem`.** Whoever holds it holds the points, and it cannot be made again.

## Upgrading

Nothing to change. Without these settings both hosts behave as 3.135. Upgrade the coordinator before turning a node into a
community node: one older than 3.136 ignores the declaration and sends it any request. The node logs a warning when it meets one.

## Checked live

From source: a coordinator, a community node holding `qwen2.5:0.5b` and `all-minilm:22m`, and an ordinary node holding
`smollm:135m`, over a real CPU-only Ollama.

- Without the header: `403` on `/api/chat`, `/v1/chat/completions` and `/api/embed`; the ordinary node's model answered as always.
- With it: a chat, a streamed chat, an embedding and a text job were answered, and the points equalled the rates times the
  counts in the book. No word of a prompt is in the file.
- The node's owner saw the same account and points on the node.
- The coordinator was killed and started again: the same last hash, the same points.
- One number changed in the file: the coordinator refused to start and named the entry.

**The published images.** `ghcr.io/dev-art-solutions/inferhub-coordinator:3.136.0` and `inferhub-node:3.136.0` (revision
`7b86b92`), `/app` taken from GHCR and run natively on Windows over the same Ollama: the same script, every check passed.
They were not run as containers, so the book in `/data/community` on a mounted volume was not exercised.

Tests on CI (Shared, Coordinator, Node, Mesh, Desktop) are green on the second run: the first failed one test,
`OllamaSupervisorTests.AListenerThatAcceptsAndNeverAnswersIsWedged`, which waits 600 ms on a listener and is not touched by
this release. It passed when the job was run again.

## Not established

- **Whether an answer is good.** A community node that returns rubbish is paid for it. Checking comes later in the track.
- **Strangers.** A community node connects with the coordinator's ordinary enrollment secret, so let in only people you would
  give it to. A separate door with fewer rights is the next release.
- **An honest coordinator.** The chain shows a line changed by itself; whoever holds the file can rewrite all of it.
- A group's answer paid by layers, batches, and an upgrade with a mixed fleet are covered by tests or by reading, not live.
- Everything ran on one PC. No node of another owner took part.
- A crash loses the points of the last window (`EntrySeconds`, 60). `Community:Enabled` does not start with
  `Cluster:Enabled`. An administrator who names a community node in a shard group or as a collection's owner still gets it.
- Points are not money, and nothing can be bought with them yet.
