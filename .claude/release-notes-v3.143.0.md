# InferHub v3.143.0: signed statements

Phase 182, the last of the community track. The points book has been chained by hash since 3.136, and since 3.137 a node holds a
signed receipt for its own balance. Neither was **published**: a coordinator could show two owners two books, and a payout program
had nothing to check a payout against. Now the coordinator signs one statement of its whole book at the end of every period, the
same for everybody, and each account can prove its own line against it. A payout is written back to the book.

This is the socket a currency would plug into. The currency itself is a separate project on other technology, and nothing here talks
to a chain or a wallet. **Points are still not money.**

The same day, the whole track — 175 to 181 — ran again on the published 3.143.0 images, and passed.

## Using it

```jsonc
"Community": { "Enabled": true, "Statements": { "Enabled": true, "PeriodHours": 24 } }
```

```http
GET  /api/community/statements                                        (any client key)
GET  /api/community/statements/{n}/proof   X-InferHub-Points: ihp1.…  (the account's own line)
GET  /api/admin/community/statements/{n}/proof?account=ih1…            (any line)
POST /api/admin/community/withdraw   { "account": "ih1…", "points": 1.25 }
```

## What changed

- **`Community:Statements`** (off). When a period ends — periods start at whole multiples of `PeriodHours` since 1970, UTC — the
  coordinator signs a statement with the key that signs receipts and appends it to `statements.jsonl` beside `points.jsonl`. It says
  the last entry written before the end, that entry's hash (which fixes every entry before it), the root of a tree over every account's
  balance and all it has withdrawn, the number of accounts, all points ever issued and all ever withdrawn.
- **One statement per period, written once.** A coordinator that was down signs one statement over the gap, never one for a period
  still running.
- **Checked on start.** Every statement is checked against the book: its signature, the key, the numbering, no gap in time, the hash,
  the root and the count. A book that no longer says what was signed — an older copy put back — stops the start, as a book that does not
  add up always has.
- **A proof per account.** The account's line and the hashes from it to the root. Its owner gets it with the token its node makes
  (`POST /api/control/community/token`), whether or not the coordinator charges for work. An admin gets any line, the book's own
  `issuance`, `clearing` and `settled` included. An account the book had not named by then gets a 404, not a proof of zero.
- **`POST /api/admin/community/withdraw`** writes a `withdraw` entry from the account to a new account, `settled`. Never more than is
  available: held points and spending not yet written are not the account's to take. The entry's number is what a payout program records.
- `GET /api/community` and `GET /api/admin/community` say whether statements are kept and show the last one.
- **`deploy/community/verify_statement.py`** checks statements, a proof, and a whole `points.jsonl` against its statements, in Python,
  with no coordinator. It and the C# tests check the same fixed vectors.

## Upgrading

Nothing changes until `Community:Statements:Enabled` is set. It needs `Community:Enabled` and `Persistence=file`. Keep
`statements.jsonl` with the book and the key: a book restored without its statements starts numbering again at 1, and whoever kept the
old statements will see it.

## Checked live, on the published images

`inferhub-coordinator:3.143.0`, revision `f160bd0`, the book on a named volume, `PeriodHours=1`:

- Statements on, none signed yet; no statement before the period ended.
- Grants of 10 and 3; a withdrawal of more than the account had is a `409` with what is available; a withdrawal of 4 is one entry to
  `settled`, 6 left; a client key cannot withdraw.
- At the whole hour, statement 1: entries through 3, 13 issued, 4 withdrawn, 4 accounts. `verify_statement.py` checked its signature
  against the coordinator's fingerprint.
- A proof without a token is a `401`, a token made for another coordinator too. With the account's own key: 6 left, 4 withdrawn, and the
  verifier walked that line to the root. An admin read `issuance` at -13 and the verifier agreed. A line with one number changed did not
  reach the root.
- After a restart, the same statement byte for byte, and b's line (3) read from the file.
- The verifier checked the whole book file against its statements: it agrees through entry 3.
- An older copy of the book put back on the volume: the coordinator does not start, and names statement 1 and the entry the book no
  longer has.

**The verification day: 175–181 on the 3.143.0 images** (`inferhub-coordinator` and `inferhub-node`, revision `f160bd0`; a private
CPU-only Ollama on this machine):

- **175 + 176** (`p176_docker`): a guest gets an id of its own; a machine without its owner's yes is refused with the reason; no word is
  a 403, with it an answer, streamed too; the relay refuses the community secret; the profile goes to the operator's node only; the
  guest holds a receipt the hub agrees with; the key is its owner's only; a 3.142.0 node comes in as a guest; killed and started on its
  volume, no dispute; a rewritten book starts and the guest catches it.
- **177**: the token, the 402s and 401s, a hold larger than the grant refused, an answer paid, `grant` / `spend` / `earn` with no line
  pairing payer and node, the same balances after a kill.
- **178**: a cheating node over a fake engine is benched by second opinions and, separately, by a known answer; its payer is charged
  nothing for it; the honest node's earnings wait and a graceful stop pays them.
- **179**: a scattered batch of 16 lines went 4 to each of 4 machines, counted at the machines; a document of 16 paragraphs, each sent
  once, none to a machine past its quarter; a machine killed mid-batch, the rest answered within the share.
- **180**: no value the sender listed or a pattern finds reached a stranger's engine, blocking or streamed; the finder ran only on the
  operator's node; with it gone, a 503. As in 3.141, the small finder (gemma:2b) **missed one person's name**, which went out as written.
- **181** (`home-lab.sh`, three nodes in Docker, Qwen2.5-0.5B, llama.cpp b11417 beside the node): the head held layers 0–1 and 22–23
  with the output, the community nodes 2–11 and 12–21; 403 without the word, an answer with it, the same text twice; a community node's
  tunnel to the head's worker got 0 bytes back. The attack itself was not run again: it reads a recording, not an image.

CI: build-and-test, docker-publish and windows-installer green on the tag. The test suite here: Shared 658, Coordinator 1 383 (59 skipped), Mesh 667 (3 skipped), Desktop 36, Node 848 (21 skipped)
and the two `ChatGptBackendTests` that fail on this machine on `main` too.

## Not established

- **A contract that reads these statements.** The shape is what a Merkle-proof payout needs; no contract was written or run.
- **That a coordinator shows everybody the same list.** A statement holds the coordinator to what it signed for whoever was shown it;
  catching two lists needs two owners to compare.
- **Fairness.** A statement proves what was written, not that the work was checked well (178 decides that) or that every earning was
  written.
- **Long books.** A proof for an older statement replays the book up to it; measured on books of a few entries, not millions.
