# InferHub v3.128.0: an embedding takes the door a chat takes

Phase 167. A client's limits (`Auth:Clients[].Limits`) have been checked for chat since v2.7 and never for embeddings.
A client limited to `AllowedModels: ["llama3"]` could embed with any model on the fleet. A spent `TokensPerDay` refused
nothing, although every embedded token had been counted. An embed also went to a node past its declared cap, and when
its node left it failed, even with another node holding the model.

## Upgrading

**If a client with `AllowedModels` calls an embeddings route itself, the list must name its embedding model.** Otherwise
that call is now a `404`. Clients with no limits, and the flat `Auth:ApiKeys` list, embed exactly as in v3.127.

## What changed

- **The client's limits apply to embeddings**, with the same four answers a chat gets: `404` outside `AllowedModels`,
  `429` with `Retry-After` over `MaxConcurrent`, `RequestsPerMinute` or `TokensPerMinute`, and `402` over `TokensPerDay`.
  This covers:
  - `POST /api/embed`, `/api/embeddings` and `/v1/embeddings`;
  - an embeddings line of a batch, against the limits of the client that created the batch;
  - the MCP `embed` tool, which was already checked.
- **The `404` for a model outside the allowlist is the `404` of a model nobody holds**, to the letter, so a client
  cannot tell which models exist but are not for it.
- **An embed waits for a full fleet.** When every node holding the model is at its declared `MaxConcurrency`, the embed
  waits up to `Queue:MaxWaitSeconds`, then gets a `503` with `Retry-After`. This holds for every embed, including the
  ones ingestion and retrieval make.
- **An embed whose node left is sent again**, once, to another node that holds the model.
- **Holders that cannot answer now are a `503` naming why** (a dead inference backend, a paused node), not the `404`
  that means the model is nowhere. Chat has answered this way since v3.36.
- **With `Priority:Enabled`, an embed runs at its client's class.** Background embeddings, a batch's for example, leave
  the last free places to other work, as background chats do.
- **A refused embed is on the audit trail with its model.** Before, only an embed that reached a node named it.
- **An embed counts as its model being served.** A model used only for embeddings looked idle to scale-in
  (`AutoScaling:ScaleIn`).
- A timeout on an embed is a `504` instead of an unhandled error.

No new config keys. Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty.

## Not checked a second time, and not checked at all

- The embeddings the hub makes inside another request are not admitted again: the query of a chat with inline retrieval
  belongs to that chat, which was admitted once.
- Document ingestion and `/api/vector` text upserts and queries are scoped by collection and are **not** checked against
  `AllowedModels`. A client with a collection scope can still pick any embedding model there.
- A solo node's `/api/embed` is unchanged: a node has no clients with limits.

## Checked live

A coordinator and a node built from source on this Windows box, over a real Ollama (`all-minilm:22m` for embeddings,
`qwen2.5:0.5b` for chat), with four clients and `Node:MaxConcurrency=1`. 14 of 14 checks passed:

- **Allowlist:** a client limited to the chat model got `404` on all three routes, in the same body as a model no node
  holds. It still chatted. A client with no limits got its vectors on all three.
- **Rate:** with `RequestsPerMinute=2`, three embeds answered `200`, `200`, `429` with `Retry-After: 60`.
- **Budget:** with `TokensPerDay=5`, the first embed spent the budget and the second was a `402` (`insufficient_quota`).
- **Full fleet:** with a 2.1 s chat holding the node's one place, the embed waited 1.5 s and was answered. With an 8.2 s
  chat and `Queue:MaxWaitSeconds=4`, the embed got a `503` after 4.1 s with `Retry-After: 4`.
- **Batch:** two embeddings lines created by the limited client both ended `404` and were never sent; the same file
  created by the open client completed.
- **Audit:** every embed line named its model, including the three refused ones.

Tests: `EmbedAdmissionTests` and one new `BatchTests` case (Coordinator). Full suite: 3201 passed, 83 skipped.

## Not established

- **The second node, live.** An embed takes milliseconds, so no node was stopped while it held one. The resend is
  covered by `AnEmbedWhoseNodeLeftIsSentAgainToAnotherOne` only.
- **The `503` for holders that cannot answer, live.** It needs the node's Ollama stopped, and this box's Ollama is
  shared with other work. Covered by `HoldersThatCannotAnswerNowAreA503NamingWhyNotA404` only.
- **A background embed held by priority classes, live.** Covered by `ABackgroundEmbedDoesNotTakeTheLastFreePlace` only.
- **A cluster.** A member's limits are counted per member, as they are for chat.

## Checked on the published images

`ghcr.io/dev-art-solutions/inferhub-coordinator:3.128.0` and `inferhub-node:3.128.0` (revision `50752be`): `/app` was
taken from both images and run on this box, not in containers, over the same Ollama. The same 14 checks passed.

The same script against the published `3.127.1` coordinator passed 6 of 14. The limited client got its vectors on all
three routes, the third embed of `RequestsPerMinute=2` and the embed after a spent budget were answered `200`, and the
limited client's batch completed both lines.

In the full-fleet check the small chat model sometimes ends its story early. The check asks again until the chat lasts
longer than the queue's bound; the `503` came on the second attempt.
