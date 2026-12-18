# InferHub v3.138.0: points buy compute

Phase 177, the third of the community track. In 3.136 and 3.137 a machine that worked for others earned points, and nobody
could spend them. Now a request pays for the community work it uses, from an account it proves with the account's key, and
points enter the book only when the operator grants them. Off by default.

**This release does not hide a request.** The machine that answers one still sees its prompt and its answer.

## Turning it on

```jsonc
// the coordinator (needs Community:Enabled and Persistence=file)
"Community": { "Enabled": true, "Spending": { "Enabled": true } }
```

```http
POST /api/admin/community/grant     { "account": "ih1…", "points": 50 }
POST /api/control/community/token   { "hours": 24 }                      (on a node that holds the account's key)
POST /v1/chat/completions           X-InferHub-Community: accept   X-InferHub-Points: ihp1.…   { …, "max_tokens": 200 }
GET  /api/community/balance         X-InferHub-Points: ihp1.…
```

## What changed

- **A token proves the account.** `X-InferHub-Points: ihp1.<key>.<coordinator>.<expires>.<signature>`, signed with the account's
  P-256 key over the same length-prefixed fields as the book. The account is worked out from the key, so nothing is taken on
  trust. A token names one coordinator (its receipt key's fingerprint, from `GET /api/community`) and lives at most
  `Community:Spending:TokenMaxDays` (30). A bad, expired or foreign one is a `401` that says why.
- **A node makes one for its own account**: `POST /api/control/community/token {hours, coordinator?}`. Without `coordinator` it
  uses the one whose receipt it holds.
- **Hold first, pay after.** Before a request goes to a community node it holds the most it can cost: its bytes as prompt
  tokens, plus `max_tokens` / `max_completion_tokens` / `num_predict`, or `GeneratedTokensHeld` (2048) when it names none. An
  account with less gets `402` with what it has, and nothing is sent. The answer pays the nodes what it cost and never more
  than was held. A failure, a timeout, a cancel or a node that left releases the hold; one nobody released lapses after
  `HoldMinutes` (60) without moving a point.
- **Points appear only by a grant**: `POST /api/admin/community/grant {account, points}`, written at once. With spending on,
  nothing is paid from `issuance` any more.
- **The book does not say who used whose machine.** A payer pays an account called `clearing` (a `spend` line with no model
  on it), and clearing pays the nodes (`earn`), once per window.
- **A yes without a token is not enough** on a coordinator that charges: community nodes are not chosen, and a model only they
  hold answers `402` naming the header. Requests to the operator's own machines are free, as before.
- `GET /api/community` (what it charges, which coordinator it is) and `GET /api/community/balance` for clients;
  `GET /api/admin/community` shows what is held.

## Upgrading

Nothing changes until `Community:Spending:Enabled=true`. With it off, 3.136's rule stands: answers are paid from `issuance`, and
`X-InferHub-Points` is not read. A book from 3.137 opens unchanged and goes on with `grant`, `spend` and `earn` lines.

## Checked live

From source, over a real CPU-only Ollama (`qwen2.5:0.5b`): a coordinator that charges, and a guest that came in through the
community door.

- The guest's own key made a token for its account through its control API.
- **A token made by a separate implementation** — 40 lines of Python with the `cryptography` package, written from the format
  above — was accepted. The format does not depend on this code base.
- A yes without a token: `402` naming the header. A token with nothing granted: `402` saying it had 0 points. A token for
  another coordinator, or with a signature that is not its key's: `401`.
- Granted 1 point: a request with the default hold (4096 tokens) was a `402` telling it to ask for fewer; the same request with
  `num_predict: 60` was answered, and afterwards nothing was held.
- A token without the yes stayed off the community machine: `403`.
- The book read `grant` (issuance → payer), `spend` (payer → clearing), `earn` (clearing → guest); no line names both. The guest
  earned exactly what the payer spent, and `issued` was the grant.
- The coordinator was killed and started again: the same balances, and the next paid request went through.

**The published images.** `ghcr.io/dev-art-solutions/inferhub-coordinator:3.138.0` and `inferhub-node:3.138.0` (revision `ca429e2`),
run as containers with the book on a named volume, over the same Ollama: the same 16 checks passed, the kill included. The node's
control API answers only on its own machine, so the container needed `Control:AllowRemote` to be asked for a token from outside.

The test suite passed: Shared 644, Coordinator 1 320 (59 skipped), Mesh 664 (3 skipped), Desktop 36. Node: 846 passed and the two
`ChatGptBackendTests` that fail only on this machine when the coordinator's `appsettings.json` was edited (they read it from a
shared test folder); CI runs them clean.

## Not established

- **Whether an answer is good.** A wrong answer is still paid. Checking is the next phase.
- **A copied token.** Whoever holds a token spends with it until it expires, and there is no way to cancel one. Give short ones.
- **Long answers.** An answer longer than its hold pays the node only the hold. Ask for `max_tokens`.
- **The router picks before the hold.** A payer without enough points is refused even where the operator's own machine could
  have answered free. Leaving out the header keeps a request on the operator's machines.
- **Earning is still claimed.** A node can name any account to be paid into; that gives somebody points and takes nobody's.
- **A quiet hub.** With one payer and one node in a minute, the book still shows that they were the two. The clearing account
  hides who used whose machine only when there is more than one of each.
- The console does not show holds or grants yet; the admin API does.
- Everything ran on one PC. **Points are not money.**
