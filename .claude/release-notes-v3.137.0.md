# InferHub v3.137.0: a door for strangers, and receipts

Phase 176, the second of the community track. In 3.136 a machine that worked for others connected with the secret of your own
machines. Now there is a second secret you can publish, and the coordinator signs for what each account earned.
Off by default.

**This release does not hide a request.** The machine that answers one still sees its prompt and its answer.

## Turning it on

```jsonc
// the coordinator
"Auth": { "CommunityEnrollmentSecret": "join-our-community" }
// a stranger's machine
"Coordinator": { "Url": "https://hub.example.com/", "EnrollmentSecret": "join-our-community" },
"Node": { "Community": { "Enabled": true } }
```

## What changed

- **A guest.** A machine that comes with the community secret can register, report its models, answer requests whose senders
  accepted that, and ask what it earned. Anything else it sends is ignored: no profile, no relay, no replica, no tools, no
  shard group, no model management. The relay's HTTP address does not accept this secret.
- **Its own id.** A guest is `guest-…` here, made from its account and its id, so it cannot pass for another node. Its labels and
  organisation are not taken. Without `Node:Community:Enabled`, or without an account, it is refused with the reason.
- **Limits** under `Community:Door`: `MaxNodes` 100, `NodesPerAccount` 4, `RequestsPerNode` 2, `ModelsPerNode` 100, and `Blocked`
  accounts.
- **The machine's owner is protected too.** A community node no longer listens to model commands, profiles, replicas or
  updates from its coordinator. `Node:Community:Managed=true` gives them back.
- **Receipts.** The coordinator signs the points an account has, with the hash of the book's last entry. The node keeps the
  last receipt in `<Node:DataDirectory>/community/receipts.json`, and the next one has to repeat that hash. A book that was
  rewritten, cut short, replaced by an older copy, or signed with another key shows up as a dispute in the node's log and in
  `GET /api/control/status`, with both signed receipts kept.
- `POST /api/admin/community/receipt` says whether a receipt agrees with the book. The console shows the door, the guests
  and the key's fingerprint.
- A node whose registration is refused now closes the connection and tries again. Before, it could stay connected and idle.

## Upgrading

Nothing to change if you do not use the community. If you do:

- A community node stops taking management from its coordinator. Set `Node:Community:Managed=true` where you want it.
- The coordinator makes `receipt-key.pem` beside the book on first start. **Back it up together with `points.jsonl`.** With a new key,
  or an older copy of the book, every node tells its owner.
- A book from 3.136 opens unchanged. A 3.136 node can come in as a guest, but holds no receipts.

## Checked live

From source, over a real CPU-only Ollama: a coordinator with both secrets, a guest holding `qwen2.5:0.5b`, the operator's own node
holding `smollm:135m`, and a guest whose owner had not said yes.

- The guest answered only with the header, plain and streamed, and earned. The one without its owner's yes was refused, with
  the reason in its log.
- The relay answered `401` to the community secret. A profile for the label `gpu=yes`, which both nodes declared, went to the
  operator's node only. Deleting the guest's model was refused.
- The coordinator was killed and started again: the same book, no dispute.
- The whole book was written again with a tenth of the points and every hash right. The coordinator started and found nothing
  wrong; the node reported "the book was changed at or before entry 3", and the coordinator, shown the old receipt, said the same.

**The published images.** `ghcr.io/dev-art-solutions/inferhub-coordinator:3.137.0` and `inferhub-node:3.137.0` (revision `2ae081b`),
run as containers with the book on a named volume, over the same Ollama: the same checks passed. `receipt-key.pem` is readable by
its owner only, the book survived a killed coordinator, and a `3.136.0` node came in as a guest.

The full test suite passed: 3 502 tests, 83 skipped (they need a database or other hardware).

## Not established

- **Whether an answer is good.** Still not checked; that is later in the track.
- **Whose account it is.** An account is claimed, not proved with its key. Somebody who knows yours can work in your name and
  take its places. Proving it comes with spending.
- **A flood.** The limits stop a crowd of machines, not a single one that sends many or very large messages.
- **What a receipt cannot show:** points never written to the book, entries lost after the last receipt, and two different
  books shown to two owners.
- Everything ran on one PC. No machine of another owner took part, and the limits were tested with a few connections, not a
  hundred.
- Points are not money, and nothing can be bought with them yet.
