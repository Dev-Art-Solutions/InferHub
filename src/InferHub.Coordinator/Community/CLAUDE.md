# Community/ — agent context

**Scope: `src/InferHub.Coordinator/Community/`, `src/InferHub.Shared/Community/` and `src/InferHub.Node/Community/`.** Machines whose
owners nobody here knows answer requests whose senders agreed to it, and earn points for it.

> **Read the root `CLAUDE.md` first** — rules 4 and 7. Not the same thing as a community *group* (138): `Node:Shards:Community`
> lends memory to a split model, `Node:Community` answers whole requests. They share the sender's header and nothing else.
> Since 181 a community group can keep its ends on the operator's own head (`ShardGroups:<name>:HomeLayers`), and the attack that
> rebuilt every token from its middle is the track's "what can be hidden" answer for 181: `src/InferHub.Node/Backends/Shards/CLAUDE.md` Phase 181.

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
| `CommunityDoor.cs` | what a guest may be here: places, limits, the rewritten registration; `CommunityDoorFilter.Open`, the methods it may call |
| `Shared/Community/PointsReceipt.cs` | a signed receipt, `IsSigned`, and `Contradiction` with the next one |
| `Node/Community/CommunityReceipts.cs` | the last receipt of each coordinator, and the contradictions with both sides |
| `Shared/Community/PointsToken.cs` | a token an account's key signs for one coordinator, `Read`, `Problem` |
| `CommunityMeter.cs` (since 177) | the hold before a job is sent, `PointsShortException`, `GeneratedAskedFor` |
| `CommunityChecks.cs` | known-answer questions, second opinions and how answers are compared; `Asking` — a check is paid to nobody |
| `CommunityScatter.cs` | a scattered work's plan (which account was sent which parts), the part being sent as an `AsyncLocal`, the header, `Shortage` |
| `DocumentParts.cs`, `DocumentScatter.cs` | where a document is cut; `POST /api/community/scatter` |
| `PointsBook.cs` (since 178) | what waits for its check (`Mature`), `Forfeit`, the bench |
| `NameMap.cs`, `NameText.cs`, `CommunityNames.cs` | placeholders: what is found, where the text is in a body, a stream restored, the ask, the finder (180) |
| `Shared/Community/PointsStatement.cs` | a statement, its leaf, the tree (`Root`, `Proof`, `Verify`), `PointsTally` — what a reader needs to check a line without a hub (182) |
| `PointsStatements.cs` | `statements.jsonl`: closing a period, checking the file against the book, an account's proof; `deploy/community/verify_statement.py` reads the same |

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

**The chain proves order, not honesty.** Whoever holds the file can rewrite all of it and every hash with it; since 176 a node that
holds a receipt notices. Do not write "tamper-proof" anywhere.

**Not done, on purpose:** checking answers (178); pictures, speech, tools (no rate is argued for them); hiding the
text (179–181). Points are minted by the operator's rates and are worth nothing anywhere.

**Tests:** `CommunityPointsTests` (Shared: accounts, hashes, a changed entry), `CommunityAccountTests` (Node), `CommunityTests`
(Coordinator: registry, book, rates, endpoints), `CommunityMeshTests` (real hub and nodes: refused without the word, earned with it).

### Phase 176 (a stranger's machine has a door of its own, and holds the coordinator to its book)

`Auth:CommunityEnrollmentSecret` is a second secret that can be published. A machine that comes with it is a **guest**. One that
comes with the fleet's secret and `Node:Community:Enabled` is still a community node of 175: the operator chose it.

**D1 — Which secret opened the connection decides, and a guest is heard only on a list (load-bearing).** `CommunityDoorFilter` is a hub
filter with the methods a guest may call; **a new `NodeHub` method is closed to guests until it is added there.** What is not on the list
is dropped without an error, because every node reports its tools and asks for a profile. Rejected: a check in each method that
gives something away — the next one would be the hole. `NodeAuthFilter.IsAuthorized(HttpContext)` does not know the second secret, so
the relay and every later HTTP door for nodes are closed. It is checked before `Identity:Require`, which is about the operator's
own machines; a presented certificate that fails is still refused first (127 D4). The node has no setting for it: the owner puts the
secret they were given in `Coordinator:EnrollmentSecret`.

**D2 — A guest's registration is rewritten, not trusted.** Its id becomes `guest-` + a hash of account and id: half of this hub is keyed
on the node id, and a guest that could choose it would take a node's profile, affinity or place. `CommunityDoor.Admit` writes the
registration out field by field, so a field a later phase adds is not taken. No labels (they select profiles), replicas,
organisation, tools, management or limits. The same machine on a new connection replaces its old one. Without `Node:Community:Enabled`
it is refused with that sentence: the secret is not the owner's yes. A refused registration is answered and closed two seconds
later, because a connection aborted at once loses the reason.

**D3 — `MaxNodes`, `NodesPerAccount`, `RequestsPerNode`, `ModelsPerNode`, `Blocked`.** A new account is free, so the limit that holds is
`MaxNodes`, and it counts connections: one that does not register in 30 s is closed. Rejected: a limit per address, which a family or a
provider shares. **An account is claimed, not proved** (177): somebody who knows another's account can earn for it and take its places.

**D4 — A community node takes work from its coordinator, and nothing else.** The other half of the door: a coordinator its owner does
not know could delete models, push a profile, start an update. Unless `Node:Community:Managed`, `CoordinatorConnection` registers no
handler for those calls and declares no model management. Rejected: asking the coordinator whether this is a guest — it is the one
not trusted here. This changed 175, where an admin could name a community node for a profile. `Node:Shards` keeps its own yes.

**D5 — A receipt is a balance, the last entry's hash, and the hash at the entry of the receipt before.** P-256 over the same
length-prefixed fields as the book, key in `receipt-key.pem` beside it. The node sends the entry its receipt names; the hub signs what
the book has there now. Another hash, no such entry, or another key is a dispute: logged, shown to the owner, kept with both receipts.
**One receipt is enough**, because a hash fixes everything before it. Asked when the balance changed and after every new connection.
Rejected: a receipt per entry (grows on every volunteer's machine); the entries between two receipts (other people's accounts).
Nothing is signed for a book in memory: each restart would look like a rewrite. An operator who restores an older copy is told on by
every node, which is right: points were lost.

**What a receipt does not catch:** points never written to the book; entries after the last receipt; two books shown to two owners
(182 publishes one hash for all). It proves what was signed, not that it was fair.

**Tests:** `CommunityDoorTests` (Coordinator), `CommunityReceiptsTests` (Node), `CommunityDoorMeshTests` (real hub and node), and the
receipt and hash-format tests in `CommunityPointsTests`.

### Phase 177 (points buy compute: an account proved with its key holds first and pays after)

`Community:Spending:Enabled` (off). Off, 175 is unchanged: answers are paid from `issuance`. On, the book is closed: points enter only by a
grant, and a request sent to community work pays for it.

**D1 — A token, signed once by the account's key, and not a signature per request.** `X-InferHub-Points: ihp1.<key>.<coordinator>.<expires>.<sig>`
— P-256 over the same length-prefixed fields as the book. The account is derived from the key in it, so nothing is claimed. It names one
coordinator (its receipt key's fingerprint, `GET /api/community`), so an operator who is shown a token cannot spend it at another hub, and
it expires within `TokenMaxDays`. A node makes one for its own account (`POST /api/control/community/token`). The middleware reads it only
where the hub charges; there a bad one is a `401` naming why, and a yes without one is no yes at all — the registry finds no community node,
and the refusal is a `402` naming the header. Rejected: a signature per request over its body — the OpenAI and Anthropic SDKs add a static
header and nothing else, so nobody would use it. **What it costs: a token is a bearer's.** Whoever has a copy spends with it until it
expires; there is no revocation list (it would be state about clients, rule 7's neighbour). Earning is still claimed (176 D3): a node can
name any account to be paid into, which gives somebody points and takes nobody's.

**D2 — Hold the most a request can cost before it is sent, and pay what it cost after (load-bearing).** `CommunityMeter.Begin`, where the
dispatcher picks the node: the request's bytes as prompt tokens plus `num_predict` / `max_completion_tokens` / `max_tokens`, or
`GeneratedTokensHeld`, at the operator's rates times the community workers' share. Less available is `PointsShortException`, a `402` before
anything is pending. The answer pays through 175 D5's counts and **never more than was held** — an answer longer than its hold pays the
nodes the hold, scaled over the workers, and that is the node's loss, said here. Every path that ends a job without its answer releases
(`Dispatcher`: failure, timeout, cancel, a node that left), and a hold none of them reached lapses after `HoldMinutes` without moving a
point; a late answer to a lapsed hold pays from what is left, up to the hold. Holds are memory: a restart releases them, and nothing was
spent. Rejected: charging after with no hold — an account at zero could start a hundred streams. **Known limit:** the router chose the
node before the hold, so a payer short of points is refused even where an operator's own node could have answered free; the sender drops
the header to keep the request home.

**D3 — Points appear only by a grant.** `POST /api/admin/community/grant {account, points}` writes `grant` from `issuance` at once, and
answers with the entry. With spending on, earnings come from `clearing`, so `Issued` is the sum of grants and nothing else. Rejected:
grants as configuration — a number in a file that changes the book on every start.

**D4 — In the book a payer pays `clearing` and clearing pays the nodes, per window.** `spend` entries (payer → clearing, no work: how much,
not for what) then `earn` (clearing → node, with 175's counts). A book that paired a payer with a node would tell anyone who reads it who
used whose machine; this tells them who spent and who earned in the same minute — weaker on a quiet hub, which is the cost. Clearing is
back at zero after every write; a crash between the two lines is the window 175 D4 already loses. Balances still sum to zero.

**Tests:** `CommunitySpendingTests` (Coordinator: the token, the middleware, hold/pay/release, the cap, the lapse, the book's three
kinds), and in `CommunityMeshTests` a payer spending on a real node's answer and the node's key making a token.

### Phase 178 (work is checked: an earning waits, and a failed check takes it back)

`Community:Checking:Enabled` (off). Off, 177 is unchanged. On, an answer still pays at once in memory, but waits before it is written.

**D1 — An earning waits `UncheckedMinutes` before it reaches the window's tally (load-bearing).** `PointsBook.Owe` puts each worker's share in a
list with who pays for it; `Mature` (every write) moves what is due into the tally, and the payer's spend with it. Meanwhile the payer's
part counts as **held** — not spent, not available — and the worker's shows as `unchecked`. So the book has **no new kind**: a forfeited
earning was never written. A graceful stop matures everything (no check failed it, and one that was running cannot end); a crash loses
it, with the holds. Rejected: a `forfeit` entry against the node — it would date each failure in a file anyone reads, and it needs
a balance to take from, which a new account does not have.

**D2 — Known answers come from the operator, are sent like work, and pay nobody.** `KnownAnswers` (model, prompt, words of which one
must appear, whole words, any case, thinking included). Each community node holding such a model is asked one about every
`ProbeMinutes`, at a time drawn per node, at temperature 0, through the ordinary `Dispatcher` to the node directly; `CommunityChecks.Asking`
makes `CommunityMeter.Begin` pay nobody. No answer — busy, gone, a timeout, an error — is no verdict. **The node can learn the
questions** by watching what it is not paid for, or by seeing them again: the list is only as good as it is private and changed.
Rejected: questions built into the code (public, so passable); a model of our own judging the answer (a cost per check, and its own
mistakes would cost volunteers points).

**D3 — A second opinion is asked of the operator's own node, and only where two honest answers agree.** `SecondOpinionShare` of answers
is chosen in `Begin`, before sending, so `CommunityWork` keeps the answer's text (64 KB at most) only for those. After the answer paid,
the same request goes, blocking, to a node the registry finds **without the sender's word** — which is only the operator's — in its own
flow (`ExecutionContext.SuppressFlow`), at most `SecondOpinionsAtOnce` at a time; one more is skipped, not queued. Compared: an
embedding by cosine per input (`EmbedAgreement`), text by the words both share, Dice over the first 2000 (`TextAgreement`). **Text only
when the request asked temperature 0**: two honest sampled answers differ, and a false failure costs an honest owner. No operator's
node with the model, or no answer, is no opinion. Rejected: a second community node as the referee — two strangers that disagree say
nothing about which is wrong.

**D4 — A failed check costs every account the answer paid everything still waiting, and its turn.** `PointsBook.Forfeit` drops the list's
entries for the account (its payers' held points come back), and benches it for `BenchMinutes`: `NodeRegistry.Benched`, beside 175 D1's
check, so it gets no community work, no known-answer question, and an answer it still finishes earns nothing and costs nothing. The
reason names a model and a kind, never a request; the node is told it with its standing (`BenchedUntil`, `BenchedFor`). For a split
model every paid worker loses, because the answer cannot be pinned on one. **Earnings older than the wait are not taken back**: a
cheat that waits out each check keeps what matured.

**What this does not catch:** a node that answers known questions and second-opinion-shaped requests well and the rest badly, when it
can tell them apart (a sampled request is never compared); a model swapped for a close one that agrees above the threshold; anything
on a model no operator's node holds, except by known answers.

**Tests:** `CommunityChecksTests` (Coordinator: the wait, the forfeit and the payer's points, the bench in the registry, known answers,
second opinions, the comparisons, the settings), and in `CommunityMeshTests` a real node that misses a known answer and is told why.

### Phase 179 (scattered: no account gets more than its share of a batch or a document)

`X-InferHub-Scatter: on | 0.01–0.5` on `POST /v1/batches`, and `POST /api/community/scatter` for a document. Asked by the sender, per work;
`Community:Scatter` holds only defaults and limits, and does not depend on `Community:Enabled` (175 D1's reason).

**D1 — The share is asked where nodes are found and taken where a job is sent (load-bearing).** `CommunityScatter.Current` (an `AsyncLocal`:
plan and part number) is read by `NodeRegistry.FindNodesWithModel`, beside consent, so every route, wait and failover leaves out an account
with its share. That is a question, and two parts can hear the same yes: `Dispatcher` claims the part (`ScatterPlan.Take`, under a lock) just
before the job goes, and a claim that fails is `ScatterFullException` — a `503` "not now", which a batch line and a document part wait out. **A part
sent counts for good**, answered or not: the machine was sent the text. The same part sent again to the same account counts once. Among nodes
equally free `Router` takes one whose account has no neighbouring part; a tie-break, never a busier machine. Rejected: assigning all parts up
front — a machine that leaves breaks the assignment, and one that is slow holds it up.

**D2 — Counted in parts, strictly: `floor(parts × share)`, and refused before anything is sent when it cannot be met.** `Shortage` asks, in the
sender's own flow, whether enough accounts can answer now (`503`, `scatter_accounts`, with the number needed); too few parts for the share is
a `400`. Machines that leave later leave lines waiting until the batch's window ends, as any "not now" does. Rejected: counting bytes — lines
of slightly different length would leave the last one with nobody; **so one very long line is sent whole**, and a document's parts differ by
up to half (the rig: 5 of 16 paragraphs at a share of 0.25); `largest_text_share` in the report says what the largest share was in text. The header on a route that splits nothing is a `400`: ignored, the request would go whole to one
machine and look as if it had not. An operator's own node takes any number.

**D3 — No provider and no community group.** Parts go `NodeOnly`: one vendor would read all of it. Every member of a community group works on
every token, so `FindNodesWithModel` finds none for a part.

**D4 — A document is cut at a paragraph, else a line, a sentence, a word, into near-equal parts that do not overlap**, as many as a multiple of
the fewest accounts the share allows, and the answers are joined in order with the break that stood there. A machine is not told that it has a
part, which, or of how many. `combine` sees every answer, so it runs without the sender's word — on an operator's node, with `combineModel` when
the model is held only by strangers — and is refused before a part is paid for when none can. A part whose machine broke is sent once more; a
second failure fails the document, with the answers that did come, because they were paid for. Rejected: overlap (joined answers would say it
twice), combining on a community node.

**What this does not hide:** each machine reads its parts and the instruction in full, and whatever the lines of a batch repeat (a system
prompt) goes to all. **An account is free**: one person with two accounts can be sent two shares, and nothing here can tell. The same batch
sent twice is two plans, and may show an account both halves; so may the rest of a batch a restart interrupted. `Second opinions` (178 D3) go to
the operator's own node, as before. Say "spread", never "private".

**Tests:** `CommunityScatterTests` (Coordinator), and in `CommunityMeshTests` the real dispatcher refusing a node that has its share.

### Phase 180 (names stay home: placeholders before a request leaves, the values back in the answer)

`X-InferHub-Names: keep` and/or `X-InferHub-Names-Words` (comma-separated, percent-encoded where not ASCII; alone it means keep). Asked by the
sender, per request; `Community:Names` holds only what is looked for, and does not depend on `Community:Enabled` (175 D1's reason). Files:
`NameMap.cs` (what is found, the map, `Undecided`), `NameText.cs` (where the text is in an Ollama body; `NameStream`), `CommunityNames.cs`
(the ask as an `AsyncLocal`, `Prepare`, `NameKeeper` — the finder and the counts).

**D1 — Replaced where the job leaves for a community node, and nowhere else (load-bearing).** `CommunityNames.Prepare` in `Dispatcher` (both
paths), before 179's `Take`, 177's `Begin` and so 178's second opinion — each sees what the machine was sent, and a referee compares like with
like. An operator's own node, a provider and work with no ask get the text as it is. One map per job, so a value is one placeholder across
all its messages; a failover sends the original job again and makes a new map. `Complete` and `WriteChunk` give the caller the values;
earnings, throughput and checks still read the node's own answer. The ask travels in `CommunityConsent.Word.Names` with text jobs and
batch lines (175 D1's carrying). Rejected: replacing at the edge — the operator's own node would answer about placeholders for nothing,
and a request served at home would read worse than the same request without the header.

**D2 — Patterns that check themselves, and the sender's words.** Email, link (trailing punctuation left), IBAN (mod 97), card (Luhn),
phone (starts with `+`, `0` or `(`; 7–15 digits), IPv4 (each ≤ 255), an amount beside a currency, a number of five digits or more. Dates,
years and counts stay. The sender's words and the finder's names together, whole words in any case, **longest first** — so "Георги Иванов"
is one name whoever named it — and numbered in that order. A placeholder the text already had is never issued (it would come back as a
name); one this map did not make, or one the model rewrote, comes back as written. `Find` is added to by configuration, never replaced, so
empty means all and `none` means none. Rejected: every capitalised word — sentence starts go, lower-case names stay.

**D3 — A name no pattern sees is found at home, or the request is not sent.** `FinderModel`: one call per request, in `InferenceCore` before
routing, only when the sender said yes, the kind is chat or generate and a community node holds the model; to a node the registry finds
**without the sender's word** (only the operator's), in a flow with no ask, part or yes, at temperature 0 with a JSON schema. What it names
counts only where it stands in the text, so an invented name replaces nothing. No such node, no answer, not a list: `NamesNotKeptException`,
`503`; past `FinderMaxChars`, `413`. **The found list is entered in the caller, not in the method that awaited it**: an `AsyncLocal` set
inside an awaited method does not come back out. Rejected: failing open — the sender asked for the opposite; a finder on a community node.

**D4 — A stream comes back in the node's order.** Only the last run of `[A-Za-z0-9_]` in a piece, up to 16 characters, waits for the next
(a placeholder starts after a character that is none of those). At the end, what waited and the last piece's own text go out together in
one more piece, `done: false`, and the last piece keeps its counts with its text emptied. A tool call arrives whole and is restored whole.

**D5 — The values live as long as the job.** Never logged, written or counted by value: `GET /api/admin/community` → `names.counts`
(requests, values, finder asked and failed). `POST /api/community/names {text}` shows the sender what a stranger would be sent and keeps
nothing. On an embedding route the header is a `400` (a vector of placeholders is not the vector asked for), on a batch of embeddings too,
and `Prepare` refuses any other kind behind it.

**What this does not hide:** the topic; any name nothing recognised; a picture; `/api/generate`'s `context` token array; numbers a task
needs (the sender leaves out `amount` and `number` through the operator, or does not ask). Say "replaced", never "anonymous".

**Tests:** `CommunityNamesTests` (Coordinator: the map, the body, the stream, the dispatcher both ways, the middleware, the finder), and in
`CommunityMeshTests` a real node's engine that receives placeholders and an answer that comes back with the values.

### Phase 182 (the socket for a currency: a signed statement per period, a proof per account, payouts written back)

`Community:Statements:Enabled` (off; needs `Persistence=file`), `PeriodHours` (24). Off, nothing is written. The track's roadmap promised
it: "one hash fixes everything before it, so 182 publishes one line per period and a contract can check a payout against it".

**D1 — One statement per period, signed with the receipt key, written once when the period is over (load-bearing).** `PointsBook.TryWrite`
calls `CloseStatements` after each write, under the book's lock: from the last statement's end (or the period of the first entry) to the
last whole period before now, so a hub that was down signs **one** statement over the gap and never one for a period still running. It covers
the entries before the first one dated at or after its end — `Seq` and that entry's hash — and anybody recomputes it from the entries up to
`Seq`. `statements.jsonl` beside the book; opening checks every statement against the book in one pass (signature, this key, numbered and
joined with no gap, hash, root, count), and **a book that no longer says what was signed stops the start**, as 175 D4's does: an older copy
put back loses points, and the published statements say so. Rejected: statements computed on demand (ECDSA is not deterministic here, so two
readers would hold two signatures, and nothing would be "published"); one per non-empty period (a contract wants every period accounted for).

**D2 — A tree over every account the book has named: balance and all it has withdrawn, in ordinal order.** A leaf is SHA-256 of a 0 byte and
`inferhub-statement-leaf-v1` fields, a node SHA-256 of a 1 byte and its children, an odd last one goes up as it is: no leaf passes for a node.
`issuance`, `clearing` and `settled` have lines too, so all leaves sum to zero and a reader holding them all can check it. Both numbers are in
the leaf because a contract pays one of two ways: the balance, or everything withdrawn less what it already paid. Rejected: a list of balances
in the statement (it would publish every account's balance); a tree over the period's movements only (a payout needs the standing).

**D3 — A withdrawal is an entry to `settled`, written at once by the admin API, never more than is available.** `POST /api/admin/community/withdraw`
— what is held or spent and not yet written is not the account's to take (177 D2). Its seq and hash are what the settlement program records
against its payout. **The hub never talks to a chain, a wallet or the account's owner**: an owner's signed "pay me there" is the program's to
check (175 D3 made it possible), and its reference is the program's to keep. Rejected: a reference field in the entry (a wallet address in a
file anyone reads, and a change to what the hash covers).

**D4 — Statements to any client, an account's own line to the holder of its key, any line to an admin.** `GET /api/community/statements` is the
same for everybody — that is what lets two owners shown two books tell, by comparing one hash. `.../statements/{n}/proof` reads 177's token
itself, **whether or not spending is on**, because it is how a key's holder proves the account (the middleware reads tokens only where the
hub charges). An account the book had not named by then gets a `404`, not a proof of zero: the tree has no such line.
`GET /api/admin/community/statements/{n}/proof?account=` serves the program that pays, the book's own accounts included.

**What a statement does not prove:** that the work was fair, that every earning was written (175 D5 and 178 decide that), or that the hub
showed everybody the same list — only that whoever was shown one can hold the hub to it. `deploy/community/verify_statement.py` checks
signatures, the chain of statements, a proof, and a whole `points.jsonl` against its statements, in Python, with the vectors the C# tests use.

**Tests:** `CommunityStatementTests` (Shared: the tree, the vectors, the leaves, the signature, `Gap`), `CommunityStatementsTests`
(Coordinator: a period closed once, a gap, a restart, an older book and another key refused, a withdrawal, the routes over real Kestrel).
