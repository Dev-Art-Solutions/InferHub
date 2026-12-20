# InferHub v3.140.0: scattered work

Phase 179, the fifth of the community track. Until now a batch sent to community machines went to whichever was free, so one fast
machine could read all of it. Now the sender says how much of the work one account may get, and the coordinator keeps to it. The same
works for a long document. Nothing to turn on: the sender asks for it per batch or per document.

**This release spreads a request; it does not make it private.** Each machine still reads its own parts, and the instruction, in full.

## Using it

```
POST /v1/batches              X-InferHub-Community: accept   X-InferHub-Scatter: 0.25
POST /api/community/scatter   X-InferHub-Community: accept   { "model", "instruction", "document", "maxShare": 0.25 }
```

## What changed

- **A scattered batch.** With `X-InferHub-Scatter` (`on`, or a share from 0.01 to 0.5) no community account is sent more than that share
  of the batch's requests. All machines of one account count together, and a request that was sent counts whether it was answered or
  not. The operator's own machines are not limited. The batch object gets `inferhub_scatter`: how many accounts took part and the
  largest share, never which accounts.
- **A scattered document.** `POST /api/community/scatter` cuts a document between paragraphs into parts of about the same length, sends
  them under the same limit, and joins the answers in order. A machine is not told that it has a part of something. With `combine`, the
  answers are put to a model once more, only on the operator's own machines, because that model reads all of them.
- **Refused before anything is sent** when too few accounts are connected (`503`, with the number needed), when there are too few parts for
  the share, or when nobody at home can combine.
- **Scattered work never goes to a cloud provider or a community group**: each would see all of it.
- **The header on any other route is a `400`**, so a request that asked to be split cannot go whole and look as if it was split.
- Among machines equally free, a part goes to one whose account did not get the part before or after it.
- New settings, all with defaults: `Community:Scatter:MaxShare` (0.5), `PartChars` (4000), `MaxDocumentChars` (1 000 000), `Parallel` (4),
  `WaitSeconds` (120).

## Upgrading

Nothing changes for a request without the new header. Nodes need no update: a part is an ordinary chat to them.

## Checked live

From source, over a real CPU-only Ollama (`qwen2.5:0.5b`): a coordinator, four guests with an account each, and the operator's own node.
Every node reached Ollama through a recording proxy, so what each account was sent was counted at the machine. 14 checks passed:

- With two guests connected, a batch at a share of 0.25 was refused ("need 4 accounts, and 2 can answer now") and nothing was sent.
- With four, a batch of 16 was answered whole and each machine had been sent exactly 4.
- A document of 16 paragraphs: every paragraph went out once, and no machine got more than a quarter of the parts.
- A guest was killed in the middle of a batch of 24 at 0.5: all 24 were answered, and the most any machine was sent was 8.
- `combine` was refused while no machine of the operator's was connected, and afterwards ran on that machine and no other.

The same 14 checks passed on the published images (`inferhub-coordinator:3.140.0`, `inferhub-node:3.140.0`), in containers on the same PC.
There each guest was sent 4 of the 16 requests, and no more than 6 of the 24 when one was killed.

The test suite passed: Shared 644, Coordinator 1 354 (59 skipped), Mesh 666 (3 skipped), Desktop 36. Node: 846 passed and the two
`ChatGptBackendTests` that fail only on this machine when the coordinator's `appsettings.json` was edited; CI runs them clean.

## Not established

- **Who is behind an account.** Accounts are free: one person with two can get two shares, and the coordinator cannot tell.
- **The share in text.** The limit counts requests or parts. One very long request goes whole, and a document's parts are only about equal:
  in the run above one machine read 5 of the 16 paragraphs (31%) at a share of 0.25. The report gives the largest share by length.
- **How much an owner can guess from its parts.** We did not measure it. Text that repeats in every request, such as a system prompt, goes
  to every machine, and the same batch sent twice is spread twice.
- **Five machines were one computer**: this shows where the parts went, not how it behaves across real networks.
