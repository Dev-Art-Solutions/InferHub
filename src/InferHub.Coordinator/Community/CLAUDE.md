# Community/ — agent context

**Scope: `src/InferHub.Coordinator/Community/`, `src/InferHub.Shared/Community/` and `src/InferHub.Node/Community/`.** Machines whose
owners nobody here knows answer requests whose senders agreed to it, and earn points for it.

> **Read the root `CLAUDE.md` first** — rules 4 and 7. Not the same thing as a community *group* (138): `Node:Shards:Community`
> lends memory to a split model, `Node:Community` answers whole requests. They share the sender's header and nothing else.

## Where things are

| File | Holds |
|---|---|
| `Shared/Community/AccountId.cs` | an account from a public key, and whether a string is one |
| `Shared/Community/PointsEntry.cs` | the entry, what its hash covers, `PointsChain.Problem` — everything a reader needs to verify a book without a hub |
| `Shared/Community/CommunityContracts.cs` | `NodeCommunity` on a registration, `CommunityStanding` back to a node |
| `CommunityConsent.cs` | the sender's word as an `AsyncLocal`, its middleware, the 403's sentence |
| `PointsBook.cs` | the book: pending tallies, the window's write, balances, opening and verifying the file |
| `CommunityMeter.cs` | what an answer earned and for whom; `Pays` — the kinds that have a rate |
| `CommunityOptions.cs`, `CommunityEndpoints.cs` | `Community:*` and its validator; `GET /api/admin/community[/ledger]` |
| `Node/Community/CommunityAccount.cs` | the node's key and account, and what the hub last said it has |

## Decisions recorded here

### Phase 175 (a machine that works for others earns points, and only gets what its sender let go)

User-requested: people run InferHub at home, compute for others and collect points that can later become a currency. First phase of
the track; the currency itself is outside it.

**D1 — Consent is checked where nodes are found, and no word means no.** `NodeRegistry.FindNodesWithModel` is the one place every
route asks, so a community node is a candidate there only under `CommunityConsent.Accepted`, and only for a kind that has a rate
(`CommunityMeter.Pays`: chat, generate, embed). It is an `AsyncLocal` set by a middleware from `X-InferHub-Community: accept`. **Work that
outlives its request carries the word with it** (`CommunityConsent.Enter`: text jobs, batches); work with no request behind it —
healing, warm-ups, the embedding of a corpus — has none, which is no. Rejected: a check per endpoint — the next endpoint would be
the hole. It does not depend on `Community:Enabled`: keeping points is the operator's choice, the sender's word is not.
A model held *only* by community nodes is a `403` with the risk and the header in it, not a `404`: 138 D4's reasoning. `/api/embed` has
its own door (167), so it has its own line for this (`EmbedEdge`). `/v1/models` says `owned_by: inferhub-community`, and the gossip
between cluster members leaves such nodes out, because a member forwards without knowing what the sender accepted.

**D2 — A community node holds none of the operator's data.** No vector replica is placed on it, its inventory is not read, and an
`auto` shard group does not pick it. An admin who *names* one — as a group's member or a corpus's owner — still gets it: that is
a choice and not a default.

**D3 — An account is a key, not a user row.** `ih1` + base32 of 20 bytes of the SHA-256 of a P-256 public key and a 4-byte check.
The node makes the key once (`<DataDirectory>/community/account.pem`, owner-only, never sent); a second machine of the same person
names the account. Later its owner can sign "pay this to that wallet" and the hub vouches for nobody. The check makes a mistyped
account a start-up error rather than points for nobody.

**D4 — A double-entry book of whole micro-points, chained by hash, one entry per account, model, kind and window.** `points.jsonl`.
Every entry moves an amount between two accounts, today from `issuance`: 177 replaces the payer, not the book. Balances are what
the entries add up to and are never stored beside them. Each hash covers the one before it, over length-prefixed fields rather
than JSON, so a book is verifiable in any language. Opening it verifies all of it, and **a book that does not add up stops the
coordinator**; only a last line without its end (a write cut short) is dropped. Entries of one window are written in account
order, so the file does not say who answered first. Rejected: a line per request (it grows with traffic and dates each request);
a balance table (nobody can check one). One more exception to rule 4, recorded there; not with `Cluster:Enabled`, where each member
would write a book of its own.

**D5 — Never more tokens than bytes.** The node reports its own counts; prompt tokens are capped by the bytes of the request,
generated ones by the bytes of the answer that arrived. It stops a number with nothing behind it and **not a bad answer** — that is
178. A job is paid once, when its last piece arrives: an aborted stream earns nothing.

**D6 — A group's answer is paid by the layers each worker held** (148 D2's split), to the workers that are community nodes.

**The chain proves order, not honesty.** Whoever holds the file can rewrite all of it and every hash with it. Until 176 gives nodes
signed receipts, nobody outside would notice. Do not write "tamper-proof" anywhere.

**Not done, on purpose:** spending (177); checking answers (178); an enrollment secret with fewer rights (176 — until then a community
node holds the hub's ordinary one, so let in only people you would give it to); pictures, speech, tools (no rate is argued for
them); hiding the text (179–181). Points are minted by the operator's rates and are worth nothing anywhere.

**Tests:** `CommunityPointsTests` (Shared: accounts, hashes, a changed entry), `CommunityAccountTests` (Node), `CommunityTests`
(Coordinator: registry, book, rates, endpoints), `CommunityMeshTests` (real hub and nodes: refused without the word, earned with it).
